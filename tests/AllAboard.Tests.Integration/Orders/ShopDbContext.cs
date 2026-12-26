using AllAboard.Tests.Integration.Support;

using Microsoft.EntityFrameworkCore;

namespace AllAboard.Tests.Integration.Orders;

/// <summary>The caller's own data, saved together with the process.</summary>
public sealed class Order
{
    public required string Id { get; init; }
    public required bool IsCollection { get; init; }
}

/// <summary>A row that a consumer stores for each completion, saved together with the process.</summary>
public sealed class Receipt
{
    // Generated, so that storing the same receipt twice shows.
    public int Id { get; init; }
    public required string Participant { get; init; }
}

public sealed class ShopDbContext(DbContextOptions<ShopDbContext> options, IDatabaseServer server) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Order>();
        modelBuilder.Entity<Receipt>();
        modelBuilder.Entity<OutboxMessage>();
        modelBuilder.ApplyConfiguration(new FanInProcessConfiguration<OrderFulfilment, OrderState>());
        server.MapConcurrencyToken(modelBuilder.Entity<OrderFulfilment>());
        modelBuilder.ApplyConfiguration(new FanInProcessConfiguration<Stocktake, StocktakeState>());
        server.MapConcurrencyToken(modelBuilder.Entity<Stocktake>());
        modelBuilder.ApplyConfiguration(new FanInProcessConfiguration<OrderChange, OrderChangeState>());
        server.MapConcurrencyToken(modelBuilder.Entity<OrderChange>());
        modelBuilder.ApplyConfiguration(new FanInProcessConfiguration<FaultyProcess, FaultyState>());
        server.MapConcurrencyToken(modelBuilder.Entity<FaultyProcess>());
    }
}
