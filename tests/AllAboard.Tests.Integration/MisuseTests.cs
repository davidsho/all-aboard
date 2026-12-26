using AllAboard.Tests.Integration.Orders;
using AllAboard.Tests.Integration.Support;

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

using Shouldly;

using Xunit;

namespace AllAboard.Tests.Integration;

/// <summary>
/// Makes the mistakes that would leave a process waiting forever. The classes below run the tests on each database.
/// </summary>
public abstract class MisuseTests(IDatabaseServer server)
{
    /// <summary>Each mistake, with the type of its error and what it must say.</summary>
    public static TheoryData<Mistake, Type, string> Mistakes => new()
    {
        { Mistake.NullParticipants, typeof(ArgumentException), "at least one participant" },
        { Mistake.NoParticipants, typeof(ArgumentException), "at least one participant" },
        { Mistake.BlankParticipant, typeof(ArgumentException), "participant can't be blank" },
        { Mistake.RepeatedParticipant, typeof(ArgumentException), "participant 'one' is repeated" },
        { Mistake.BlankEntityId, typeof(ArgumentException), "entity ID can't be blank" },
        { Mistake.NeitherAwaitNorFinish, typeof(InvalidOperationException), "without calling Await, AwaitRequest or Finish" },
        { Mistake.AwaitTwice, typeof(InvalidOperationException), "more than once" },
        { Mistake.AwaitRequestTwice, typeof(InvalidOperationException), "more than once" },
        { Mistake.AwaitThenAwaitRequest, typeof(InvalidOperationException), "more than once" },
        { Mistake.FinishTwice, typeof(InvalidOperationException), "more than once" },
        { Mistake.AwaitThenFinish, typeof(InvalidOperationException), "more than once" },
        { Mistake.FinishThenAwait, typeof(InvalidOperationException), "more than once" },
        { Mistake.PublishFirst, typeof(InvalidOperationException), "Publish before Await, AwaitRequest or Finish" },
        { Mistake.NoPublish, typeof(InvalidOperationException), "without publishing" },
    };

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Theory]
    [MemberData(nameof(Mistakes))]
    public async Task A_mistake_at_the_start_is_refused(Mistake mistake, Type expectedType, string expectedMessage)
    {
        await using var shop = await Shop.OpenAsync(server);
        await using var scope = shop.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ShopDbContext>();

        var error = await Should.ThrowAsync<Exception>(() =>
            db.StartAsync(new FaultyProcess(mistake, inTransition: false), new ShopOutbox(), CancellationToken));

        ShouldBe(error, expectedType, expectedMessage);
        // Even if the caller carries on and saves.
        await db.SaveChangesAsync(CancellationToken);
        (await shop.ReadAsync(reader => reader.Set<FaultyProcess>().CountAsync(CancellationToken))).ShouldBe(0);
        (await shop.ReadOutboxAsync()).ShouldBeEmpty();
    }

    [Theory]
    [MemberData(nameof(Mistakes))]
    public async Task A_mistake_in_a_transition_is_refused(Mistake mistake, Type expectedType, string expectedMessage)
    {
        await using var shop = await Shop.OpenAsync(server);
        var process = new FaultyProcess(mistake, inTransition: true);
        await using (var scope = shop.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ShopDbContext>();
            await db.StartAsync(process, new ShopOutbox(), CancellationToken);
            await db.SaveChangesAsync(CancellationToken);
        }

        var error = await Should.ThrowAsync<Exception>(() =>
            shop.ConsumeAsync<FaultyProcess, FaultyState>(
                new FanInCompletion<FaultyState>(process.Id, FaultyState.First, "entity-1", "only")));

        ShouldBe(error, expectedType, expectedMessage);
        var saved = await shop.ReadAsync(db => db.Set<FaultyProcess>().SingleAsync(CancellationToken));
        saved.State.ShouldBe(FaultyState.First);
        saved.AwaitedEntityId.ShouldBe("entity-1");
        saved.RemainingParticipants.ShouldBe(["only"]);
        saved.IsCompleted.ShouldBeFalse();
        (await shop.ReadOutboxAsync()).ShouldBe([new FaultyMessage(process.Id)]);
    }

    [Theory]
    [InlineData(Mistake.NeitherAwaitNorFinish)]
    // Waits for someone else instead.
    [InlineData(Mistake.NoPublish)]
    public async Task Cancelling_without_finishing_is_refused(Mistake mistake)
    {
        await using var shop = await Shop.OpenAsync(server);
        var process = new FaultyProcess(mistake, inTransition: true);
        await using var scope = shop.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ShopDbContext>();
        await db.StartAsync(process, new ShopOutbox(), CancellationToken);
        await db.SaveChangesAsync(CancellationToken);

        var error = await Should.ThrowAsync<Exception>(() =>
            shop.CancelAsync<FaultyProcess, FaultyState>(process.Id));

        ShouldBe(error, typeof(InvalidOperationException), "returned from OnCancel without calling Finish");
        var saved = await shop.ReadAsync(reader => reader.Set<FaultyProcess>().SingleAsync(CancellationToken));
        saved.State.ShouldBe(FaultyState.First);
        saved.IsCompleted.ShouldBeFalse();
        (await shop.ReadOutboxAsync()).ShouldBe([new FaultyMessage(process.Id)]);
    }

    [Fact]
    public void A_process_without_a_parameterless_constructor_is_refused_when_the_model_is_built()
    {
        using var db = new UnloadableContext(server);

        var error = Should.Throw<InvalidOperationException>(() => db.Model);

        error.Message.ShouldContain(nameof(UnloadableProcess));
        error.Message.ShouldContain("parameterless constructor");
    }

    private static void ShouldBe(Exception error, Type expectedType, string expectedMessage)
    {
        error.ShouldBeOfType(expectedType);
        error.Message.ShouldContain(nameof(FaultyProcess));
        error.Message.ShouldContain(expectedMessage, Case.Sensitive);
    }

    /// <summary>EF Core could load it with its only constructor, which would publish again.</summary>
    private sealed class UnloadableProcess : FanInProcess<FaultyState>
    {
        public UnloadableProcess(string name)
        {
            Name = name;
            Await(FaultyState.First, name, ["only"]);
            Publish(new FaultyMessage(Id));
        }

        public string Name { get; private set; }

        protected override void OnAdvance() => Finish();
    }

    private sealed class UnloadableContext(IDatabaseServer server) : DbContext
    {
        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder) =>
            server.Configure(optionsBuilder, "never_created");

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.ApplyConfiguration(new FanInProcessConfiguration<UnloadableProcess, FaultyState>());
            server.MapConcurrencyToken(modelBuilder.Entity<UnloadableProcess>());
        }
    }
}

public sealed class SqlServerMisuseTests(SqlServer server) : MisuseTests(server);

public sealed class PostgreSqlMisuseTests(PostgreSqlServer server) : MisuseTests(server);
