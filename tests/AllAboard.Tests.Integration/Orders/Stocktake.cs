namespace AllAboard.Tests.Integration.Orders;

public enum StocktakeState { Counting }

public sealed record CountStock(Guid ProcessId, StocktakeState State, string StocktakeId);

public sealed record StockCounted(Guid ProcessId, string StocktakeId);

/// <summary>Waits for as many warehouses as a test needs.</summary>
public sealed class Stocktake : FanInProcess<StocktakeState>
{
    // For EF Core.
    private Stocktake() { }

    public Stocktake(string stocktakeId, IReadOnlyCollection<string> warehouses, bool cannotFinish = false)
    {
        StocktakeId = stocktakeId;
        CannotFinish = cannotFinish;
        Await(StocktakeState.Counting, stocktakeId, warehouses);
        Publish(new CountStock(Id, State, stocktakeId));
    }

    public string StocktakeId { get; private set; } = "";

    /// <summary>Makes the transition throw, once it has changed the process and published.</summary>
    public bool CannotFinish { get; private set; }

    protected override void OnAllCompleted()
    {
        Finish();
        Publish(new StockCounted(Id, StocktakeId));
        if (CannotFinish)
        {
            throw new InvalidOperationException("The stocktake cannot finish.");
        }
    }
}
