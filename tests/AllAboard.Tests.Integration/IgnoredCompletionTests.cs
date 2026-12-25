using AllAboard.Tests.Integration.Orders;
using AllAboard.Tests.Integration.Support;

using Shouldly;

using Xunit;

namespace AllAboard.Tests.Integration;

/// <summary>
/// Sends completions that must not count. The classes below run the tests on each database.
/// </summary>
public abstract class IgnoredCompletionTests(IDatabaseServer server)
{
    [Fact]
    public async Task A_completion_that_was_already_counted_is_ignored()
    {
        await using var shop = await Shop.OpenAsync(server);
        var processId = await shop.PlaceOrderAsync("order-1");
        await shop.CompleteAsync(processId, "warehouse");

        await ShouldIgnoreAsync(
            shop,
            new FanInCompletion<OrderState>(processId, OrderState.Preparing, "order-1", "warehouse"),
            stillWaitingFor: ["payments"],
            reason: "is not waiting for that participant");
    }

    [Fact]
    public async Task A_completion_for_an_earlier_state_is_ignored()
    {
        await using var shop = await Shop.OpenAsync(server);
        var processId = await shop.PlaceOrderAsync("order-1");
        await shop.CompleteAsync(processId, "warehouse");
        var shipping = await shop.CompleteAsync(processId, "payments");

        // Only the state is out of date, so that nothing else can be why it is ignored.
        await ShouldIgnoreAsync(
            shop,
            new FanInCompletion<OrderState>(processId, OrderState.Preparing, shipping.AwaitedEntityId, "carrier"),
            stillWaitingFor: ["carrier", "customs"],
            reason: "is in state 'Shipping'");
    }

    [Theory]
    [InlineData("order-2")]
    [InlineData("ORDER-1")]
    public async Task A_completion_for_another_entity_is_ignored(string entityId)
    {
        await using var shop = await Shop.OpenAsync(server);
        var processId = await shop.PlaceOrderAsync("order-1");

        await ShouldIgnoreAsync(
            shop,
            new FanInCompletion<OrderState>(processId, OrderState.Preparing, entityId, "warehouse"),
            stillWaitingFor: ["warehouse", "payments"],
            reason: "is waiting for entity 'order-1'");
    }

    [Theory]
    [InlineData("fraud-check")]
    [InlineData("Payments")]
    public async Task A_completion_from_an_unexpected_participant_is_ignored(string participant)
    {
        await using var shop = await Shop.OpenAsync(server);
        var processId = await shop.PlaceOrderAsync("order-1");

        await ShouldIgnoreAsync(
            shop,
            new FanInCompletion<OrderState>(processId, OrderState.Preparing, "order-1", participant),
            stillWaitingFor: ["warehouse", "payments"],
            reason: "is not waiting for that participant");
    }

    [Fact]
    public async Task A_completion_for_a_process_that_does_not_exist_is_ignored()
    {
        await using var shop = await Shop.OpenAsync(server);
        var completion = new FanInCompletion<OrderState>(
            Guid.CreateVersion7(), OrderState.Preparing, "order-1", "warehouse");

        await shop.OrderHandler.HandleAsync(completion, TestContext.Current.CancellationToken);

        (await shop.ReadOutboxAsync()).ShouldBeEmpty();
        ShouldHaveWarnedOnceAbout(shop, completion).ShouldContain("does not exist");
    }

    [Fact]
    public async Task A_completion_for_a_finished_process_is_ignored()
    {
        await using var shop = await Shop.OpenAsync(server);
        var processId = await shop.PlaceOrderAsync("order-1", isCollection: true);
        await shop.CompleteAsync(processId, "warehouse");
        await shop.CompleteAsync(processId, "payments");

        await ShouldIgnoreAsync(
            shop,
            new FanInCompletion<OrderState>(processId, OrderState.Preparing, "order-1", "payments"),
            stillWaitingFor: [],
            reason: "is finished");
    }

    private static async Task ShouldIgnoreAsync(
        Shop shop,
        FanInCompletion<OrderState> completion,
        string[] stillWaitingFor,
        string reason)
    {
        var before = await shop.ReadProcessAsync(completion.ProcessId);
        var outboxBefore = await shop.ReadOutboxAsync();
        shop.Warnings.Messages.ShouldBeEmpty();

        await shop.OrderHandler.HandleAsync(completion, TestContext.Current.CancellationToken);

        var after = await shop.ReadProcessAsync(completion.ProcessId);
        after.ShouldBeEquivalentTo(before);
        after.RemainingParticipants.ShouldBe(stillWaitingFor);
        (await shop.ReadOutboxAsync()).ShouldBe(outboxBefore);
        var warning = ShouldHaveWarnedOnceAbout(shop, completion);
        warning.ShouldContain($"process {completion.ProcessId} {reason}.");
        warning.ShouldContain($"[{string.Join(", ", stillWaitingFor)}]");
    }

    private static string ShouldHaveWarnedOnceAbout(Shop shop, FanInCompletion<OrderState> completion)
    {
        var warning = shop.Warnings.Messages.ShouldHaveSingleItem();
        warning.ShouldStartWith("Warning: ");
        warning.ShouldContain(completion.ProcessId.ToString());
        warning.ShouldContain($"state '{completion.State}'");
        warning.ShouldContain($"entity '{completion.EntityId}'", Case.Sensitive);
        warning.ShouldContain($"participant '{completion.Participant}'", Case.Sensitive);
        return warning;
    }
}

public sealed class SqlServerIgnoredCompletionTests(SqlServer server) : IgnoredCompletionTests(server);

public sealed class PostgreSqlIgnoredCompletionTests(PostgreSqlServer server) : IgnoredCompletionTests(server);
