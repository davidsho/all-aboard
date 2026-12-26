namespace AllAboard.Tests.Integration.Orders;

public enum OrderState { Preparing, Shipping }

public sealed record PrepareOrder(Guid ProcessId, OrderState State, string OrderId);

public sealed record ShipOrder(Guid ProcessId, OrderState State, string ShipmentId, string OrderId);

public sealed record OrderFulfilled(Guid ProcessId, string OrderId);

public sealed record OrderCancelled(Guid ProcessId, OrderState State, string OrderId);

/// <summary>The example in SPEC.md.</summary>
public sealed class OrderFulfilment : FanInProcess<OrderState>
{
    // For EF Core, which would otherwise run the public one on every load and publish PrepareOrder again.
    private OrderFulfilment() { }

    public OrderFulfilment(string orderId, bool isCollection)
    {
        OrderId = orderId;
        IsCollection = isCollection;
        Await(OrderState.Preparing, orderId, ["warehouse", "payments"]);
        Publish(new PrepareOrder(Id, State, orderId));
    }

    public string OrderId { get; private set; } = "";
    public bool IsCollection { get; private set; }

    protected override void OnAdvance()
    {
        if (State == OrderState.Preparing && !IsCollection)
        {
            var shipmentId = Guid.CreateVersion7().ToString();
            Await(OrderState.Shipping, shipmentId, ["carrier", "customs"]);
            Publish(new ShipOrder(Id, State, shipmentId, OrderId));
        }
        else
        {
            Finish();
            Publish(new OrderFulfilled(Id, OrderId));
        }
    }

    protected override void OnCancel()
    {
        Finish();
        Publish(new OrderCancelled(Id, State, OrderId));
    }
}
