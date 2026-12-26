namespace AllAboard;

/// <summary>
/// Base class for a process that waits for a list of participants to finish work on one entity, or for a request to
/// your service, then moves on.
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

    // Whether this instance has called Await, AwaitRequest or Finish since it was created or loaded, or since ForgetMove.
    private bool _hasMoved;

    /// <summary>
    /// Whether OnAdvance or OnCancel has started, but the outbox doesn't have everything that it published yet. Stays
    /// true if any of them throws, which is the only sign of a failed attempt when one throws before it changes anything.
    /// </summary>
    internal bool HasUnfinishedMove { get; private set; }

    public Guid Id { get; private set; } = Guid.CreateVersion7();

    /// <summary>The state being waited in, or the last one if the process is finished.</summary>
    public TState State { get; private set; }

    /// <summary>The entity that the participants are working on. Empty while waiting for a request.</summary>
    public string AwaitedEntityId { get; private set; } = "";

    /// <summary>
    /// The participants that haven't completed the current state yet. If there are none and the process isn't finished,
    /// it is waiting for a request.
    /// </summary>
    public IReadOnlyList<string> RemainingParticipants { get; private set; } = [];

    /// <summary>When the current state was entered. Completions don't change it.</summary>
    public DateTimeOffset AwaitingSince { get; private set; }

    /// <summary>Whether the process is finished. The other properties keep their last values.</summary>
    public bool IsCompleted { get; private set; }

    internal bool IsAwaitingRequest => !IsCompleted && RemainingParticipants.Count == 0;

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
            _ when IsAwaitingRequest => "is waiting for a request",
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
            MoveOn();
        }
    }

    /// <summary>Whether the process is waiting for a request in this state.</summary>
    internal bool IsAwaitingRequestIn(TState state) =>
        IsAwaitingRequest && EqualityComparer<TState>.Default.Equals(state, State);

    /// <summary>Decides what happens next, once nothing is outstanding.</summary>
    internal void MoveOn()
    {
        HasUnfinishedMove = true;
        OnAdvance();
        ValidateMove();
    }

    /// <summary>Ends the process early, whatever it is waiting for.</summary>
    internal void Cancel()
    {
        HasUnfinishedMove = true;
        OnCancel();
        if (!IsCompleted)
        {
            throw new InvalidOperationException(
                $"'{GetType().Name}' returned from OnCancel without calling Finish, so it would not be cancelled. "
                + "OnCancel must call Finish, not Await or AwaitRequest.");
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
                $"'{GetType().Name}' was created, or returned from OnAdvance, without calling Await, "
                + "AwaitRequest or Finish, so it would never move on. If you are retrying a failed start, create a new process.");
        }

        if (RemainingParticipants.Count > 0 && _publishedMessages.Count == 0)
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
        HasUnfinishedMove = false;
        _publishedMessages.Clear();
    }

    /// <summary>
    /// Decides what happens once every participant has completed <see cref="State"/>, or the request that it waits for
    /// has arrived. Call <see cref="Await"/>, <see cref="AwaitRequest"/> or <see cref="Finish"/>, then
    /// <see cref="Publish"/>. It runs again if a completion or request is retried, so it must do nothing else.
    /// </summary>
    protected abstract void OnAdvance();

    /// <summary>
    /// Ends the process early, when your service calls
    /// <see cref="FanInHandler{TProcess, TState}.CancelAsync"/>. Override it to publish an event: call
    /// <see cref="Finish"/>, then <see cref="Publish"/>. It runs again if the cancellation is retried, so it must do
    /// nothing else. By default, it finishes without publishing anything.
    /// </summary>
    protected virtual void OnCancel() => Finish();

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

    /// <summary>
    /// Enters a state and waits for your service to call
    /// <see cref="FanInHandler{TProcess, TState}.AdvanceAsync"/>. No participant can complete it, so publishing is
    /// optional.
    /// </summary>
    /// <param name="state">
    /// The state to enter. If the process can wait for a request in it more than once, compare
    /// <see cref="AwaitingSince"/> with the one that the client saw before you advance. The library can't tell that
    /// a request is a late duplicate from an earlier wait.
    /// </param>
    protected void AwaitRequest(TState state)
    {
        ValidateFirstMove();
        _hasMoved = true;
        State = state;
        AwaitedEntityId = "";
        RemainingParticipants = [];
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
    /// Passes a message to your outbox, to be saved together with the process. Call <see cref="Await"/>,
    /// <see cref="AwaitRequest"/> or <see cref="Finish"/> first.
    /// </summary>
    /// <remarks>
    /// Only works from your constructor, <see cref="OnAdvance"/> and <see cref="OnCancel"/>, because only the library
    /// passes messages on, after it has run one of them. From any other method, the message is lost or this throws.
    /// </remarks>
    protected void Publish(object message)
    {
        if (!_hasMoved)
        {
            throw new InvalidOperationException(
                $"'{GetType().Name}' called Publish before Await, AwaitRequest or Finish. The message would carry "
                + "the old state, and every reply to it would be ignored.");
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
                $"'{GetType().Name}' called Await, AwaitRequest or Finish more than once. It must call one of them, "
                + "once, when it is created, and again each time OnAdvance or OnCancel runs.");
        }
    }
}
