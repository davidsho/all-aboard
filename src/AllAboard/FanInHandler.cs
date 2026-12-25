using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace AllAboard;

/// <summary>Applies completions to their processes. Register it as scoped.</summary>
public sealed class FanInHandler<TProcess, TState>
    where TProcess : FanInProcess<TState>
    where TState : struct, Enum
{
    private readonly IFanInOutbox _outbox;
    private readonly ILogger _logger;

    public FanInHandler(IFanInOutbox outbox, ILogger<FanInHandler<TProcess, TState>> logger)
    {
        _outbox = outbox;
        _logger = logger;
    }

    /// <summary>
    /// Applies one completion to <paramref name="db"/>. Nothing is stored until you call
    /// <see cref="DbContext.SaveChangesAsync(CancellationToken)"/>, which can save your own changes with it.
    /// </summary>
    /// <remarks>
    /// If this or the save throws, don't use <paramref name="db"/> again, because it still holds the failed attempt.
    /// Retry everything, including your own changes, with a new one. A completion that doesn't count is refused with an
    /// error if <paramref name="db"/> loaded the process and holds an unsaved completion for it, because that could be
    /// the failed attempt.
    /// </remarks>
    /// <returns>
    /// Whether the completion counted. One that the process isn't waiting for doesn't. It changes nothing and is logged
    /// as a warning.
    /// </returns>
    public async Task<bool> ApplyAsync(
        DbContext db,
        FanInCompletion<TState> completion,
        CancellationToken cancellationToken = default)
    {
        // Not a query, which wouldn't find a process that was started with this context but isn't saved yet.
        var process = await db.Set<TProcess>()
            .FindAsync([completion.ProcessId], cancellationToken)
            .ConfigureAwait(false);
        var (processId, state, entityId, participant) = completion;
        var counted = false;
        if (process is null)
        {
            IgnoredCompletionLog.ProcessDoesNotExist(_logger, processId, state, entityId, participant);
        }
        else if (process.FindReasonToIgnore(completion) is { } reason)
        {
            db.RefuseUnsavedCompletion(process);
            var remaining = string.Join(", ", process.RemainingParticipants);
            IgnoredCompletionLog.CompletionDoesNotCount(
                _logger, processId, reason, state, entityId, participant, remaining);
        }
        else
        {
            db.RequireConcurrencyToken(process);
            process.Complete(participant);
            await db.AddMessagesAsync(process, _outbox, cancellationToken).ConfigureAwait(false);
            counted = true;
        }

        return counted;
    }
}
