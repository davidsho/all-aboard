namespace AllAboard;

/// <summary>
/// Base class for a process that waits for a list of participants to finish work on one entity, then moves on.
/// </summary>
/// <remarks>
/// Give your class a parameterless constructor, which can be private. Without one, EF Core runs your other constructor
/// on every load, which would publish the first event again.
/// </remarks>
/// <typeparam name="TState">The states that the process waits in. They are stored by name.</typeparam>
public abstract class FanInProcess<TState>
    where TState : struct, Enum
{
    private readonly List<object> _publishedMessages = [];

    public Guid Id { get; private set; } = Guid.CreateVersion7();

    /// <summary>The state being waited in, or the last one if the process is finished.</summary>
    public TState State { get; private set; }

    /// <summary>The entity that the participants are working on.</summary>
    public string AwaitedEntityId { get; private set; } = "";

    /// <summary>The participants that haven't completed the current state yet.</summary>
    public IReadOnlyList<string> RemainingParticipants { get; private set; } = [];

    /// <summary>When the current state was entered. Completions don't change it.</summary>
    public DateTimeOffset AwaitingSince { get; private set; }

    /// <summary>Whether the process is finished. The other properties keep their last values.</summary>
    public bool IsCompleted { get; private set; }

    /// <summary>What this instance has published since it was created or loaded, for the outbox.</summary>
    internal IReadOnlyList<object> PublishedMessages => _publishedMessages;

    /// <summary>
    /// Whether a completion counts. It doesn't if it is a duplicate, is for another state or entity, or comes from a
    /// participant that isn't expected. Names are compared exactly, including case.
    /// </summary>
    internal bool IsWaitingFor(FanInCompletion<TState> completion) =>
        !IsCompleted
        && EqualityComparer<TState>.Default.Equals(completion.State, State)
        && completion.EntityId == AwaitedEntityId
        && RemainingParticipants.Contains(completion.Participant);

    /// <summary>Stops waiting for a participant, and moves on if it was the last one.</summary>
    internal void Complete(string participant)
    {
        RemainingParticipants = [.. RemainingParticipants.Where(remaining => remaining != participant)];
        if (RemainingParticipants.Count == 0)
        {
            OnAllCompleted();
        }
    }

    /// <summary>
    /// Decides what happens once every participant has completed <see cref="State"/>. Call <see cref="Await"/> or
    /// <see cref="Finish"/>, then <see cref="Publish"/>. It runs again if a completion is retried, so it must do
    /// nothing else.
    /// </summary>
    protected abstract void OnAllCompleted();

    /// <summary>Enters a state and waits for every participant to complete it.</summary>
    /// <param name="state">The state to enter.</param>
    /// <param name="entityId">
    /// The entity to wait for. Never wait for the same state and entity twice in one process, because a late duplicate
    /// from the first wait would count towards the second.
    /// </param>
    /// <param name="participants">Who has to complete it.</param>
    protected void Await(TState state, string entityId, IReadOnlyCollection<string> participants)
    {
        State = state;
        AwaitedEntityId = entityId;
        RemainingParticipants = [.. participants];
        AwaitingSince = DateTimeOffset.UtcNow;
    }

    /// <summary>Ends the process.</summary>
    protected void Finish() => IsCompleted = true;

    /// <summary>Passes a message to your outbox, to be saved together with the process.</summary>
    protected void Publish(object message) => _publishedMessages.Add(message);
}
