using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AllAboard;

/// <summary>Applies one completion to its process. Register it as a singleton.</summary>
public sealed class FanInHandler<TProcess, TState, TDbContext>
    where TProcess : FanInProcess<TState>
    where TState : struct, Enum
    where TDbContext : DbContext
{
    private readonly IServiceScopeFactory _scopes;
    // Nothing uses it until the handler ignores completions that do not count (#5).
    private readonly ILogger _logger;

    public FanInHandler(IServiceScopeFactory scopes, ILogger<FanInHandler<TProcess, TState, TDbContext>> logger)
    {
        _scopes = scopes;
        _logger = logger;
    }

    /// <summary>
    /// Makes one attempt, in a DI scope of its own, and saves once. Any error goes to the caller, which must retry.
    /// </summary>
    public async Task HandleAsync(FanInCompletion<TState> completion, CancellationToken cancellationToken = default)
    {
        var scope = _scopes.CreateAsyncScope();
        await using var _ = scope.ConfigureAwait(false);
        var db = scope.ServiceProvider.GetRequiredService<TDbContext>();
        var outbox = scope.ServiceProvider.GetRequiredService<IFanInOutbox>();

        var process = await db.Set<TProcess>()
            .SingleAsync(process => process.Id == completion.ProcessId, cancellationToken)
            .ConfigureAwait(false);
        db.RequireConcurrencyToken(process);
        process.Complete(completion.Participant);
        foreach (var message in process.PublishedMessages)
        {
            await outbox.AddAsync(db, message, cancellationToken).ConfigureAwait(false);
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }
}
