using System.Data.Common;

using AllAboard.Tests.Integration.Orders;
using AllAboard.Tests.Integration.Support;

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

using Shouldly;

using Xunit;

namespace AllAboard.Tests.Integration;

/// <summary>Cancels processes. The classes below run the tests on each database.</summary>
public abstract class CancelledProcessTests(IDatabaseServer server)
{
    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Cancelling_saves_the_finished_order_its_event_and_the_callers_row_together()
    {
        await using var shop = await Shop.OpenAsync(server);
        var processId = await shop.PlaceOrderAsync("order-1");

        var counted = await shop.CancelAsync<OrderFulfilment, OrderState>(
            processId, new Receipt { Participant = "customer" });

        counted.ShouldBeTrue();
        var order = await shop.ReadProcessAsync(processId);
        order.IsCompleted.ShouldBeTrue();
        // It still shows who hadn't finished.
        order.State.ShouldBe(OrderState.Preparing);
        order.RemainingParticipants.ShouldBe(["warehouse", "payments"]);
        (await shop.ReadOutboxAsync()).ShouldBe([
            new PrepareOrder(processId, OrderState.Preparing, "order-1"),
            new OrderCancelled(processId, OrderState.Preparing, "order-1"),
        ]);
        (await shop.ReadReceiptsAsync()).ShouldBe(["customer"]);
    }

    [Fact]
    public async Task Nothing_is_stored_if_the_caller_never_saves()
    {
        await using var shop = await Shop.OpenAsync(server);
        var processId = await shop.PlaceOrderAsync("order-1");

        var counted = await shop.CancelAsync<OrderFulfilment, OrderState>(
            processId, new Receipt { Participant = "customer" }, save: false);

        counted.ShouldBeTrue();
        await ShouldStillBePreparingAsync(shop, processId);
        (await shop.ReadReceiptsAsync()).ShouldBeEmpty();
    }

    [Fact]
    public async Task Nothing_is_stored_if_the_save_fails()
    {
        await using var shop = await Shop.OpenAsync(server);
        var processId = await shop.PlaceOrderAsync("order-1");

        // There is already an order with this ID.
        var error = await Should.ThrowAsync<DbUpdateException>(() =>
            shop.CancelAsync<OrderFulfilment, OrderState>(
                processId, new Order { Id = "order-1", IsCollection = true }));

        error.InnerException.ShouldBeAssignableTo<DbException>();
        await ShouldStillBePreparingAsync(shop, processId);
        (await shop.ReadAsync(db => db.Set<Order>().SingleAsync(CancellationToken))).IsCollection.ShouldBeFalse();
    }

    [Fact]
    public async Task A_process_that_waits_for_a_request_can_be_cancelled()
    {
        await using var shop = await Shop.OpenAsync(server);
        var created = await shop.StartOrderChangeAsync("order-1");

        (await shop.CancelAsync<OrderChange, OrderChangeState>(created.Id)).ShouldBeTrue();

        (await shop.ReadOrderChangeAsync(created.Id)).IsCompleted.ShouldBeTrue();
        (await shop.ReadOutboxAsync()).ShouldBe([new OrderChangeCreated(created.Id, "order-1")]);
    }

    [Fact]
    public async Task A_process_that_defines_nothing_for_cancelling_finishes_without_publishing()
    {
        await using var shop = await Shop.OpenAsync(server);
        var processId = await shop.StartStocktakeAsync("stocktake-1", ["north", "south"]);

        (await shop.CancelAsync<Stocktake, StocktakeState>(processId)).ShouldBeTrue();

        (await shop.ReadStocktakeAsync(processId)).IsCompleted.ShouldBeTrue();
        (await shop.ReadOutboxAsync()).ShouldBe([new CountStock(processId, StocktakeState.Counting, "stocktake-1")]);
    }

    [Fact]
    public async Task Cancelling_a_process_that_does_not_exist_does_not_count()
    {
        await using var shop = await Shop.OpenAsync(server);

        (await shop.CancelAsync<OrderFulfilment, OrderState>(Guid.CreateVersion7())).ShouldBeFalse();

        (await shop.ReadOutboxAsync()).ShouldBeEmpty();
        shop.Warnings.Messages.ShouldBeEmpty();
    }

    [Fact]
    public async Task Cancelling_a_finished_process_does_not_count()
    {
        await using var shop = await Shop.OpenAsync(server);
        var processId = await shop.PlaceOrderAsync("order-1", isCollection: true);
        await shop.CompleteAsync(processId, "warehouse");
        var finished = await shop.CompleteAsync(processId, "payments");
        finished.IsCompleted.ShouldBeTrue();

        await ShouldNotCancelAsync(shop, finished);
    }

    [Fact]
    public async Task Cancelling_twice_counts_once()
    {
        await using var shop = await Shop.OpenAsync(server);
        var processId = await shop.PlaceOrderAsync("order-1");
        (await shop.CancelAsync<OrderFulfilment, OrderState>(processId)).ShouldBeTrue();

        await ShouldNotCancelAsync(shop, await shop.ReadProcessAsync(processId));
    }

    [Fact]
    public async Task Using_the_same_context_after_a_failed_save_is_refused()
    {
        await using var shop = await Shop.OpenAsync(server);
        var processId = await shop.PlaceOrderAsync("order-1");
        await using var scope = shop.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ShopDbContext>();
        var handler = scope.ServiceProvider.GetRequiredService<FanInHandler<OrderFulfilment, OrderState>>();
        // The database refuses a row without its required value.
        db.Add(new Receipt { Participant = null! });
        (await handler.CancelAsync(db, processId, CancellationToken)).ShouldBeTrue();
        await Should.ThrowAsync<DbUpdateException>(() => db.SaveChangesAsync(CancellationToken));

        await ShouldBeRefusedAsync(processId, () => handler.CancelAsync(db, processId, CancellationToken));
        // A completion could otherwise look like one for a finished process.
        await ShouldBeRefusedAsync(processId, () => handler.ApplyAsync(
            db,
            new FanInCompletion<OrderState>(processId, OrderState.Preparing, "order-1", "warehouse"),
            CancellationToken));

        // It isn't lost, because a new context still counts it.
        await ShouldStillBePreparingAsync(shop, processId);
        (await shop.CancelAsync<OrderFulfilment, OrderState>(processId)).ShouldBeTrue();
    }

    [Fact]
    public async Task Cancelling_with_the_context_of_a_rejected_completion_is_refused()
    {
        await using var shop = await Shop.OpenAsync(server);
        var processId = await shop.PlaceOrderAsync("order-1");
        await using var scope = shop.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ShopDbContext>();
        var handler = scope.ServiceProvider.GetRequiredService<FanInHandler<OrderFulfilment, OrderState>>();
        await handler.ApplyAsync(
            db,
            new FanInCompletion<OrderState>(processId, OrderState.Preparing, "order-1", "warehouse"),
            CancellationToken);
        await shop.CompleteAsync(processId, "payments");
        await Should.ThrowAsync<DbUpdateConcurrencyException>(() => db.SaveChangesAsync(CancellationToken));

        await ShouldBeRefusedAsync(processId, () => handler.CancelAsync(db, processId, CancellationToken));
    }

    [Fact]
    public async Task Retrying_with_the_same_context_after_OnCancel_fails_is_refused()
    {
        await using var shop = await Shop.OpenAsync(server);
        await using var scope = shop.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ShopDbContext>();
        var handler = scope.ServiceProvider.GetRequiredService<FanInHandler<FaultyProcess, FaultyState>>();
        // It fails before it changes any property.
        var process = new FaultyProcess(Mistake.PublishFirst, inTransition: true);
        await db.StartAsync(process, new ShopOutbox(), CancellationToken);
        await db.SaveChangesAsync(CancellationToken);
        var error = await Should.ThrowAsync<InvalidOperationException>(() =>
            handler.CancelAsync(db, process.Id, CancellationToken));
        error.Message.ShouldContain("Publish before Await");

        await ShouldBeRefusedAsync(process.Id, () => handler.CancelAsync(db, process.Id, CancellationToken));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task One_context_can_start_an_order_and_cancel_it(bool saveBetween)
    {
        await using var shop = await Shop.OpenAsync(server);
        await using var scope = shop.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ShopDbContext>();
        var handler = scope.ServiceProvider.GetRequiredService<FanInHandler<OrderFulfilment, OrderState>>();
        var order = new OrderFulfilment("order-1", isCollection: false);

        await db.StartAsync(order, new ShopOutbox(), CancellationToken);
        if (saveBetween)
        {
            await db.SaveChangesAsync(CancellationToken);
        }

        (await handler.CancelAsync(db, order.Id, CancellationToken)).ShouldBeTrue();
        await db.SaveChangesAsync(CancellationToken);

        (await shop.ReadProcessAsync(order.Id)).IsCompleted.ShouldBeTrue();
        (await shop.ReadOutboxAsync()).ShouldBe([
            new PrepareOrder(order.Id, OrderState.Preparing, "order-1"),
            new OrderCancelled(order.Id, OrderState.Preparing, "order-1"),
        ]);
    }

    private static async Task ShouldBeRefusedAsync(Guid processId, Func<Task> attempt)
    {
        var error = await Should.ThrowAsync<InvalidOperationException>(attempt);
        error.Message.ShouldContain(processId.ToString());
        error.Message.ShouldContain("new DbContext");
    }

    private static async Task ShouldNotCancelAsync(Shop shop, OrderFulfilment before)
    {
        var outboxBefore = await shop.ReadOutboxAsync();

        (await shop.CancelAsync<OrderFulfilment, OrderState>(before.Id)).ShouldBeFalse();

        (await shop.ReadProcessAsync(before.Id)).ShouldBeEquivalentTo(before);
        (await shop.ReadOutboxAsync()).ShouldBe(outboxBefore);
        shop.Warnings.Messages.ShouldBeEmpty();
    }

    private static async Task ShouldStillBePreparingAsync(Shop shop, Guid processId)
    {
        var process = await shop.ReadProcessAsync(processId);
        process.State.ShouldBe(OrderState.Preparing);
        process.RemainingParticipants.ShouldBe(["warehouse", "payments"]);
        process.IsCompleted.ShouldBeFalse();
        (await shop.ReadOutboxAsync()).ShouldBe([new PrepareOrder(processId, OrderState.Preparing, "order-1")]);
    }
}

public sealed class SqlServerCancelledProcessTests(SqlServer server) : CancelledProcessTests(server);

public sealed class PostgreSqlCancelledProcessTests(PostgreSqlServer server) : CancelledProcessTests(server);
