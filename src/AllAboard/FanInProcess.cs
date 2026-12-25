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

    // Whether this instance has called Await or Finish since it was created or loaded, or since ForgetMove.
    private bool _hasMoved;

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

    /// <summary>What this instance has published but not yet passed to the outbox.</summary>
    internal IReadOnlyList<object> PublishedMessages => _publishedMessages;

    /// <summary>
    /// Says why a completion doesn't count, or returns null if it does. A duplicate looks the same as a participant
    /// that was never expected. Names are compared exactly, including case.
    /// </summary>
    internal string? FindReasonToIgnore(FanInCompletion<TState> completion) =>
        completion switch
        {
            _ when IsCompleted => "is finished",
            _ when !EqualityComparer<TState>.Default.Equals(completion.State, State) => $"is in state '{State}'",
            _ when completion.EntityId != AwaitedEntityId => $"is waiting for entity '{AwaitedEntityId}'",
            _ when !RemainingParticipants.Contains(completion.Participant) => "is not waiting for that participant",
            _ => null,
        };

    /// <summary>Stops waiting for a participant, and moves on if it was the last one.</summary>
    internal void Complete(string participant)
    {
        RemainingParticipants = [.. RemainingParticipants.Where(remaining => remaining != participant)];
        if (RemainingParticipants.Count == 0)
        {
            OnAllCompleted();
            ValidateMove();
        }
    }

    /// <summary>
    /// Throws if the process was created, or made its transition, in a way that would leave it waiting forever.
    /// </summary>
    internal void ValidateMove()
    {
        if (!_hasMoved)
        {
            throw new InvalidOperationException(
                $"'{GetType().Name}' was created, or returned from OnAllCompleted, without calling Await or Finish, "
                + "so it would never move on. If you are retrying a failed start, create a new process.");
        }

        if (!IsCompleted && _publishedMessages.Count == 0)
        {
            throw new InvalidOperationException(
                $"'{GetType().Name}' called Await without publishing anything, so its participants would not know "
                + "to start. Call Publish after Await.");
        }
    }

    /// <summary>
    /// Forgets the last move and what it published, once the outbox has it. The same instance can then move again
    /// without publishing anything twice.
    /// </summary>
    internal void ForgetMove()
    {
        _hasMoved = false;
        _publishedMessages.Clear();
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
        ValidateAwait(entityId, participants);
        ValidateFirstMove();
        _hasMoved = true;
        State = state;
        AwaitedEntityId = entityId;
        RemainingParticipants = [.. participants];
        AwaitingSince = DateTimeOffset.UtcNow;
    }

    /// <summary>Ends the process.</summary>
    protected void Finish()
    {
        ValidateFirstMove();
        _hasMoved = true;
        IsCompleted = true;
    }

    /// <summary>
    /// Passes a message to your outbox, to be saved together with the process. Call <see cref="Await"/> or
    /// <see cref="Finish"/> first.
    /// </summary>
    protected void Publish(object message)
    {
        if (!_hasMoved)
        {
            throw new InvalidOperationException(
                $"'{GetType().Name}' called Publish before Await or Finish. The message would carry the old state, "
                + "and every reply to it would be ignored.");
        }

        _publishedMessages.Add(message);
    }

    private void ValidateAwait(string entityId, IReadOnlyCollection<string> participants)
    {
        if (string.IsNullOrWhiteSpace(entityId))
        {
            throw new ArgumentException(
                $"'{GetType().Name}' called Await, but an entity ID can't be blank.",
                nameof(entityId));
        }

        if (participants is null || participants.Count == 0)
        {
            throw new ArgumentException(
                $"'{GetType().Name}' called Await, but it must wait for at least one participant.",
                nameof(participants));
        }

        if (participants.Any(string.IsNullOrWhiteSpace))
        {
            throw new ArgumentException(
                $"'{GetType().Name}' called Await, but a participant can't be blank.",
                nameof(participants));
        }

        var repeated = participants.GroupBy(participant => participant).FirstOrDefault(group => group.Count() > 1);
        if (repeated is not null)
        {
            throw new ArgumentException(
                $"'{GetType().Name}' called Await, but participant '{repeated.Key}' is repeated.",
                nameof(participants));
        }
    }

    private void ValidateFirstMove()
    {
        if (_hasMoved)
        {
            throw new InvalidOperationException(
                $"'{GetType().Name}' called Await or Finish more than once. It must call one of them, once, when it "
                + "is created, and again each time OnAllCompleted runs.");
        }
    }
}
