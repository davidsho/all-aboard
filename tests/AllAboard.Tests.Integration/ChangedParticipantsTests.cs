using AllAboard.Tests.Integration.Orders;
using AllAboard.Tests.Integration.Support;

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using Shouldly;

using Xunit;

namespace AllAboard.Tests.Integration;

/// <summary>
/// Starts an order, then deploys code that expects other participants to the same database. The classes below run the
/// tests on each database server.
/// </summary>
public abstract class ChangedParticipantsTests(IDatabaseServer server)
{
    private readonly string _database = $"deployments_{Guid.NewGuid():N}";

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task An_order_that_started_before_a_participant_was_added_does_not_need_it()
    {
        await using var before = new Deployment<OriginalOrder>(server, _database);
        var orderId = await before.StartAsync(new OriginalOrder("order-1"));
        await using var after = new Deployment<OrderWithFraudCheck>(server, _database);

        var waiting = await after.CompletePreparingAsync(orderId, "order-1", "fraud-check");
        waiting.RemainingParticipants.ShouldBe(["warehouse", "payments"]);
        after.Warnings.Messages.ShouldHaveSingleItem().ShouldContain("participant 'fraud-check'");

        await after.CompletePreparingAsync(orderId, "order-1", "warehouse");
        var shipping = await after.CompletePreparingAsync(orderId, "order-1", "payments");
        shipping.State.ShouldBe(OrderState.Shipping);
        // This state was entered after the change, so it uses the new list.
        shipping.RemainingParticipants.ShouldBe(["carrier", "customs"]);
    }

    [Fact]
    public async Task An_order_that_starts_after_a_participant_was_added_needs_it()
    {
        await using var after = new Deployment<OrderWithFraudCheck>(server, _database);
        var orderId = await after.StartAsync(new OrderWithFraudCheck("order-1"));

        await after.CompletePreparingAsync(orderId, "order-1", "warehouse");
        var waiting = await after.CompletePreparingAsync(orderId, "order-1", "payments");
        waiting.State.ShouldBe(OrderState.Preparing);
        waiting.RemainingParticipants.ShouldBe(["fraud-check"]);

        var shipping = await after.CompletePreparingAsync(orderId, "order-1", "fraud-check");
        shipping.State.ShouldBe(OrderState.Shipping);
    }

    [Fact]
    public async Task An_order_that_started_before_a_participant_was_removed_still_needs_it()
    {
        await using var before = new Deployment<OriginalOrder>(server, _database);
        var orderId = await before.StartAsync(new OriginalOrder("order-1"));
        await using var after = new Deployment<OrderWithoutPayments>(server, _database);

        var waiting = await after.CompletePreparingAsync(orderId, "order-1", "warehouse");
        waiting.State.ShouldBe(OrderState.Preparing);
        waiting.RemainingParticipants.ShouldBe(["payments"]);

        var shipping = await after.CompletePreparingAsync(orderId, "order-1", "payments");
        shipping.State.ShouldBe(OrderState.Shipping);
    }

    /// <summary>One version of the order process. Every version uses the same table.</summary>
    private abstract class VersionedOrder : FanInProcess<OrderState>
    {
        protected VersionedOrder() { }

        protected VersionedOrder(string orderId, IReadOnlyCollection<string> participants)
        {
            Await(OrderState.Preparing, orderId, participants);
            Publish(new PrepareOrder(Id, State, orderId));
        }

        protected void Ship(IReadOnlyCollection<string> participants)
        {
            Await(OrderState.Shipping, "shipment-1", participants);
            Publish(new ShipOrder(Id, State, AwaitedEntityId, "order-1"));
        }
    }

    private sealed class OriginalOrder : VersionedOrder
    {
        private OriginalOrder() { }

        public OriginalOrder(string orderId) : base(orderId, ["warehouse", "payments"]) { }

        protected override void OnAllCompleted() => Ship(["carrier"]);
    }

    private sealed class OrderWithFraudCheck : VersionedOrder
    {
        private OrderWithFraudCheck() { }

        public OrderWithFraudCheck(string orderId) : base(orderId, ["warehouse", "payments", "fraud-check"]) { }

        protected override void OnAllCompleted() => Ship(["carrier", "customs"]);
    }

    private sealed class OrderWithoutPayments : VersionedOrder
    {
        private OrderWithoutPayments() { }

        public OrderWithoutPayments(string orderId) : base(orderId, ["warehouse"]) { }

        protected override void OnAllCompleted() => Ship(["carrier"]);
    }

    /// <summary>The service, running one version of the code.</summary>
    private sealed class Deployment<TOrder> : IAsyncDisposable
        where TOrder : VersionedOrder
    {
        private readonly ServiceProvider _services;

        public Deployment(IDatabaseServer server, string database) =>
            _services = new ServiceCollection()
                .AddLogging(logging => logging.AddProvider(Warnings))
                .AddSingleton(server)
                .AddDbContext<OrderContext<TOrder>>(options => server.Configure(options, database))
                .AddScoped<IFanInOutbox, ShopOutbox>()
                .AddScoped<FanInHandler<TOrder, OrderState>>()
                .BuildServiceProvider(validateScopes: true);

        public RecordedWarnings Warnings { get; } = new();

        /// <summary>Creates the database, then starts the order.</summary>
        /// <returns>The process ID.</returns>
        public async Task<Guid> StartAsync(TOrder order)
        {
            await using var scope = _services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<OrderContext<TOrder>>();
            await db.Database.EnsureCreatedAsync(CancellationToken);
            await db.StartAsync(order, scope.ServiceProvider.GetRequiredService<IFanInOutbox>(), CancellationToken);
            await db.SaveChangesAsync(CancellationToken);
            return order.Id;
        }

        /// <returns>The process afterwards.</returns>
        public async Task<TOrder> CompletePreparingAsync(Guid processId, string orderId, string participant)
        {
            await using (var consumerScope = _services.CreateAsyncScope())
            {
                var db = consumerScope.ServiceProvider.GetRequiredService<OrderContext<TOrder>>();
                await consumerScope.ServiceProvider.GetRequiredService<FanInHandler<TOrder, OrderState>>().ApplyAsync(
                    db,
                    new FanInCompletion<OrderState>(processId, OrderState.Preparing, orderId, participant),
                    CancellationToken);
                await db.SaveChangesAsync(CancellationToken);
            }

            await using var scope = _services.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<OrderContext<TOrder>>().Set<TOrder>()
                .SingleAsync(process => process.Id == processId, CancellationToken);
        }

        public ValueTask DisposeAsync() => _services.DisposeAsync();
    }

    private sealed class OrderContext<TOrder>(DbContextOptions<OrderContext<TOrder>> options, IDatabaseServer server)
        : DbContext(options)
        where TOrder : VersionedOrder
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<OutboxMessage>();
            modelBuilder.ApplyConfiguration(new FanInProcessConfiguration<TOrder, OrderState>());
            modelBuilder.Entity<TOrder>().ToTable("Orders");
            server.MapConcurrencyToken(modelBuilder.Entity<TOrder>());
        }
    }
}

public sealed class SqlServerChangedParticipantsTests(SqlServer server) : ChangedParticipantsTests(server);

public sealed class PostgreSqlChangedParticipantsTests(PostgreSqlServer server) : ChangedParticipantsTests(server);
