using Microsoft.Extensions.Logging;

namespace AllAboard;

/// <summary>The warnings about completions that don't count.</summary>
internal static partial class IgnoredCompletionLog
{
    [LoggerMessage(
        EventId = 1,
        Level = LogLevel.Warning,
        Message = "Ignored a completion because process {ProcessId} does not exist. It was for state '{State}' and "
            + "entity '{EntityId}', from participant '{Participant}'.")]
    public static partial void ProcessDoesNotExist(
        ILogger logger, Guid processId, Enum state, string entityId, string participant);

    [LoggerMessage(
        EventId = 2,
        Level = LogLevel.Warning,
        Message = "Ignored a completion because process {ProcessId} {Reason}. It was for state '{State}' and "
            + "entity '{EntityId}', from participant '{Participant}'. Still outstanding: [{RemainingParticipants}].")]
    public static partial void CompletionDoesNotCount(
        ILogger logger,
        Guid processId,
        string reason,
        Enum state,
        string entityId,
        string participant,
        string remainingParticipants);
}
