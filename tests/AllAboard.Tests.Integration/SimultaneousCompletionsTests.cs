using AllAboard.Tests.Integration.Orders;
using AllAboard.Tests.Integration.Support;

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

using Shouldly;

using Xunit;

namespace AllAboard.Tests.Integration;

/// <summary>
/// Completes a process from several participants, or cancels it, at the same moment. The classes below run the tests on each database,
/// and on SQL Server with each way that it can read committed data.
/// </summary>
public abstract class SimultaneousCompletionsTests(IDatabaseServer server)
{
    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Only_one_of_two_last_completions_is_saved()
    {
        await using var shop = await OpenShopAsync();
        var processId = await shop.PlaceOrderAsync("order-1");

        var rejected = await CompleteBothAtOnceAsync(shop, processId);

        var process = await shop.ReadProcessAsync(processId);
        process.State.ShouldBe(OrderState.Preparing);
        process.AwaitedEntityId.ShouldBe("order-1");
        process.RemainingParticipants.ShouldBe([rejected.Participant]);
        process.IsCompleted.ShouldBeFalse();
        (await shop.ReadOutboxAsync()).ShouldBe([new PrepareOrder(processId, OrderState.Preparing, "order-1")]);
        var saved = rejected.Participant == "payments" ? "warehouse" : "payments";
        (await shop.ReadReceiptsAsync()).ShouldBe([saved]);
    }

    [Fact]
    public async Task Retrying_the_rejected_completion_advances_the_process_once()
    {
        await using var shop = await OpenShopAsync();
        var processId = await shop.PlaceOrderAsync("order-1");
        var rejected = await CompleteBothAtOnceAsync(shop, processId);

        (await ConsumeWithReceiptAsync(shop, rejected)).ShouldBeTrue();

        await ShouldHaveShippedOnceAsync(shop, processId);
        (await shop.ReadReceiptsAsync()).ShouldBe(["payments", "warehouse"]);
    }

    [Fact]
    public async Task Twenty_five_completions_at_once_advance_the_process_once()
    {
        await using var shop = await OpenShopAsync();
        string[] warehouses = [.. Enumerable.Range(1, 25).Select(number => $"warehouse-{number}")];
        var processId = await shop.StartStocktakeAsync("stocktake-1", warehouses);

        shop.SaveGate.HoldNext(warehouses.Length);
        // Throws if any of them runs out of attempts, or fails for another reason.
        await Task.WhenAll(warehouses.Select(warehouse => CompleteWithRetriesAsync(
            shop,
            new FanInCompletion<StocktakeState>(processId, StocktakeState.Counting, "stocktake-1", warehouse),
            maxAttempts: 25)));

        var process = await shop.ReadStocktakeAsync(processId);
        process.RemainingParticipants.ShouldBeEmpty();
        process.IsCompleted.ShouldBeTrue();
        (await shop.ReadOutboxAsync()).ShouldBe([
            new CountStock(processId, StocktakeState.Counting, "stocktake-1"),
            new StockCounted(processId, "stocktake-1"),
        ]);
    }

    [Fact]
    public async Task A_last_completion_that_loses_to_a_cancellation_never_ships_the_order()
    {
        await using var shop = await OpenShopAsync();
        var processId = await shop.PlaceOrderAsync("order-1");
        await shop.CompleteAsync(processId, "warehouse");
        var payments = new FanInCompletion<OrderState>(processId, OrderState.Preparing, "order-1", "payments");
        await using var scope = shop.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ShopDbContext>();
        var handler = scope.ServiceProvider.GetRequiredService<FanInHandler<OrderFulfilment, OrderState>>();

        (await handler.ApplyAsync(db, payments, CancellationToken)).ShouldBeTrue();
        (await shop.CancelAsync<OrderFulfilment, OrderState>(processId)).ShouldBeTrue();
        await Should.ThrowAsync<DbUpdateConcurrencyException>(() => db.SaveChangesAsync(CancellationToken));
        shop.Warnings.Messages.ShouldBeEmpty();

        (await shop.ConsumeAsync<OrderFulfilment, OrderState>(payments)).ShouldBeFalse();

        shop.Warnings.Messages.ShouldHaveSingleItem().ShouldContain($"process {processId} is finished.");
        (await shop.ReadProcessAsync(processId)).IsCompleted.ShouldBeTrue();
        (await shop.ReadOutboxAsync()).ShouldBe([
            new PrepareOrder(processId, OrderState.Preparing, "order-1"),
            new OrderCancelled(processId, OrderState.Preparing, "order-1"),
        ]);
    }

    [Fact]
    public async Task A_cancellation_that_loses_to_the_last_completion_cancels_the_order_in_its_new_state()
    {
        await using var shop = await OpenShopAsync();
        var processId = await shop.PlaceOrderAsync("order-1");
        await shop.CompleteAsync(processId, "warehouse");
        await using var scope = shop.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ShopDbContext>();
        var handler = scope.ServiceProvider.GetRequiredService<FanInHandler<OrderFulfilment, OrderState>>();

        (await handler.CancelAsync(db, processId, CancellationToken)).ShouldBeTrue();
        var shipping = await shop.CompleteAsync(processId, "payments");
        await Should.ThrowAsync<DbUpdateConcurrencyException>(() => db.SaveChangesAsync(CancellationToken));

        (await shop.CancelAsync<OrderFulfilment, OrderState>(processId)).ShouldBeTrue();

        var cancelled = await shop.ReadProcessAsync(processId);
        cancelled.State.ShouldBe(OrderState.Shipping);
        cancelled.IsCompleted.ShouldBeTrue();
        (await shop.ReadOutboxAsync()).ShouldBe([
            new PrepareOrder(processId, OrderState.Preparing, "order-1"),
            new ShipOrder(processId, OrderState.Shipping, shipping.AwaitedEntityId, "order-1"),
            new OrderCancelled(processId, OrderState.Shipping, "order-1"),
        ]);
    }

    /// <summary>Sets up the new database, if this server needs it.</summary>
    protected virtual Task PrepareDatabaseAsync(Shop shop) => Task.CompletedTask;

    private async Task<Shop> OpenShopAsync()
    {
        var shop = await Shop.OpenAsync(server);
        await PrepareDatabaseAsync(shop);
        return shop;
    }

    /// <summary>Completes both participants of an order, each having loaded it before the other saves.</summary>
    /// <returns>The completion that was rejected.</returns>
    private static async Task<FanInCompletion<OrderState>> CompleteBothAtOnceAsync(
        Shop shop,
        Guid processId)
    {
        var warehouse = new FanInCompletion<OrderState>(processId, OrderState.Preparing, "order-1", "warehouse");
        var payments = warehouse with { Participant = "payments" };

        shop.SaveGate.HoldNext(2);
        var errors = await Task.WhenAll(
            Record.ExceptionAsync(() => ConsumeWithReceiptAsync(shop, warehouse)).AsTask(),
            Record.ExceptionAsync(() => ConsumeWithReceiptAsync(shop, payments)).AsTask());

        errors.Where(error => error is not null).ShouldHaveSingleItem()
            .ShouldBeOfType<DbUpdateConcurrencyException>();
        return errors[0] is null ? payments : warehouse;
    }

    private static Task<bool> ConsumeWithReceiptAsync(Shop shop, FanInCompletion<OrderState> completion) =>
        shop.ConsumeAsync<OrderFulfilment, OrderState>(
            completion,
            new Receipt { Participant = completion.Participant });

    private static async Task ShouldHaveShippedOnceAsync(Shop shop, Guid processId)
    {
        var process = await shop.ReadProcessAsync(processId);
        process.State.ShouldBe(OrderState.Shipping);
        process.RemainingParticipants.ShouldBe(["carrier", "customs"]);
        (await shop.ReadOutboxAsync()).ShouldBe([
            new PrepareOrder(processId, OrderState.Preparing, "order-1"),
            new ShipOrder(processId, OrderState.Shipping, process.AwaitedEntityId, "order-1"),
        ]);
    }

    /// <summary>Retries only when another completion saved first, so that any other error fails the test.</summary>
    private static async Task CompleteWithRetriesAsync(
        Shop shop,
        FanInCompletion<StocktakeState> completion,
        int maxAttempts)
    {
        var saved = false;
        for (var attempt = 1; !saved; attempt++)
        {
            try
            {
                await shop.ConsumeAsync<Stocktake, StocktakeState>(completion);
                saved = true;
            }
            catch (DbUpdateConcurrencyException) when (attempt < maxAttempts)
            {
                // Another completion saved first.
            }
        }
    }
}

public abstract class SqlServerSimultaneousCompletionsTests(SqlServer server, bool readCommittedSnapshot)
    : SimultaneousCompletionsTests(server)
{
    protected override async Task PrepareDatabaseAsync(Shop shop)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        // EF Core turns it on when it creates a database.
        if (!readCommittedSnapshot)
        {
            await shop.ReadAsync(db => db.Database.ExecuteSqlRawAsync(
                "ALTER DATABASE CURRENT SET READ_COMMITTED_SNAPSHOT OFF WITH ROLLBACK IMMEDIATE",
                cancellationToken));
        }

        var isOn = await shop.ReadAsync(db => db.Database
            .SqlQuery<bool>($"SELECT is_read_committed_snapshot_on AS Value FROM sys.databases WHERE name = DB_NAME()")
            .SingleAsync(cancellationToken));
        isOn.ShouldBe(readCommittedSnapshot);
    }
}

public sealed class SqlServerSnapshotOnSimultaneousCompletionsTests(SqlServer server)
    : SqlServerSimultaneousCompletionsTests(server, readCommittedSnapshot: true);

public sealed class SqlServerSnapshotOffSimultaneousCompletionsTests(SqlServer server)
    : SqlServerSimultaneousCompletionsTests(server, readCommittedSnapshot: false);

public sealed class PostgreSqlSimultaneousCompletionsTests(PostgreSqlServer server)
    : SimultaneousCompletionsTests(server);
