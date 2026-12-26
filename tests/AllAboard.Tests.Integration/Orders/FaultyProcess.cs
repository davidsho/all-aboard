namespace AllAboard.Tests.Integration.Orders;

public enum FaultyState { First, Second }

public enum Mistake
{
    NullParticipants,
    NoParticipants,
    BlankParticipant,
    RepeatedParticipant,
    BlankEntityId,
    NeitherAwaitNorFinish,
    AwaitTwice,
    AwaitRequestTwice,
    AwaitThenAwaitRequest,
    FinishTwice,
    AwaitThenFinish,
    FinishThenAwait,
    PublishFirst,
    NoPublish,
}

public sealed record FaultyMessage(Guid ProcessId);

/// <summary>Makes one mistake, either at the start or whenever it moves on or is cancelled.</summary>
public sealed class FaultyProcess : FanInProcess<FaultyState>
{
    // For EF Core.
    private FaultyProcess() { }

    public FaultyProcess(Mistake mistake, bool inTransition)
    {
        Mistake = mistake;
        if (inTransition)
        {
            Await(FaultyState.First, "entity-1", ["only"]);
            Publish(new FaultyMessage(Id));
        }
        else
        {
            Make(mistake);
        }
    }

    public Mistake Mistake { get; private set; }

    protected override void OnAdvance() => Make(Mistake);

    protected override void OnCancel() => Make(Mistake);

    private void Make(Mistake mistake)
    {
        switch (mistake)
        {
            case Mistake.NullParticipants:
                AwaitAndPublish("entity-2", null!);
                break;
            case Mistake.NoParticipants:
                AwaitAndPublish("entity-2", []);
                break;
            case Mistake.BlankParticipant:
                AwaitAndPublish("entity-2", ["one", " "]);
                break;
            case Mistake.RepeatedParticipant:
                AwaitAndPublish("entity-2", ["one", "two", "one"]);
                break;
            case Mistake.BlankEntityId:
                AwaitAndPublish(" ", ["one"]);
                break;
            case Mistake.NeitherAwaitNorFinish:
                break;
            case Mistake.AwaitTwice:
                AwaitAndPublish("entity-2", ["one"]);
                AwaitAndPublish("entity-3", ["one"]);
                break;
            case Mistake.AwaitRequestTwice:
                AwaitRequest(FaultyState.Second);
                AwaitRequest(FaultyState.Second);
                break;
            case Mistake.AwaitThenAwaitRequest:
                AwaitAndPublish("entity-2", ["one"]);
                AwaitRequest(FaultyState.Second);
                break;
            case Mistake.FinishTwice:
                Finish();
                Finish();
                break;
            case Mistake.AwaitThenFinish:
                AwaitAndPublish("entity-2", ["one"]);
                Finish();
                break;
            case Mistake.FinishThenAwait:
                Finish();
                AwaitAndPublish("entity-2", ["one"]);
                break;
            case Mistake.PublishFirst:
                Publish(new FaultyMessage(Id));
                Await(FaultyState.Second, "entity-2", ["one"]);
                break;
            case Mistake.NoPublish:
                Await(FaultyState.Second, "entity-2", ["one"]);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(mistake), mistake, null);
        }
    }

    private void AwaitAndPublish(string entityId, IReadOnlyCollection<string> participants)
    {
        Await(FaultyState.Second, entityId, participants);
        Publish(new FaultyMessage(Id));
    }
}
