using AllAboard.Tests.Integration.Support;

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using Xunit;

namespace AllAboard.Tests.Integration.Orders;

/// <summary>A service that uses the library, set up as SPEC.md shows, with a new database of its own.</summary>
public sealed class Shop : IAsyncDisposable
{
    private readonly ServiceProvider _services;

    private Shop(IDatabaseServer server, IFanInOutbox outbox)
    {
        var database = $"shop_{Guid.NewGuid():N}";
        _services = new ServiceCollection()
            .AddLogging(logging => logging.AddProvider(Warnings))
            .AddSingleton(server)
            .AddDbContext<ShopDbContext>(options => server.Configure(options.AddInterceptors(SaveGate), database))
            .AddScoped(_ => outbox)
            .AddScoped<FanInHandler<OrderFulfilment, OrderState>>()
            .AddScoped<FanInHandler<Stocktake, StocktakeState>>()
            .AddScoped<FanInHandler<OrderChange, OrderChangeState>>()
            .AddScoped<FanInHandler<FaultyProcess, FaultyState>>()
            .BuildServiceProvider(validateScopes: true);
    }

    /// <summary>Lets a test make saves overlap.</summary>
    public SaveGate SaveGate { get; } = new();

    /// <summary>What the service has logged as a warning or worse.</summary>
    public RecordedWarnings Warnings { get; } = new();

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    public static async Task<Shop> OpenAsync(IDatabaseServer server, IFanInOutbox? outbox = null)
    {
        var shop = new Shop(server, outbox ?? new ShopOutbox());
        await shop.ReadAsync(db => db.Database.EnsureCreatedAsync(CancellationToken));
        return shop;
    }

    public ValueTask DisposeAsync() => _services.DisposeAsync();

    /// <summary>A DI scope, such as the one that a consumer handles a message in.</summary>
    public AsyncServiceScope CreateScope() => _services.CreateAsyncScope();

    /// <summary>Adds an order and starts its process, then saves both at once unless told not to.</summary>
    /// <returns>The process ID.</returns>
    public async Task<Guid> PlaceOrderAsync(string orderId, bool isCollection = false, bool save = true)
    {
        await using var scope = _services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ShopDbContext>();
        var outbox = scope.ServiceProvider.GetRequiredService<IFanInOutbox>();
        var order = new Order { Id = orderId, IsCollection = isCollection };
        var process = new OrderFulfilment(order.Id, order.IsCollection);

        db.Add(order);
        await db.StartAsync(process, outbox, CancellationToken);
        if (save)
        {
            await db.SaveChangesAsync(CancellationToken);
        }

        return process.Id;
    }

    /// <summary>Starts a stocktake that waits for these warehouses.</summary>
    /// <returns>The process ID.</returns>
    public async Task<Guid> StartStocktakeAsync(
        string stocktakeId,
        IReadOnlyCollection<string> warehouses,
        bool cannotFinish = false,
        bool needsApproval = false)
    {
        await using var scope = _services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ShopDbContext>();
        var process = new Stocktake(stocktakeId, warehouses, cannotFinish, needsApproval);
        await db.StartAsync(process, scope.ServiceProvider.GetRequiredService<IFanInOutbox>(), CancellationToken);
        await db.SaveChangesAsync(CancellationToken);
        return process.Id;
    }

    /// <summary>Starts a change to an order, which waits for a decision.</summary>
    /// <returns>The change, as it was saved.</returns>
    public async Task<OrderChange> StartOrderChangeAsync(string orderId)
    {
        await using var scope = _services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ShopDbContext>();
        var process = new OrderChange(orderId);
        await db.StartAsync(process, scope.ServiceProvider.GetRequiredService<IFanInOutbox>(), CancellationToken);
        await db.SaveChangesAsync(CancellationToken);
        return await ReadOrderChangeAsync(process.Id);
    }

    /// <summary>
    /// Makes one attempt at a request to decide on an order change, as the example in SPEC.md does. It sends back when
    /// the wait that the client saw began.
    /// </summary>
    /// <returns>Whether the request counted.</returns>
    public async Task<bool> DecideAsync(
        Guid changeId,
        OrderChangeState state,
        DateTimeOffset awaitingSince,
        OrderChangeDecision decision,
        object? ownRow = null,
        bool save = true)
    {
        await using var scope = _services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ShopDbContext>();
        var handler = scope.ServiceProvider.GetRequiredService<FanInHandler<OrderChange, OrderChangeState>>();
        var change = await db.Set<OrderChange>().FindAsync([changeId], CancellationToken);
        var counted = false;
        if (change is not null && change.AwaitingSince == awaitingSince)
        {
            change.Decide(decision);
            counted = await handler.AdvanceAsync(db, changeId, state, CancellationToken);
        }

        if (counted && ownRow is not null)
        {
            db.Add(ownRow);
        }

        if (counted && save)
        {
            await db.SaveChangesAsync(CancellationToken);
        }

        return counted;
    }

    /// <summary>Makes a decision on an order change as it is now.</summary>
    /// <returns>The change afterwards.</returns>
    public async Task<OrderChange> DecideAsync(Guid changeId, OrderChangeDecision decision)
    {
        var change = await ReadOrderChangeAsync(changeId);
        await DecideAsync(changeId, change.State, change.AwaitingSince, decision);
        return await ReadOrderChangeAsync(changeId);
    }

    /// <summary>Advances a process in a scope of its own, and saves even if that doesn't count.</summary>
    /// <returns>Whether it counted.</returns>
    public async Task<bool> AdvanceAsync<TProcess, TState>(Guid processId, TState state)
        where TProcess : FanInProcess<TState>
        where TState : struct, Enum
    {
        await using var scope = _services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ShopDbContext>();
        var handler = scope.ServiceProvider.GetRequiredService<FanInHandler<TProcess, TState>>();
        var counted = await handler.AdvanceAsync(db, processId, state, CancellationToken);
        await db.SaveChangesAsync(CancellationToken);
        return counted;
    }

    /// <summary>
    /// Makes one attempt at cancelling a process, in a scope of its own. It adds the caller's own row, if there is one,
    /// and saves unless told not to, even if cancelling doesn't count.
    /// </summary>
    /// <returns>Whether it counted.</returns>
    public async Task<bool> CancelAsync<TProcess, TState>(Guid processId, object? ownRow = null, bool save = true)
        where TProcess : FanInProcess<TState>
        where TState : struct, Enum
    {
        await using var scope = _services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ShopDbContext>();
        var handler = scope.ServiceProvider.GetRequiredService<FanInHandler<TProcess, TState>>();
        var counted = await handler.CancelAsync(db, processId, CancellationToken);
        if (ownRow is not null)
        {
            db.Add(ownRow);
        }

        if (save)
        {
            await db.SaveChangesAsync(CancellationToken);
        }

        return counted;
    }

    /// <summary>
    /// Makes one attempt at a completion, as a consumer does: in a scope of its own, with a change of its own if it has
    /// one, and with one save unless told not to.
    /// </summary>
    /// <returns>Whether the completion counted.</returns>
    public async Task<bool> ConsumeAsync<TProcess, TState>(
        FanInCompletion<TState> completion,
        object? ownRow = null,
        bool save = true)
        where TProcess : FanInProcess<TState>
        where TState : struct, Enum
    {
        await using var scope = _services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ShopDbContext>();
        var handler = scope.ServiceProvider.GetRequiredService<FanInHandler<TProcess, TState>>();
        if (ownRow is not null)
        {
            db.Add(ownRow);
        }

        var counted = await handler.ApplyAsync(db, completion, CancellationToken);
        if (save)
        {
            await db.SaveChangesAsync(CancellationToken);
        }

        return counted;
    }

    /// <summary>Reports that a participant has completed what the process is waiting for now.</summary>
    /// <returns>The process afterwards.</returns>
    public async Task<OrderFulfilment> CompleteAsync(Guid processId, string participant)
    {
        var process = await ReadProcessAsync(processId);
        await ConsumeAsync<OrderFulfilment, OrderState>(
            new FanInCompletion<OrderState>(processId, process.State, process.AwaitedEntityId, participant));
        return await ReadProcessAsync(processId);
    }

    public Task<Stocktake> ReadStocktakeAsync(Guid processId) =>
        ReadAsync(db => db.Set<Stocktake>().SingleAsync(process => process.Id == processId, CancellationToken));

    public Task<OrderChange> ReadOrderChangeAsync(Guid processId) =>
        ReadAsync(db => db.Set<OrderChange>().SingleAsync(process => process.Id == processId, CancellationToken));

    public Task<OrderFulfilment> ReadProcessAsync(Guid processId) =>
        ReadAsync(db => db.Set<OrderFulfilment>().SingleAsync(process => process.Id == processId, CancellationToken));

    /// <summary>Every message in the outbox, oldest first.</summary>
    public async Task<IReadOnlyList<object>> ReadOutboxAsync()
    {
        var rows = await ReadAsync(db =>
            db.Set<OutboxMessage>().OrderBy(message => message.Id).ToListAsync(CancellationToken));
        return [.. rows.Select(row => row.ToMessage())];
    }

    /// <summary>The participant on every stored receipt, in alphabetical order.</summary>
    public async Task<IReadOnlyList<string>> ReadReceiptsAsync() =>
        await ReadAsync(db => db.Set<Receipt>()
            .Select(receipt => receipt.Participant)
            .OrderBy(participant => participant)
            .ToListAsync(CancellationToken));

    /// <summary>Reads with a context of its own, so that the result comes from the database.</summary>
    public async Task<T> ReadAsync<T>(Func<ShopDbContext, Task<T>> read)
    {
        await using var scope = _services.CreateAsyncScope();
        return await read(scope.ServiceProvider.GetRequiredService<ShopDbContext>());
    }
}
