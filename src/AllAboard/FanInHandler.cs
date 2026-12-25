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
    /// Retry everything, including your own changes, with a new one.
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
        var process = await db.Set<TProcess>()
            .SingleOrDefaultAsync(process => process.Id == completion.ProcessId, cancellationToken)
            .ConfigureAwait(false);
        var (processId, state, entityId, participant) = completion;
        var counted = false;
        if (process is null)
        {
            IgnoredCompletionLog.ProcessDoesNotExist(_logger, processId, state, entityId, participant);
        }
        else if (process.FindReasonToIgnore(completion) is { } reason)
        {
            var remaining = string.Join(", ", process.RemainingParticipants);
            IgnoredCompletionLog.CompletionDoesNotCount(
                _logger, processId, reason, state, entityId, participant, remaining);
        }
        else
        {
            db.RequireConcurrencyToken(process);
            process.Complete(participant);
            foreach (var message in process.PublishedMessages)
            {
                await _outbox.AddAsync(db, message, cancellationToken).ConfigureAwait(false);
            }

            counted = true;
        }

        return counted;
    }
}
