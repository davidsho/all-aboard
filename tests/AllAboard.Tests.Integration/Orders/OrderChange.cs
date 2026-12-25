namespace AllAboard.Tests.Integration.Orders;

public enum OrderChangeState { Created, Rejected, Applying }

public enum OrderChangeDecision { Approve, Reject, Revise, Withdraw }

public sealed record OrderChangeCreated(Guid ProcessId, string OrderId);

public sealed record ApplyOrderChange(Guid ProcessId, OrderChangeState State, string ChangeId, string OrderId);

public sealed record OrderChangeClosed(Guid ProcessId, string OrderId, OrderChangeDecision? Decision);

/// <summary>The example in SPEC.md of a process that waits for requests.</summary>
public sealed class OrderChange : FanInProcess<OrderChangeState>
{
    // For EF Core.
    private OrderChange() { }

    public OrderChange(string orderId)
    {
        OrderId = orderId;
        AwaitRequest(OrderChangeState.Created);
        Publish(new OrderChangeCreated(Id, orderId));
    }

    public string OrderId { get; private set; } = "";
    public OrderChangeDecision? Decision { get; private set; }

    public void Decide(OrderChangeDecision decision) => Decision = decision;

    protected override void OnAdvance()
    {
        switch (State, Decision)
        {
            case (OrderChangeState.Created, OrderChangeDecision.Approve):
                var changeId = Id.ToString();
                Await(OrderChangeState.Applying, changeId, ["billing", "inventory"]);
                Publish(new ApplyOrderChange(Id, State, changeId, OrderId));
                break;
            case (OrderChangeState.Created, OrderChangeDecision.Reject):
                AwaitRequest(OrderChangeState.Rejected);
                break;
            case (OrderChangeState.Created or OrderChangeState.Rejected, OrderChangeDecision.Revise):
                AwaitRequest(OrderChangeState.Created);
                Publish(new OrderChangeCreated(Id, OrderId));
                break;
            case (OrderChangeState.Applying, _) or (_, OrderChangeDecision.Withdraw):
                Finish();
                Publish(new OrderChangeClosed(Id, OrderId, Decision));
                break;
            default:
                throw new InvalidOperationException($"Can't {Decision} an order change that is {State}.");
        }
    }
}
