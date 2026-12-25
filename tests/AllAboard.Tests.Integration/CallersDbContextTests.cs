using System.Data.Common;

using AllAboard.Tests.Integration.Orders;
using AllAboard.Tests.Integration.Support;

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

using Shouldly;

using Xunit;

namespace AllAboard.Tests.Integration;

/// <summary>
/// Applies completions with the caller's own context and changes. The classes below run the tests on each database.
/// </summary>
public abstract class CallersDbContextTests(IDatabaseServer server)
{
    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_callers_row_is_saved_with_the_new_state_and_its_event()
    {
        await using var shop = await Shop.OpenAsync(server);
        var payments = await PlaceOrderWaitingForPaymentsAsync(shop);

        var counted = await shop.ConsumeAsync<OrderFulfilment, OrderState>(
            payments,
            new Receipt { Participant = "payments" });

        counted.ShouldBeTrue();
        var process = await shop.ReadProcessAsync(payments.ProcessId);
        process.State.ShouldBe(OrderState.Shipping);
        (await shop.ReadOutboxAsync()).ShouldBe([
            new PrepareOrder(process.Id, OrderState.Preparing, "order-1"),
            new ShipOrder(process.Id, OrderState.Shipping, process.AwaitedEntityId, "order-1"),
        ]);
        (await shop.ReadReceiptsAsync()).ShouldBe(["payments"]);
    }

    [Fact]
    public async Task Nothing_is_stored_if_the_database_refuses_the_callers_row()
    {
        await using var shop = await Shop.OpenAsync(server);
        var payments = await PlaceOrderWaitingForPaymentsAsync(shop);

        // There is already an order with this ID.
        var error = await Should.ThrowAsync<DbUpdateException>(() =>
            shop.ConsumeAsync<OrderFulfilment, OrderState>(
                payments,
                new Order { Id = "order-1", IsCollection = true }));

        error.InnerException.ShouldBeAssignableTo<DbException>();
        await ShouldStillBeWaitingForPaymentsAsync(shop, payments.ProcessId);
        (await shop.ReadAsync(db => db.Set<Order>().SingleAsync(CancellationToken))).IsCollection.ShouldBeFalse();
    }

    [Fact]
    public async Task Nothing_is_stored_if_the_caller_never_saves()
    {
        await using var shop = await Shop.OpenAsync(server);
        var payments = await PlaceOrderWaitingForPaymentsAsync(shop);

        var counted = await shop.ConsumeAsync<OrderFulfilment, OrderState>(
            payments,
            new Receipt { Participant = "payments" },
            save: false);

        counted.ShouldBeTrue();
        await ShouldStillBeWaitingForPaymentsAsync(shop, payments.ProcessId);
        (await shop.ReadReceiptsAsync()).ShouldBeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task One_context_can_start_an_order_and_complete_it(bool saveAfterEachStep)
    {
        await using var shop = await Shop.OpenAsync(server);
        await using var scope = shop.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ShopDbContext>();
        var handler = scope.ServiceProvider.GetRequiredService<FanInHandler<OrderFulfilment, OrderState>>();
        var order = new OrderFulfilment("order-1", isCollection: false);
        var warehouse = new FanInCompletion<OrderState>(order.Id, OrderState.Preparing, "order-1", "warehouse");

        await db.StartAsync(order, new ShopOutbox(), CancellationToken);
        await SaveStepAsync();
        (await handler.ApplyAsync(db, warehouse, CancellationToken)).ShouldBeTrue();
        await SaveStepAsync();
        (await handler.ApplyAsync(db, warehouse, CancellationToken)).ShouldBeFalse();
        await SaveStepAsync();
        (await handler.ApplyAsync(db, warehouse with { Participant = "payments" }, CancellationToken)).ShouldBeTrue();
        await db.SaveChangesAsync(CancellationToken);

        var process = await shop.ReadProcessAsync(order.Id);
        process.State.ShouldBe(OrderState.Shipping);
        process.RemainingParticipants.ShouldBe(["carrier", "customs"]);
        (await shop.ReadOutboxAsync()).ShouldBe([
            new PrepareOrder(order.Id, OrderState.Preparing, "order-1"),
            new ShipOrder(order.Id, OrderState.Shipping, process.AwaitedEntityId, "order-1"),
        ]);
        shop.Warnings.Messages.ShouldHaveSingleItem().ShouldContain("is not waiting for that participant");

        Task SaveStepAsync() => saveAfterEachStep ? db.SaveChangesAsync(CancellationToken) : Task.CompletedTask;
    }

    [Fact]
    public async Task Retrying_with_the_same_context_after_a_rejected_save_is_refused()
    {
        await using var shop = await Shop.OpenAsync(server);
        var processId = await shop.PlaceOrderAsync("order-1");
        var warehouse = new FanInCompletion<OrderState>(processId, OrderState.Preparing, "order-1", "warehouse");
        await using var scope = shop.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ShopDbContext>();
        var handler = scope.ServiceProvider.GetRequiredService<FanInHandler<OrderFulfilment, OrderState>>();
        await handler.ApplyAsync(db, warehouse, CancellationToken);
        await shop.CompleteAsync(processId, "payments");
        await Should.ThrowAsync<DbUpdateConcurrencyException>(() => db.SaveChangesAsync(CancellationToken));

        var error = await Should.ThrowAsync<InvalidOperationException>(() =>
            handler.ApplyAsync(db, warehouse, CancellationToken));

        error.Message.ShouldContain(processId.ToString());
        error.Message.ShouldContain("new DbContext");
        // It isn't lost, because a new context still counts it.
        (await shop.ConsumeAsync<OrderFulfilment, OrderState>(warehouse)).ShouldBeTrue();
        (await shop.ReadProcessAsync(processId)).State.ShouldBe(OrderState.Shipping);
    }

    [Fact]
    public async Task A_duplicate_is_still_ignored_if_the_caller_has_changed_its_own_property_of_the_process()
    {
        await using var shop = await Shop.OpenAsync(server);
        var payments = await PlaceOrderWaitingForPaymentsAsync(shop);
        await using var scope = shop.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ShopDbContext>();
        var handler = scope.ServiceProvider.GetRequiredService<FanInHandler<OrderFulfilment, OrderState>>();
        var process = await db.Set<OrderFulfilment>().SingleAsync(CancellationToken);
        db.Entry(process).Property(order => order.OrderId).CurrentValue = "renamed";

        var counted = await handler.ApplyAsync(db, payments with { Participant = "warehouse" }, CancellationToken);

        counted.ShouldBeFalse();
    }

    [Fact]
    public async Task Retrying_a_failed_start_needs_a_new_process()
    {
        await using var shop = await Shop.OpenAsync(server);
        var process = new OrderFulfilment("order-1", isCollection: false);
        await using (var failedScope = shop.CreateScope())
        {
            var failedDb = failedScope.ServiceProvider.GetRequiredService<ShopDbContext>();
            // The database refuses a row without its required value.
            failedDb.Add(new Receipt { Participant = null! });
            await failedDb.StartAsync(process, new ShopOutbox(), CancellationToken);
            await Should.ThrowAsync<DbUpdateException>(() => failedDb.SaveChangesAsync(CancellationToken));
        }

        await using var scope = shop.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ShopDbContext>();
        var error = await Should.ThrowAsync<InvalidOperationException>(() =>
            db.StartAsync(process, new ShopOutbox(), CancellationToken));
        error.Message.ShouldContain("create a new process");

        var processId = await shop.PlaceOrderAsync("order-1");
        (await shop.ReadOutboxAsync()).ShouldBe([new PrepareOrder(processId, OrderState.Preparing, "order-1")]);
    }

    /// <returns>The completion that the order is waiting for.</returns>
    private static async Task<FanInCompletion<OrderState>> PlaceOrderWaitingForPaymentsAsync(Shop shop)
    {
        var processId = await shop.PlaceOrderAsync("order-1");
        await shop.CompleteAsync(processId, "warehouse");
        return new FanInCompletion<OrderState>(processId, OrderState.Preparing, "order-1", "payments");
    }

    private static async Task ShouldStillBeWaitingForPaymentsAsync(Shop shop, Guid processId)
    {
        var process = await shop.ReadProcessAsync(processId);
        process.State.ShouldBe(OrderState.Preparing);
        process.RemainingParticipants.ShouldBe(["payments"]);
        (await shop.ReadOutboxAsync()).ShouldBe([new PrepareOrder(processId, OrderState.Preparing, "order-1")]);
    }
}

public sealed class SqlServerCallersDbContextTests(SqlServer server) : CallersDbContextTests(server);

public sealed class PostgreSqlCallersDbContextTests(PostgreSqlServer server) : CallersDbContextTests(server);
