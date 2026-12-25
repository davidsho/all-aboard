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
    private readonly ILogger _logger;

    public FanInHandler(IServiceScopeFactory scopes, ILogger<FanInHandler<TProcess, TState, TDbContext>> logger)
    {
        _scopes = scopes;
        _logger = logger;
    }

    /// <summary>
    /// Makes one attempt, in a DI scope of its own, and saves once. Any error goes to the caller, which must retry.
    /// A completion that the process isn't waiting for is logged as a warning and changes nothing.
    /// </summary>
    public async Task HandleAsync(FanInCompletion<TState> completion, CancellationToken cancellationToken = default)
    {
        var scope = _scopes.CreateAsyncScope();
        await using var _ = scope.ConfigureAwait(false);
        var db = scope.ServiceProvider.GetRequiredService<TDbContext>();
        var outbox = scope.ServiceProvider.GetRequiredService<IFanInOutbox>();

        var process = await db.Set<TProcess>()
            .SingleOrDefaultAsync(process => process.Id == completion.ProcessId, cancellationToken)
            .ConfigureAwait(false);
        if (process is not null && process.IsWaitingFor(completion))
        {
            await ApplyAsync(process, completion, db, outbox, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            LogIgnored(process, completion);
        }
    }

    private static async Task ApplyAsync(
        TProcess process,
        FanInCompletion<TState> completion,
        TDbContext db,
        IFanInOutbox outbox,
        CancellationToken cancellationToken)
    {
        db.RequireConcurrencyToken(process);
        process.Complete(completion.Participant);
        foreach (var message in process.PublishedMessages)
        {
            await outbox.AddAsync(db, message, cancellationToken).ConfigureAwait(false);
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    private void LogIgnored(TProcess? process, FanInCompletion<TState> completion)
    {
        var (processId, state, entityId, participant) = completion;
        if (process is null)
        {
            IgnoredCompletionLog.ProcessDoesNotExist(_logger, processId, state, entityId, participant);
        }
        else
        {
            var status = process.IsCompleted ? "finished" : "not waiting for it";
            var remaining = string.Join(", ", process.RemainingParticipants);
            IgnoredCompletionLog.ProcessIsNotWaitingForIt(
                _logger, processId, status, state, entityId, participant, remaining);
        }
    }
}
