using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace AllAboard;

/// <summary>Applies completions, requests and cancellations to their processes. Register it as scoped.</summary>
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
    /// error if <paramref name="db"/> loaded the process and holds an unsaved completion, request or cancellation for
    /// it, because that could be the failed attempt.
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
            db.RefuseUnsavedAttempt(process);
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

    /// <summary>
    /// Moves a process on from a state that it entered with <c>AwaitRequest</c>. Nothing is stored until you call
    /// <see cref="DbContext.SaveChangesAsync(CancellationToken)"/>, which can save your own changes with it.
    /// </summary>
    /// <remarks>
    /// If this or the save throws, don't use <paramref name="db"/> again, because it still holds the failed attempt.
    /// Retry everything, including your own changes, with a new one. If <paramref name="db"/> loaded the process and
    /// holds an unsaved completion, request or cancellation for it, this throws, because that could be the failed
    /// attempt.
    /// </remarks>
    /// <param name="db">The context to load the process with, and to save it with afterwards.</param>
    /// <param name="processId">The process to advance.</param>
    /// <param name="state">The state that the request is for.</param>
    /// <param name="cancellationToken">Cancels loading the process and adding its messages.</param>
    /// <returns>
    /// Whether the request counted. It doesn't if the process is missing, finished, in another state or waiting for
    /// participants. It then changes nothing and logs nothing, so tell whoever sent the request. Don't save if you have
    /// already set the request's data on the process.
    /// </returns>
    public async Task<bool> AdvanceAsync(
        DbContext db,
        Guid processId,
        TState state,
        CancellationToken cancellationToken = default)
    {
        var process = await db.Set<TProcess>().FindAsync([processId], cancellationToken).ConfigureAwait(false);
        var counted = false;
        if (process is not null)
        {
            // Even if it would count, because a failed attempt can leave the process waiting in the same state.
            db.RefuseUnsavedAttempt(process);
            if (process.IsAwaitingRequestIn(state))
            {
                db.RequireConcurrencyToken(process);
                process.MoveOn();
                await db.AddMessagesAsync(process, _outbox, cancellationToken).ConfigureAwait(false);
                counted = true;
            }
        }

        return counted;
    }

    /// <summary>
    /// Ends a process early, whatever it is waiting for. Nothing is stored until you call
    /// <see cref="DbContext.SaveChangesAsync(CancellationToken)"/>, which can save your own changes with it.
    /// </summary>
    /// <remarks>
    /// If only some states can be cancelled, check the state first with the same <paramref name="db"/>. If this or the
    /// save throws, don't use <paramref name="db"/> again, because it still holds the failed attempt. Retry everything,
    /// including that check and your own changes, with a new one. If <paramref name="db"/> loaded the process and holds
    /// an unsaved completion, request or cancellation for it, this throws, because that could be the failed attempt.
    /// </remarks>
    /// <param name="db">The context to load the process with, and to save it with afterwards.</param>
    /// <param name="processId">The process to cancel.</param>
    /// <param name="cancellationToken">Cancels loading the process and adding its messages, not the process.</param>
    /// <returns>
    /// Whether the cancellation counted. It doesn't if the process is missing or already finished. It then changes
    /// nothing and logs nothing, so tell whoever asked for it.
    /// </returns>
    public async Task<bool> CancelAsync(DbContext db, Guid processId, CancellationToken cancellationToken = default)
    {
        var process = await db.Set<TProcess>().FindAsync([processId], cancellationToken).ConfigureAwait(false);
        var counted = false;
        if (process is not null)
        {
            db.RefuseUnsavedAttempt(process);
            if (!process.IsCompleted)
            {
                db.RequireConcurrencyToken(process);
                process.Cancel();
                await db.AddMessagesAsync(process, _outbox, cancellationToken).ConfigureAwait(false);
                counted = true;
            }
        }

        return counted;
    }
}
