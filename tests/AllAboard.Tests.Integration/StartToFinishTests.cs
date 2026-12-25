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
}

public sealed class SqlServerStartToFinishTests(SqlServer server) : StartToFinishTests(server);

public sealed class PostgreSqlStartToFinishTests(PostgreSqlServer server) : StartToFinishTests(server);
