using System.Data.Common;

using AllAboard.Tests.Integration.Orders;
using AllAboard.Tests.Integration.Support;

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

using Shouldly;

using Xunit;

namespace AllAboard.Tests.Integration;

/// <summary>
/// Takes a process through states that wait for a request. The classes below run the tests on each database.
/// </summary>
public abstract class AwaitedRequestTests(IDatabaseServer server)
{
    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_new_change_waits_for_a_request()
    {
        await using var shop = await Shop.OpenAsync(server);

        var change = await shop.StartOrderChangeAsync("order-1");

        change.State.ShouldBe(OrderChangeState.Created);
        change.AwaitedEntityId.ShouldBeEmpty();
        change.RemainingParticipants.ShouldBeEmpty();
        change.IsCompleted.ShouldBeFalse();
        (await shop.ReadOutboxAsync()).ShouldBe([new OrderChangeCreated(change.Id, "order-1")]);
    }

    [Fact]
    public async Task Advancing_saves_the_new_state_its_event_and_the_callers_row_together()
    {
        await using var shop = await Shop.OpenAsync(server);
        var created = await shop.StartOrderChangeAsync("order-1");

        var counted = await ApproveAsync(shop, created, new Receipt { Participant = "manager" });

        counted.ShouldBeTrue();
        var change = await shop.ReadOrderChangeAsync(created.Id);
        change.State.ShouldBe(OrderChangeState.Applying);
        change.Decision.ShouldBe(OrderChangeDecision.Approve);
        change.RemainingParticipants.ShouldBe(["billing", "inventory"]);
        change.AwaitingSince.ShouldBeGreaterThan(created.AwaitingSince);
        await ShouldHaveBeenApprovedOnceAsync(shop, change);
        (await shop.ReadReceiptsAsync()).ShouldBe(["manager"]);
    }

    [Fact]
    public async Task Nothing_is_stored_if_the_caller_never_saves()
    {
        await using var shop = await Shop.OpenAsync(server);
        var created = await shop.StartOrderChangeAsync("order-1");

        var counted = await ApproveAsync(shop, created, new Receipt { Participant = "manager" }, save: false);

        counted.ShouldBeTrue();
        await ShouldBeUnchangedAsync(shop, created);
        (await shop.ReadReceiptsAsync()).ShouldBeEmpty();
    }

    [Fact]
    public async Task Nothing_is_stored_if_the_save_fails()
    {
        await using var shop = await Shop.OpenAsync(server);
        await shop.PlaceOrderAsync("order-1");
        var created = await shop.StartOrderChangeAsync("order-1");
        var outboxBefore = await shop.ReadOutboxAsync();

        // There is already an order with this ID.
        var error = await Should.ThrowAsync<DbUpdateException>(() =>
            ApproveAsync(shop, created, new Order { Id = "order-1", IsCollection = true }));

        error.InnerException.ShouldBeAssignableTo<DbException>();
        (await shop.ReadOrderChangeAsync(created.Id)).ShouldBeEquivalentTo(created);
        (await shop.ReadOutboxAsync()).ShouldBe(outboxBefore);
        (await shop.ReadAsync(db => db.Set<Order>().SingleAsync(CancellationToken))).IsCollection.ShouldBeFalse();
    }

    [Fact]
    public async Task An_approved_change_finishes_once_when_every_participant_completes()
    {
        await using var shop = await Shop.OpenAsync(server);
        var created = await shop.StartOrderChangeAsync("order-1");
        var applying = await shop.DecideAsync(created.Id, OrderChangeDecision.Approve);
        var billing = new FanInCompletion<OrderChangeState>(
            created.Id, OrderChangeState.Applying, applying.AwaitedEntityId, "billing");

        (await shop.ConsumeAsync<OrderChange, OrderChangeState>(billing)).ShouldBeTrue();
        (await shop.ReadOrderChangeAsync(created.Id)).IsCompleted.ShouldBeFalse();
        (await shop.ConsumeAsync<OrderChange, OrderChangeState>(billing with { Participant = "inventory" }))
            .ShouldBeTrue();

        (await shop.ReadOrderChangeAsync(created.Id)).IsCompleted.ShouldBeTrue();
        (await shop.ReadOutboxAsync()).ShouldBe([
            new OrderChangeCreated(created.Id, "order-1"),
            new ApplyOrderChange(created.Id, OrderChangeState.Applying, applying.AwaitedEntityId, "order-1"),
            new OrderChangeClosed(created.Id, "order-1", OrderChangeDecision.Approve),
        ]);
    }

    [Fact]
    public async Task A_rejected_change_waits_for_another_request_without_publishing()
    {
        await using var shop = await Shop.OpenAsync(server);
        var created = await shop.StartOrderChangeAsync("order-1");

        var change = await shop.DecideAsync(created.Id, OrderChangeDecision.Reject);

        change.State.ShouldBe(OrderChangeState.Rejected);
        change.AwaitedEntityId.ShouldBeEmpty();
        change.IsCompleted.ShouldBeFalse();
        (await shop.ReadOutboxAsync()).ShouldBe([new OrderChangeCreated(created.Id, "order-1")]);
    }

    [Fact]
    public async Task A_process_can_wait_for_a_request_after_its_participants()
    {
        await using var shop = await Shop.OpenAsync(server);
        var processId = await shop.StartStocktakeAsync("stocktake-1", ["north"], needsApproval: true);
        await shop.ConsumeAsync<Stocktake, StocktakeState>(
            new FanInCompletion<StocktakeState>(processId, StocktakeState.Counting, "stocktake-1", "north"));

        var approving = await shop.ReadStocktakeAsync(processId);
        approving.State.ShouldBe(StocktakeState.Approving);
        approving.AwaitedEntityId.ShouldBeEmpty();
        approving.IsCompleted.ShouldBeFalse();

        (await shop.AdvanceAsync<Stocktake, StocktakeState>(processId, StocktakeState.Approving)).ShouldBeTrue();

        (await shop.ReadStocktakeAsync(processId)).IsCompleted.ShouldBeTrue();
        (await shop.ReadOutboxAsync()).ShouldBe([
            new CountStock(processId, StocktakeState.Counting, "stocktake-1"),
            new StockCounted(processId, "stocktake-1"),
        ]);
    }

    [Fact]
    public async Task Advancing_a_process_that_does_not_exist_does_not_count()
    {
        await using var shop = await Shop.OpenAsync(server);

        var counted = await shop.AdvanceAsync<OrderChange, OrderChangeState>(
            Guid.CreateVersion7(), OrderChangeState.Created);

        counted.ShouldBeFalse();
        (await shop.ReadOutboxAsync()).ShouldBeEmpty();
        shop.Warnings.Messages.ShouldBeEmpty();
    }

    [Fact]
    public async Task Advancing_a_finished_process_does_not_count()
    {
        await using var shop = await Shop.OpenAsync(server);
        var created = await shop.StartOrderChangeAsync("order-1");
        var finished = await shop.DecideAsync(created.Id, OrderChangeDecision.Withdraw);
        finished.IsCompleted.ShouldBeTrue();

        // Finishing keeps the state, so only that it is finished can be why this doesn't count.
        await ShouldNotAdvanceAsync(shop, finished, OrderChangeState.Created);
    }

    [Fact]
    public async Task Advancing_a_process_from_another_state_does_not_count()
    {
        await using var shop = await Shop.OpenAsync(server);
        var created = await shop.StartOrderChangeAsync("order-1");
        var rejected = await shop.DecideAsync(created.Id, OrderChangeDecision.Reject);

        await ShouldNotAdvanceAsync(shop, rejected, OrderChangeState.Created);
    }

    [Fact]
    public async Task Advancing_a_process_that_waits_for_participants_does_not_count()
    {
        await using var shop = await Shop.OpenAsync(server);
        var created = await shop.StartOrderChangeAsync("order-1");
        var applying = await shop.DecideAsync(created.Id, OrderChangeDecision.Approve);

        await ShouldNotAdvanceAsync(shop, applying, OrderChangeState.Applying);
    }

    [Theory]
    [InlineData("")]
    [InlineData("order-1")]
    public async Task A_completion_does_not_advance_a_process_that_waits_for_a_request(string entityId)
    {
        await using var shop = await Shop.OpenAsync(server);
        var created = await shop.StartOrderChangeAsync("order-1");

        var counted = await shop.ConsumeAsync<OrderChange, OrderChangeState>(
            new FanInCompletion<OrderChangeState>(created.Id, OrderChangeState.Created, entityId, "billing"));

        counted.ShouldBeFalse();
        await ShouldBeUnchangedAsync(shop, created);
        shop.Warnings.Messages.ShouldHaveSingleItem()
            .ShouldContain($"process {created.Id} is waiting for a request.");
    }

    [Fact]
    public async Task Only_one_of_two_overlapping_requests_counts()
    {
        await using var shop = await Shop.OpenAsync(server);
        var created = await shop.StartOrderChangeAsync("order-1");

        shop.SaveGate.HoldNext(2);
        var errors = await Task.WhenAll(
            Record.ExceptionAsync(() => ApproveAsync(shop, created, new Receipt { Participant = "first" })).AsTask(),
            Record.ExceptionAsync(() => ApproveAsync(shop, created, new Receipt { Participant = "second" })).AsTask());

        errors.Where(error => error is not null).ShouldHaveSingleItem()
            .ShouldBeOfType<DbUpdateConcurrencyException>();
        // The retry, without the example's own check, so that only the library can refuse it.
        (await shop.AdvanceAsync<OrderChange, OrderChangeState>(created.Id, OrderChangeState.Created)).ShouldBeFalse();
        await ShouldHaveBeenApprovedOnceAsync(shop, await shop.ReadOrderChangeAsync(created.Id));
        (await shop.ReadReceiptsAsync()).ShouldBe([errors[0] is null ? "first" : "second"]);
    }

    [Theory]
    [InlineData(OrderChangeDecision.Approve)]
    [InlineData(OrderChangeDecision.Reject)]
    // Waits in the same state again, so a retry would count twice.
    [InlineData(OrderChangeDecision.Revise)]
    // Finishes the process, which changes nothing else.
    [InlineData(OrderChangeDecision.Withdraw)]
    public async Task Retrying_with_the_same_context_after_a_failed_save_is_refused(OrderChangeDecision decision)
    {
        await using var shop = await Shop.OpenAsync(server);
        var created = await shop.StartOrderChangeAsync("order-1");
        await using var scope = shop.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ShopDbContext>();
        var handler = scope.ServiceProvider.GetRequiredService<FanInHandler<OrderChange, OrderChangeState>>();
        var change = await db.Set<OrderChange>().SingleAsync(CancellationToken);
        change.Decide(decision);
        // The database refuses a row without its required value.
        db.Add(new Receipt { Participant = null! });
        (await handler.AdvanceAsync(db, created.Id, OrderChangeState.Created, CancellationToken)).ShouldBeTrue();
        await Should.ThrowAsync<DbUpdateException>(() => db.SaveChangesAsync(CancellationToken));

        await ShouldRefuseToAdvanceAsync(db, handler, created.Id);

        // It isn't lost, because a new context still counts it.
        await ShouldBeUnchangedAsync(shop, created);
        (await shop.DecideAsync(created.Id, OrderChangeState.Created, created.AwaitingSince, decision)).ShouldBeTrue();
    }

    [Fact]
    public async Task Retrying_with_the_same_context_after_the_transition_throws_is_refused()
    {
        await using var shop = await Shop.OpenAsync(server);
        var created = await shop.StartOrderChangeAsync("order-1");
        await using var scope = shop.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ShopDbContext>();
        var handler = scope.ServiceProvider.GetRequiredService<FanInHandler<OrderChange, OrderChangeState>>();

        // Nothing is decided, so it throws before it changes any property.
        var error = await Should.ThrowAsync<InvalidOperationException>(() =>
            handler.AdvanceAsync(db, created.Id, OrderChangeState.Created, CancellationToken));
        error.Message.ShouldContain("an order change that is Created");

        await ShouldRefuseToAdvanceAsync(db, handler, created.Id);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task One_context_can_start_a_change_and_advance_it(bool saveBetween)
    {
        await using var shop = await Shop.OpenAsync(server);
        await using var scope = shop.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ShopDbContext>();
        var handler = scope.ServiceProvider.GetRequiredService<FanInHandler<OrderChange, OrderChangeState>>();
        var change = new OrderChange("order-1");

        await db.StartAsync(change, new ShopOutbox(), CancellationToken);
        if (saveBetween)
        {
            await db.SaveChangesAsync(CancellationToken);
        }

        change.Decide(OrderChangeDecision.Approve);
        (await handler.AdvanceAsync(db, change.Id, OrderChangeState.Created, CancellationToken)).ShouldBeTrue();
        await db.SaveChangesAsync(CancellationToken);

        await ShouldHaveBeenApprovedOnceAsync(shop, await shop.ReadOrderChangeAsync(change.Id));
    }

    [Fact]
    public async Task None_of_the_requests_data_is_stored_if_advancing_does_not_count()
    {
        await using var shop = await Shop.OpenAsync(server);
        var created = await shop.StartOrderChangeAsync("order-1");
        var applying = await shop.DecideAsync(created.Id, OrderChangeDecision.Approve);

        // With the current time, so that the request's data is set before the library refuses the state.
        var counted = await shop.DecideAsync(
            created.Id,
            OrderChangeState.Created,
            applying.AwaitingSince,
            OrderChangeDecision.Reject,
            new Receipt { Participant = "manager" });

        counted.ShouldBeFalse();
        (await shop.ReadOrderChangeAsync(created.Id)).ShouldBeEquivalentTo(applying);
        (await shop.ReadReceiptsAsync()).ShouldBeEmpty();
    }

    [Theory]
    // By way of Rejected, and straight back to the same state.
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_request_for_an_earlier_wait_in_the_same_state_does_not_advance_a_later_one(bool rejectFirst)
    {
        await using var shop = await Shop.OpenAsync(server);
        var first = await shop.StartOrderChangeAsync("order-1");
        if (rejectFirst)
        {
            await shop.DecideAsync(first.Id, OrderChangeDecision.Reject);
        }

        var second = await shop.DecideAsync(first.Id, OrderChangeDecision.Revise);
        second.State.ShouldBe(OrderChangeState.Created);
        second.IsCompleted.ShouldBeFalse();

        (await ApproveAsync(shop, first)).ShouldBeFalse();
        (await shop.ReadOrderChangeAsync(first.Id)).ShouldBeEquivalentTo(second);

        (await ApproveAsync(shop, second)).ShouldBeTrue();
        (await shop.ReadOrderChangeAsync(first.Id)).State.ShouldBe(OrderChangeState.Applying);
    }

    [Fact]
    public async Task The_overdue_query_leaves_out_changes_that_wait_for_a_request()
    {
        await using var shop = await Shop.OpenAsync(server);
        await shop.StartOrderChangeAsync("waiting-for-a-request");
        var approved = await shop.StartOrderChangeAsync("waiting-for-participants");
        await shop.DecideAsync(approved.Id, OrderChangeDecision.Approve);
        var cutoff = DateTimeOffset.UtcNow.AddMinutes(1);

        var found = await shop.ReadAsync(db => db.Set<OrderChange>()
            .Where(p => !p.IsCompleted && p.AwaitingSince < cutoff && p.RemainingParticipants.Any())
            .ToListAsync(CancellationToken));

        found.ShouldHaveSingleItem().Id.ShouldBe(approved.Id);
    }

    /// <summary>Approves a change as the client saw it.</summary>
    private static Task<bool> ApproveAsync(Shop shop, OrderChange seen, object? ownRow = null, bool save = true) =>
        shop.DecideAsync(seen.Id, seen.State, seen.AwaitingSince, OrderChangeDecision.Approve, ownRow, save);

    private static async Task ShouldNotAdvanceAsync(Shop shop, OrderChange before, OrderChangeState state)
    {
        var outboxBefore = await shop.ReadOutboxAsync();

        (await shop.AdvanceAsync<OrderChange, OrderChangeState>(before.Id, state)).ShouldBeFalse();

        (await shop.ReadOrderChangeAsync(before.Id)).ShouldBeEquivalentTo(before);
        (await shop.ReadOutboxAsync()).ShouldBe(outboxBefore);
        shop.Warnings.Messages.ShouldBeEmpty();
    }

    private static async Task ShouldRefuseToAdvanceAsync(
        ShopDbContext db,
        FanInHandler<OrderChange, OrderChangeState> handler,
        Guid processId)
    {
        var error = await Should.ThrowAsync<InvalidOperationException>(() =>
            handler.AdvanceAsync(db, processId, OrderChangeState.Created, CancellationToken));
        error.Message.ShouldContain(processId.ToString());
        error.Message.ShouldContain("new DbContext");
    }

    /// <summary>Checks a change that has only been created.</summary>
    private static async Task ShouldBeUnchangedAsync(Shop shop, OrderChange created)
    {
        (await shop.ReadOrderChangeAsync(created.Id)).ShouldBeEquivalentTo(created);
        (await shop.ReadOutboxAsync()).ShouldBe([new OrderChangeCreated(created.Id, "order-1")]);
    }

    private static async Task ShouldHaveBeenApprovedOnceAsync(Shop shop, OrderChange change)
    {
        change.State.ShouldBe(OrderChangeState.Applying);
        (await shop.ReadOutboxAsync()).ShouldBe([
            new OrderChangeCreated(change.Id, "order-1"),
            new ApplyOrderChange(change.Id, OrderChangeState.Applying, change.AwaitedEntityId, "order-1"),
        ]);
    }
}

public sealed class SqlServerAwaitedRequestTests(SqlServer server) : AwaitedRequestTests(server);

public sealed class PostgreSqlAwaitedRequestTests(PostgreSqlServer server) : AwaitedRequestTests(server);
