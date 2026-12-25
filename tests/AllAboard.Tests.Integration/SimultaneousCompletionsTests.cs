using AllAboard.Tests.Integration.Orders;
using AllAboard.Tests.Integration.Support;

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

using Shouldly;

using Xunit;

namespace AllAboard.Tests.Integration;

/// <summary>
/// Completes a process from several participants at the same moment. The classes below run the tests on each database,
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

        var rejected = await CompleteBothAtOnceAsync(shop, processId, shop.OrderHandler);

        var process = await shop.ReadProcessAsync(processId);
        process.State.ShouldBe(OrderState.Preparing);
        process.AwaitedEntityId.ShouldBe("order-1");
        process.RemainingParticipants.ShouldBe([rejected.Participant]);
        process.IsCompleted.ShouldBeFalse();
        (await shop.ReadOutboxAsync()).ShouldBe([new PrepareOrder(processId, OrderState.Preparing, "order-1")]);
    }

    [Fact]
    public async Task Retrying_the_rejected_completion_advances_the_process_once()
    {
        await using var shop = await OpenShopAsync();
        var processId = await shop.PlaceOrderAsync("order-1");
        var rejected = await CompleteBothAtOnceAsync(shop, processId, shop.OrderHandler);

        await shop.OrderHandler.HandleAsync(rejected, CancellationToken);

        await ShouldHaveShippedOnceAsync(shop, processId);
    }

    [Fact]
    public async Task The_retry_can_use_the_same_scope()
    {
        await using var shop = await OpenShopAsync();
        var processId = await shop.PlaceOrderAsync("order-1");
        await using var scope = shop.CreateScope();
        // The consumer's own context keeps the process as it was before the other completion.
        await scope.ServiceProvider.GetRequiredService<ShopDbContext>().Set<OrderFulfilment>()
            .SingleAsync(process => process.Id == processId, CancellationToken);
        var handler = scope.ServiceProvider
            .GetRequiredService<FanInHandler<OrderFulfilment, OrderState, ShopDbContext>>();

        var rejected = await CompleteBothAtOnceAsync(shop, processId, handler);
        await handler.HandleAsync(rejected, CancellationToken);

        await ShouldHaveShippedOnceAsync(shop, processId);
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

        var process = await shop.ReadAsync(db => db.Set<Stocktake>().SingleAsync(CancellationToken));
        process.RemainingParticipants.ShouldBeEmpty();
        process.IsCompleted.ShouldBeTrue();
        (await shop.ReadOutboxAsync()).ShouldBe([
            new CountStock(processId, StocktakeState.Counting, "stocktake-1"),
            new StockCounted(processId, "stocktake-1"),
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
        Guid processId,
        FanInHandler<OrderFulfilment, OrderState, ShopDbContext> handler)
    {
        var warehouse = new FanInCompletion<OrderState>(processId, OrderState.Preparing, "order-1", "warehouse");
        var payments = warehouse with { Participant = "payments" };

        shop.SaveGate.HoldNext(2);
        var errors = await Task.WhenAll(
            Record.ExceptionAsync(() => handler.HandleAsync(warehouse, CancellationToken)).AsTask(),
            Record.ExceptionAsync(() => handler.HandleAsync(payments, CancellationToken)).AsTask());

        errors.Where(error => error is not null).ShouldHaveSingleItem()
            .ShouldBeOfType<DbUpdateConcurrencyException>();
        return errors[0] is null ? payments : warehouse;
    }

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
                await shop.StocktakeHandler.HandleAsync(completion, CancellationToken);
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
