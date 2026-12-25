namespace AllAboard;

/// <summary>
/// Reports that a participant has finished its work. The process ID, state and entity ID are the ones from the message
/// that asked for it.
/// </summary>
public sealed record FanInCompletion<TState>(Guid ProcessId, TState State, string EntityId, string Participant)
    where TState : struct, Enum;
