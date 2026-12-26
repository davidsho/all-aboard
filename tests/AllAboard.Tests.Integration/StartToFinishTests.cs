using AllAboard.Tests.Integration.Orders;
using AllAboard.Tests.Integration.Support;

using Microsoft.EntityFrameworkCore;

using Shouldly;

using Xunit;

namespace AllAboard.Tests.Integration;

/// <summary>Takes the order in SPEC.md from start to finish. The classes below run the tests on each database.</summary>
public abstract class StartToFinishTests(IDatabaseServer server)
{
    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Starting_an_order_saves_it_with_its_first_event_and_the_callers_data()
    {
        await using var shop = await Shop.OpenAsync(server);

        var processId = await shop.PlaceOrderAsync("order-1");

        var process = await shop.ReadProcessAsync(processId);
        process.State.ShouldBe(OrderState.Preparing);
        process.AwaitedEntityId.ShouldBe("order-1");
        process.RemainingParticipants.ShouldBe(["warehouse", "payments"]);
        process.IsCompleted.ShouldBeFalse();
        process.OrderId.ShouldBe("order-1");
        (await shop.ReadOutboxAsync()).ShouldBe([new PrepareOrder(processId, OrderState.Preparing, "order-1")]);
        var order = await shop.ReadAsync(db => db.Set<Order>().SingleAsync(CancellationToken));
        order.Id.ShouldBe("order-1");
    }

    [Fact]
    public async Task Nothing_is_stored_if_the_caller_never_saves()
    {
        await using var shop = await Shop.OpenAsync(server);

        await shop.PlaceOrderAsync("order-1", save: false);

        (await shop.ReadAsync(db => db.Set<OrderFulfilment>().CountAsync(CancellationToken))).ShouldBe(0);
        (await shop.ReadOutboxAsync()).ShouldBeEmpty();
    }

    [Fact]
    public async Task The_state_is_stored_by_name()
    {
        await using var shop = await Shop.OpenAsync(server);

        await shop.PlaceOrderAsync("order-1");

        var stored = await shop.ReadAsync(db => db.Database
            .SqlQuery<string>($"""SELECT "State" AS "Value" FROM "OrderFulfilment" """)
            .SingleAsync(CancellationToken));
        stored.ShouldBe("Preparing");
    }

    [Fact]
    public async Task An_order_keeps_waiting_until_every_participant_completes()
    {
        await using var shop = await Shop.OpenAsync(server);
        var processId = await shop.PlaceOrderAsync("order-1");

        var process = await shop.CompleteAsync(processId, "warehouse");

        process.State.ShouldBe(OrderState.Preparing);
        process.AwaitedEntityId.ShouldBe("order-1");
        process.RemainingParticipants.ShouldBe(["payments"]);
        process.IsCompleted.ShouldBeFalse();
        (await shop.ReadOutboxAsync()).ShouldBe([new PrepareOrder(processId, OrderState.Preparing, "order-1")]);
    }

    [Fact]
    public async Task An_order_ships_once_it_is_prepared()
    {
        await using var shop = await Shop.OpenAsync(server);
        var processId = await shop.PlaceOrderAsync("order-1");

        await shop.CompleteAsync(processId, "warehouse");
        var process = await shop.CompleteAsync(processId, "payments");

        process.State.ShouldBe(OrderState.Shipping);
        process.AwaitedEntityId.ShouldNotBe("order-1");
        process.RemainingParticipants.ShouldBe(["carrier", "customs"]);
        process.IsCompleted.ShouldBeFalse();
        (await shop.ReadOutboxAsync()).ShouldBe([
            new PrepareOrder(processId, OrderState.Preparing, "order-1"),
            new ShipOrder(processId, OrderState.Shipping, process.AwaitedEntityId, "order-1"),
        ]);
    }

    [Fact]
    public async Task An_order_finishes_once_it_is_shipped()
    {
        await using var shop = await Shop.OpenAsync(server);
        var processId = await shop.PlaceOrderAsync("order-1");
        await shop.CompleteAsync(processId, "warehouse");
        var shipping = await shop.CompleteAsync(processId, "payments");

        await shop.CompleteAsync(processId, "carrier");
        var process = await shop.CompleteAsync(processId, "customs");

        process.IsCompleted.ShouldBeTrue();
        process.State.ShouldBe(OrderState.Shipping);
        (await shop.ReadOutboxAsync()).ShouldBe([
            new PrepareOrder(processId, OrderState.Preparing, "order-1"),
            new ShipOrder(processId, OrderState.Shipping, shipping.AwaitedEntityId, "order-1"),
            new OrderFulfilled(processId, "order-1"),
        ]);
    }

    [Fact]
    public async Task An_order_for_collection_finishes_without_shipping()
    {
        await using var shop = await Shop.OpenAsync(server);
        var processId = await shop.PlaceOrderAsync("order-1", isCollection: true);

        await shop.CompleteAsync(processId, "warehouse");
        var process = await shop.CompleteAsync(processId, "payments");

        process.IsCompleted.ShouldBeTrue();
        process.State.ShouldBe(OrderState.Preparing);
        (await shop.ReadOutboxAsync()).ShouldBe([
            new PrepareOrder(processId, OrderState.Preparing, "order-1"),
            new OrderFulfilled(processId, "order-1"),
        ]);
    }

    [Fact]
    public async Task The_waiting_time_starts_when_a_state_is_entered()
    {
        var opened = DateTimeOffset.UtcNow;
        await using var shop = await Shop.OpenAsync(server);
        var processId = await shop.PlaceOrderAsync("order-1");

        var started = await shop.ReadProcessAsync(processId);
        var stillPreparing = await shop.CompleteAsync(processId, "warehouse");
        var shipping = await shop.CompleteAsync(processId, "payments");
        var stillShipping = await shop.CompleteAsync(processId, "carrier");

        started.AwaitingSince.ShouldBeInRange(opened, DateTimeOffset.UtcNow);
        stillPreparing.AwaitingSince.ShouldBe(started.AwaitingSince);
        shipping.AwaitingSince.ShouldBeInRange(started.AwaitingSince.AddTicks(1), DateTimeOffset.UtcNow);
        stillShipping.AwaitingSince.ShouldBe(shipping.AwaitingSince);
    }

    [Fact]
    public async Task The_overdue_query_finds_only_unfinished_orders_that_have_waited_since_before_the_cutoff()
    {
        await using var shop = await Shop.OpenAsync(server);
        var overdue = await shop.PlaceOrderAsync("overdue");
        var finished = await shop.PlaceOrderAsync("finished", isCollection: true);
        await shop.CompleteAsync(finished, "warehouse");
        await shop.CompleteAsync(finished, "payments");
        var movedOn = await shop.PlaceOrderAsync("moved-on");
        await shop.CompleteAsync(movedOn, "warehouse");

        var cutoff = DateTimeOffset.UtcNow;
        await shop.CompleteAsync(overdue, "warehouse");
        await shop.CompleteAsync(movedOn, "payments");
        await shop.PlaceOrderAsync("new");

        var found = await shop.ReadAsync(db => db.Set<OrderFulfilment>()
            .Where(p => !p.IsCompleted && p.AwaitingSince < cutoff && p.RemainingParticipants.Any())
            .ToListAsync(CancellationToken));
        var order = found.ShouldHaveSingleItem();
        order.Id.ShouldBe(overdue);
        order.RemainingParticipants.ShouldBe(["payments"]);
    }
}

public sealed class SqlServerStartToFinishTests(SqlServer server) : StartToFinishTests(server);

public sealed class PostgreSqlStartToFinishTests(PostgreSqlServer server) : StartToFinishTests(server);
