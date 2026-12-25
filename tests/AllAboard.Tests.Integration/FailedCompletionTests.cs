using System.Data.Common;

using AllAboard.Tests.Integration.Orders;
using AllAboard.Tests.Integration.Support;

using Microsoft.EntityFrameworkCore;

using Shouldly;

using Xunit;

namespace AllAboard.Tests.Integration;

/// <summary>Fails while the last completion is handled. The classes below run the tests on each database.</summary>
public abstract class FailedCompletionTests(IDatabaseServer server)
{
    [Fact]
    public async Task Nothing_is_saved_if_the_outbox_throws_and_the_completion_works_when_sent_again()
    {
        var error = new IOException("The outbox failed.");
        var outbox = new FailingOutbox();
        await using var shop = await Shop.OpenAsync(server, outbox);
        var processId = await PlaceOrderWaitingForPaymentsAsync(shop);

        outbox.AfterAdding = _ => throw error;
        var thrown = await Should.ThrowAsync<IOException>(() => shop.CompleteAsync(processId, "payments"));

        thrown.ShouldBeSameAs(error);
        await ShouldStillBeWaitingForPaymentsAsync(shop, processId);
        outbox.AfterAdding = null;
        await ShouldShipWhenSentAgainAsync(shop, processId);
    }

    [Fact]
    public async Task Nothing_is_saved_if_the_save_fails_and_the_completion_works_when_sent_again()
    {
        var outbox = new FailingOutbox();
        await using var shop = await Shop.OpenAsync(server, outbox);
        var processId = await PlaceOrderWaitingForPaymentsAsync(shop);

        // The database refuses a second order with the same ID, and so the whole save.
        outbox.AfterAdding = db => db.Add(new Order { Id = "order-1", IsCollection = false });
        var thrown = await Should.ThrowAsync<DbUpdateException>(() => shop.CompleteAsync(processId, "payments"));

        thrown.InnerException.ShouldBeAssignableTo<DbException>();
        await ShouldStillBeWaitingForPaymentsAsync(shop, processId);
        outbox.AfterAdding = null;
        await ShouldShipWhenSentAgainAsync(shop, processId);
    }

    [Fact]
    public async Task Nothing_is_saved_if_the_transition_throws()
    {
        await using var shop = await Shop.OpenAsync(server);
        var processId = await shop.StartStocktakeAsync("stocktake-1", ["north"], cannotFinish: true);

        var thrown = await Should.ThrowAsync<InvalidOperationException>(() => shop.StocktakeHandler.HandleAsync(
            new FanInCompletion<StocktakeState>(processId, StocktakeState.Counting, "stocktake-1", "north"),
            TestContext.Current.CancellationToken));

        thrown.Message.ShouldBe("The stocktake cannot finish.");
        var process = await shop.ReadStocktakeAsync(processId);
        process.RemainingParticipants.ShouldBe(["north"]);
        process.IsCompleted.ShouldBeFalse();
        (await shop.ReadOutboxAsync()).ShouldBe([new CountStock(processId, StocktakeState.Counting, "stocktake-1")]);
    }

    private static async Task<Guid> PlaceOrderWaitingForPaymentsAsync(Shop shop)
    {
        var processId = await shop.PlaceOrderAsync("order-1");
        await shop.CompleteAsync(processId, "warehouse");
        return processId;
    }

    private static async Task ShouldStillBeWaitingForPaymentsAsync(Shop shop, Guid processId)
    {
        var process = await shop.ReadProcessAsync(processId);
        process.State.ShouldBe(OrderState.Preparing);
        process.AwaitedEntityId.ShouldBe("order-1");
        process.RemainingParticipants.ShouldBe(["payments"]);
        (await shop.ReadOutboxAsync()).ShouldBe([new PrepareOrder(processId, OrderState.Preparing, "order-1")]);
    }

    private static async Task ShouldShipWhenSentAgainAsync(Shop shop, Guid processId)
    {
        var process = await shop.CompleteAsync(processId, "payments");
        process.State.ShouldBe(OrderState.Shipping);
        (await shop.ReadOutboxAsync()).ShouldBe([
            new PrepareOrder(processId, OrderState.Preparing, "order-1"),
            new ShipOrder(processId, OrderState.Shipping, process.AwaitedEntityId, "order-1"),
        ]);
    }

    /// <summary>Adds the message as usual, and then does whatever the test wants to go wrong.</summary>
    private sealed class FailingOutbox : IFanInOutbox
    {
        private readonly ShopOutbox _outbox = new();

        public Action<DbContext>? AfterAdding { get; set; }

        public async Task AddAsync(DbContext db, object message, CancellationToken cancellationToken)
        {
            await _outbox.AddAsync(db, message, cancellationToken);
            AfterAdding?.Invoke(db);
        }
    }
}

public sealed class SqlServerFailedCompletionTests(SqlServer server) : FailedCompletionTests(server);

public sealed class PostgreSqlFailedCompletionTests(PostgreSqlServer server) : FailedCompletionTests(server);
