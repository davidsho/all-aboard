using System.Data.Common;

using AllAboard.Tests.Integration.Orders;
using AllAboard.Tests.Integration.Support;

using Microsoft.EntityFrameworkCore;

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
