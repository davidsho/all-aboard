using AllAboard.Tests.Integration.Orders;
using AllAboard.Tests.Integration.Support;

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

using Shouldly;

using Xunit;

namespace AllAboard.Tests.Integration;

/// <summary>
/// Uses a process whose mapping has no concurrency token. The classes below run the tests on each database.
/// </summary>
public abstract class MissingConcurrencyTokenTests(IDatabaseServer server)
{
    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Starting_a_process_is_refused()
    {
        await using var services = await OpenAsync();
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<UnsafeContext>();

        var error = await Should.ThrowAsync<InvalidOperationException>(() =>
            db.StartAsync(new Stocktake("stocktake-1", ["north"]), new ShopOutbox(), CancellationToken));

        ShouldSayWhatToAdd(error);
        // Even if the caller carries on and saves.
        await db.SaveChangesAsync(CancellationToken);
        (await db.Set<Stocktake>().CountAsync(CancellationToken)).ShouldBe(0);
        (await db.Set<OutboxMessage>().CountAsync(CancellationToken)).ShouldBe(0);
    }

    [Fact]
    public async Task Handling_a_completion_is_refused()
    {
        await using var services = await OpenAsync();
        var process = new Stocktake("stocktake-1", ["north"]);
        await using (var scope = services.CreateAsyncScope())
        {
            // Not with StartAsync, which would refuse it.
            var db = scope.ServiceProvider.GetRequiredService<UnsafeContext>();
            db.Add(process);
            await db.SaveChangesAsync(CancellationToken);
        }

        await using var consumerScope = services.CreateAsyncScope();
        var consumerDb = consumerScope.ServiceProvider.GetRequiredService<UnsafeContext>();
        var handler = consumerScope.ServiceProvider.GetRequiredService<FanInHandler<Stocktake, StocktakeState>>();
        var error = await Should.ThrowAsync<InvalidOperationException>(() => handler.ApplyAsync(
            consumerDb,
            new FanInCompletion<StocktakeState>(process.Id, StocktakeState.Counting, "stocktake-1", "north"),
            CancellationToken));

        ShouldSayWhatToAdd(error);
        // Even if the caller carries on and saves.
        await consumerDb.SaveChangesAsync(CancellationToken);
        await using var readScope = services.CreateAsyncScope();
        var reader = readScope.ServiceProvider.GetRequiredService<UnsafeContext>();
        var saved = await reader.Set<Stocktake>().SingleAsync(CancellationToken);
        saved.RemainingParticipants.ShouldBe(["north"]);
        saved.IsCompleted.ShouldBeFalse();
        (await reader.Set<OutboxMessage>().CountAsync(CancellationToken)).ShouldBe(0);
    }

    [Fact]
    public async Task Advancing_a_process_is_refused()
    {
        await using var services = await OpenAsync();
        var process = new OrderChange("order-1");
        process.Decide(OrderChangeDecision.Withdraw);
        await using (var scope = services.CreateAsyncScope())
        {
            // Not with StartAsync, which would refuse it.
            var db = scope.ServiceProvider.GetRequiredService<UnsafeContext>();
            db.Add(process);
            await db.SaveChangesAsync(CancellationToken);
        }

        await using var requestScope = services.CreateAsyncScope();
        var requestDb = requestScope.ServiceProvider.GetRequiredService<UnsafeContext>();
        var handler = requestScope.ServiceProvider.GetRequiredService<FanInHandler<OrderChange, OrderChangeState>>();
        var error = await Should.ThrowAsync<InvalidOperationException>(() =>
            handler.AdvanceAsync(requestDb, process.Id, OrderChangeState.Created, CancellationToken));

        ShouldSayWhatToAdd(error, nameof(OrderChange));
        // Even if the caller carries on and saves.
        await requestDb.SaveChangesAsync(CancellationToken);
        await using var readScope = services.CreateAsyncScope();
        var reader = readScope.ServiceProvider.GetRequiredService<UnsafeContext>();
        (await reader.Set<OrderChange>().SingleAsync(CancellationToken)).IsCompleted.ShouldBeFalse();
        (await reader.Set<OutboxMessage>().CountAsync(CancellationToken)).ShouldBe(0);
    }

    [Fact]
    public async Task Cancelling_a_process_is_refused()
    {
        await using var services = await OpenAsync();
        var process = new Stocktake("stocktake-1", ["north"]);
        await using (var scope = services.CreateAsyncScope())
        {
            // Not with StartAsync, which would refuse it.
            var db = scope.ServiceProvider.GetRequiredService<UnsafeContext>();
            db.Add(process);
            await db.SaveChangesAsync(CancellationToken);
        }

        await using var cancelScope = services.CreateAsyncScope();
        var cancelDb = cancelScope.ServiceProvider.GetRequiredService<UnsafeContext>();
        var handler = cancelScope.ServiceProvider.GetRequiredService<FanInHandler<Stocktake, StocktakeState>>();
        var error = await Should.ThrowAsync<InvalidOperationException>(() =>
            handler.CancelAsync(cancelDb, process.Id, CancellationToken));

        ShouldSayWhatToAdd(error);
        // Even if the caller carries on and saves.
        await cancelDb.SaveChangesAsync(CancellationToken);
        await using var readScope = services.CreateAsyncScope();
        var reader = readScope.ServiceProvider.GetRequiredService<UnsafeContext>();
        (await reader.Set<Stocktake>().SingleAsync(CancellationToken)).IsCompleted.ShouldBeFalse();
    }

    private static void ShouldSayWhatToAdd(InvalidOperationException error, string process = nameof(Stocktake))
    {
        error.Message.ShouldContain(process);
        error.Message.ShouldContain("concurrency token");
        error.Message.ShouldContain("IsRowVersion()");
    }

    private async Task<ServiceProvider> OpenAsync()
    {
        var database = $"unsafe_{Guid.NewGuid():N}";
        var services = new ServiceCollection()
            .AddLogging()
            .AddDbContext<UnsafeContext>(options => server.Configure(options, database))
            .AddScoped<IFanInOutbox, ShopOutbox>()
            .AddScoped<FanInHandler<Stocktake, StocktakeState>>()
            .AddScoped<FanInHandler<OrderChange, OrderChangeState>>()
            .BuildServiceProvider(validateScopes: true);
        await using var scope = services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<UnsafeContext>().Database.EnsureCreatedAsync(CancellationToken);
        return services;
    }

    private sealed class UnsafeContext(DbContextOptions<UnsafeContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<OutboxMessage>();
            modelBuilder.ApplyConfiguration(new FanInProcessConfiguration<Stocktake, StocktakeState>());
            modelBuilder.ApplyConfiguration(new FanInProcessConfiguration<OrderChange, OrderChangeState>());
        }
    }
}

public sealed class SqlServerMissingConcurrencyTokenTests(SqlServer server) : MissingConcurrencyTokenTests(server);

public sealed class PostgreSqlMissingConcurrencyTokenTests(PostgreSqlServer server)
    : MissingConcurrencyTokenTests(server);
