# AllAboard

A small .NET library for one job: a process waits for a known list of participants to finish work on one entity, then moves on exactly once. For example, an order ships once the warehouse has picked it and payments has charged for it, even if both report back at the same moment. A process can also wait for a request to your own service, and your service can cancel it.

You bring the database, the outbox, and a consumer that saves and retries. AllAboard brings the duplicate checks and the safe handling of simultaneous completions.

**Status:** new and unproven. Versions that start with 0 may change in breaking ways.

## Is it for you?

**If you already use [Wolverine](https://wolverinefx.net/guide/durability/saga-fan-in.html) or [MassTransit](https://masstransit.massient.com/guides/saga-state-machines/composite-event/), use its sagas instead.** They are proven and do far more. Use one of them too if you need timeouts, or have to react when a participant fails. AllAboard has neither.

AllAboard makes sense if you already have consumers and an outbox, and don't want to adopt a messaging framework for one wait. [SPEC.md](https://github.com/davidsho/all-aboard/blob/main/SPEC.md#compared-with-masstransit-and-wolverine) compares the three.

It needs .NET 10 and EF Core 10. **Only SQL Server and PostgreSQL are tested**, in versions 2022 and 16. Other EF Core relational databases may work.

## Install

```bash
dotnet add package AllAboard
```

## Example: order fulfilment

### 1. Write the process

The process owns every transition. It says who it waits for, and publishes the events that ask them to start. Here, an order that the customer collects skips shipping.

```csharp
using AllAboard;

public enum OrderState { Preparing, Shipping }

public sealed record PrepareOrder(Guid ProcessId, OrderState State, string OrderId);
public sealed record ShipOrder(Guid ProcessId, OrderState State, string ShipmentId, string OrderId);
public sealed record OrderFulfilled(Guid ProcessId, string OrderId);
public sealed record OrderCancelled(Guid ProcessId, OrderState State, string OrderId);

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

    // Runs when nobody is left to wait for.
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

    // Optional. Without it, a cancelled process finishes and publishes nothing.
    protected override void OnCancel()
    {
        Finish();
        Publish(new OrderCancelled(Id, State, OrderId));
    }
}
```

`OnAdvance` and `OnCancel` run again when your consumer retries, so they must only change the process and publish. Only call `Publish` from them or from your constructor. Anywhere else, it throws or loses the message.

### 2. Set it up

This needs an adapter for your outbox, the mapping with a concurrency token, and two registrations. `OutboxMessage` stands for whatever your outbox already uses.

```csharp
using System.Text.Json;
using System.Text.Json.Serialization;
using AllAboard;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

public sealed class OutboxMessage
{
    // Sends enums as names. See Limits.
    private static readonly JsonSerializerOptions Json = new() { Converters = { new JsonStringEnumConverter() } };

    public int Id { get; init; }
    public required string Type { get; init; }
    public required string Body { get; init; }

    public static OutboxMessage From(object message) => new()
    {
        Type = message.GetType().Name,
        Body = JsonSerializer.Serialize(message, message.GetType(), Json),
    };
}

public sealed class ShopOutbox : IFanInOutbox
{
    // Adds a row to the DbContext it is given. It must not save, commit or send.
    public Task AddAsync(DbContext db, object message, CancellationToken cancellationToken)
    {
        db.Add(OutboxMessage.From(message));
        return Task.CompletedTask;
    }
}

public sealed class Order
{
    public required string Id { get; init; }
    public required bool IsCollection { get; init; }
}

public sealed class ShopDbContext(DbContextOptions<ShopDbContext> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Order>();
        modelBuilder.Entity<OutboxMessage>();
        modelBuilder.ApplyConfiguration(new FanInProcessConfiguration<OrderFulfilment, OrderState>());

        // The concurrency token on SQL Server:
        modelBuilder.Entity<OrderFulfilment>().Property<byte[]>("RowVersion").IsRowVersion();
        // On PostgreSQL, use this line instead. It uses the built-in xmin column:
        // modelBuilder.Entity<OrderFulfilment>().Property<uint>("Version").IsRowVersion();
    }
}

public static class OrderFulfilmentServices
{
    // Call this from Program.cs, as well as your usual AddDbContext<ShopDbContext>.
    public static IServiceCollection AddOrderFulfilment(this IServiceCollection services) => services
        .AddScoped<IFanInOutbox, ShopOutbox>()
        .AddScoped<FanInHandler<OrderFulfilment, OrderState>>();
}
```

Then add an EF Core migration, which creates the process's table.

### 3. Start it and apply completions

```csharp
using AllAboard;

public sealed class OrderService(ShopDbContext db, IFanInOutbox outbox)
{
    // Stores the order, its process and PrepareOrder in one save.
    public async Task PlaceAsync(Order order, CancellationToken cancellationToken)
    {
        db.Add(order);
        await db.StartAsync(new OrderFulfilment(order.Id, order.IsCollection), outbox, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
    }
}

// The warehouse's reply. Its first three values come from PrepareOrder, unchanged. EntityId is the OrderId there.
public sealed record OrderPicked(Guid ProcessId, OrderState State, string EntityId);

// Create this from a scope that is new for every attempt, so that each one gets a new DbContext.
public sealed class OrderPickedConsumer(ShopDbContext db, FanInHandler<OrderFulfilment, OrderState> handler)
{
    public async Task HandleAsync(OrderPicked message, CancellationToken cancellationToken)
    {
        var counted = await handler.ApplyAsync(
            db,
            new FanInCompletion<OrderState>(message.ProcessId, message.State, message.EntityId, "warehouse"),
            cancellationToken);
        if (counted)
        {
            // Make your own changes here, if you have any. They are stored in the same save.
        }

        await db.SaveChangesAsync(cancellationToken);
        // Acknowledge the message only after this returns.
    }
}
```

A duplicate, late or unexpected completion changes nothing, returns `false` and logs a warning. The others, such as payments, need the same kind of consumer with their own name.

## What your consumer must do

- **Retry everything with a new `DbContext`** if anything throws, including your own changes. When two completions arrive together, one save wins and the other throws `DbUpdateConcurrencyException`. That is normal. The old `DbContext` still holds the failed attempt.
- **Allow at least one attempt per participant, and a few more.** Each participant that saves first can reject the others once, so when 5 finish together, the last may need 5 attempts. Your own writes to the row can cause more.
- **Acknowledge the message only after its save succeeds.** AllAboard never saves. If your consumer doesn't, nothing is stored and the process keeps waiting.
- **Send a message that runs out of attempts to a dead-letter queue**, and replay it. Until then, the process waits.

Handling one process's completions one at a time, such as by using the process ID as the Kafka message key, avoids most rejections.

## What participants must do

- Finish their work before reporting, and act only on the process's event.
- Return its process ID, state and entity ID unchanged, with the state as its name, not its number.
- Cope with receiving the event twice.

A participant that fails doesn't report it to the process. It uses its own dead-letter queue, and the process keeps waiting.

## Find what is overdue

A process never times out, so look for the ones that have waited too long. `RemainingParticipants` shows who hasn't finished:

```csharp
using Microsoft.EntityFrameworkCore;

public sealed class OverdueOrders(ShopDbContext db)
{
    public Task<List<OrderFulfilment>> FindAsync(DateTimeOffset cutoff, CancellationToken cancellationToken) =>
        db.Set<OrderFulfilment>()
            // PostgreSQL accepts only UTC. The last condition leaves out processes that wait for a request.
            .Where(p => !p.IsCompleted && p.AwaitingSince < cutoff.ToUniversalTime() && p.RemainingParticipants.Any())
            .ToListAsync(cancellationToken);
}
```

If a completion was lost, publish it again.

## Example: waiting for a request

Someone has to approve a change to an order before `billing` and `inventory` apply it. No participant reports that, so the process waits for your own service with `AwaitRequest`. A rejected change waits until it is revised or withdrawn.

```csharp
using AllAboard;

public enum OrderChangeState { Created, Rejected, Applying }

public enum OrderChangeDecision { Approve, Reject, Revise, Withdraw }

public sealed record OrderChangeCreated(Guid ProcessId, string OrderId);
public sealed record ApplyOrderChange(Guid ProcessId, OrderChangeState State, string ChangeId, string OrderId);
public sealed record OrderChangeClosed(Guid ProcessId, string OrderId, OrderChangeDecision? Decision);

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
```

Map it, give it a concurrency token and register its handler, as for `OrderFulfilment`. `OnAdvance` gets no data from the request, so set it on the process first, and save only if advancing counts:

```csharp
using AllAboard;
using Microsoft.EntityFrameworkCore;

// State and AwaitingSince are the ones the client saw when it read the change.
public sealed record DecideOrderChange(
    Guid ChangeId, OrderChangeState State, DateTimeOffset AwaitingSince, OrderChangeDecision Decision);

// Create this from a scope that is new for every attempt, too.
public sealed class OrderChangeService(ShopDbContext db, FanInHandler<OrderChange, OrderChangeState> handler)
{
    // If this returns false, tell the client, such as with 409 Conflict.
    // If it throws DbUpdateConcurrencyException, retry all of it in a new scope.
    // If it throws InvalidOperationException, the decision isn't allowed in this state, so don't retry it.
    public async Task<bool> DecideAsync(DecideOrderChange request, CancellationToken cancellationToken)
    {
        var change = await db.Set<OrderChange>().FindAsync([request.ChangeId], cancellationToken);
        var counted = false;
        // A change can return to Created, so check that the request is for the same wait.
        if (change is not null && change.AwaitingSince == request.AwaitingSince)
        {
            change.Decide(request.Decision);
            counted = await handler.AdvanceAsync(db, change.Id, request.State, cancellationToken);
        }

        if (counted)
        {
            await db.SaveChangesAsync(cancellationToken);
        }

        return counted;
    }
}
```

Give the client `AwaitingSince` as it was read from the database, because PostgreSQL stores it less precisely than .NET holds it. The client must send it back without rounding it, as JavaScript's `Date` does, so treat it as text there.

## Example: cancelling

`CancelAsync` works in any state, so check first whether you still allow it. If the last completion wins a race with it, the retry sees the new state:

```csharp
using AllAboard;
using Microsoft.EntityFrameworkCore;

// Create this from a scope that is new for every attempt, too.
public sealed class CancellationService(ShopDbContext db, FanInHandler<OrderFulfilment, OrderState> handler)
{
    // Returns whether it was cancelled. If this throws DbUpdateConcurrencyException, retry all of it in a new scope.
    public async Task<bool> CancelAsync(Guid processId, CancellationToken cancellationToken)
    {
        var order = await db.Set<OrderFulfilment>().FindAsync([processId], cancellationToken);
        var counted = order is { State: OrderState.Preparing }
            && await handler.CancelAsync(db, processId, cancellationToken);
        if (counted)
        {
            await db.SaveChangesAsync(cancellationToken);
        }

        return counted;
    }
}
```

Participants aren't told, and work they have done isn't undone. Publish an event from `OnCancel` if they should stop.

## Limits

- **The same state and entity can't be awaited twice in one process.** A late duplicate from the first wait would count towards the second. Use a new entity ID for each attempt, such as a picking ID instead of the order ID.
- **AllAboard can't tell that a request is a late duplicate from an earlier wait in the same state.** If a process can return to a state, compare `AwaitingSince` before you advance it, as [above](#example-waiting-for-a-request).
- **A duplicate and an unknown participant look the same in the log.** The process only keeps who is left. The warning includes the completion and the remaining list.
- **Use a new `DbContext` for each message or request, and for each retry.** EF Core returns the copy of the process that a context already holds, so one that is out of date could make a valid completion look like a duplicate. Retrying with the context of a failed attempt throws.
- **A process instance can only be started once.** If the save fails, retry with a new `DbContext` and a new process.
- **The outbox must write through the `DbContext` it is given.** One that runs its own SQL would write outside the transaction.
- **A process needs a parameterless constructor, which can be private.** The mapping throws if it is missing, when EF Core first builds the model.
- **AllAboard can't tell whether a concurrency token really changes.** It checks only that there is one. A version number that you forget to increase would let completions overwrite each other.
- **Messages must carry the state as its name.** .NET's JSON serialiser sends enums as numbers by default, and reordering the enum would change what they mean. `JsonStringEnumConverter` avoids this.
- **Don't rename or remove a state while a row or message uses it.** The row would no longer load, and the message would no longer match.

Also plan for these:

- **Changing the participants only affects states entered after you deploy.** Processes already waiting still need a participant that you removed, so keep it running until no row lists it.
- **If the request that starts a process is delivered twice, two processes start.** Put a unique index on your own key, such as `OrderId`.

[SPEC.md](https://github.com/davidsho/all-aboard/blob/main/SPEC.md) has the full design, what is out of scope, and what happens in each failure.

## Work on it

You need .NET 10, Node 22 and Docker. One command builds, lints and tests everything, and CI runs the same one:

```bash
./verify.sh
```

The tests start SQL Server 2022 and PostgreSQL 16 in containers and remove them afterwards, so Docker must be running. The first run downloads both images. Node only runs the tests of the release rules.

It also installs the built package into a new project and compiles this README's C# against it, so every C# block here must be a complete file.

The library is in `src/` and its tests are in `tests/`. The library must not reference a database provider. Only the tests do.

### PR titles and releases

A PR's title sets the version, so a check makes sure it follows [Conventional Commits](https://www.conventionalcommits.org/), such as `feat: start a process` or `fix: ignore a late completion`. Merging the PR publishes the version it calls for to NuGet. The first is always 0.1.0:

| Title | Version | After 0.2.3 | After 1.2.3 |
|---|---|---|---|
| `fix:` | Patch | 0.2.4 | 1.2.4 |
| `feat:` | Minor | 0.3.0 | 1.3.0 |
| Any type with `!`, such as `feat!:` or `chore(api)!:` | Major | 1.0.0 | 2.0.0 |
| `perf:`, `docs:`, `ci:`, `test:`, `chore:`, `refactor:`, `build:`, `style:`, `revert:` | None. It goes out with the next release | | |

- **A `BREAKING CHANGE: ...` line in a commit message** does the same as `!`, and the release notes show its text.
- **PRs are merged only by squashing**, because the squashed commit takes the PR's title, which sets the version.
- **If a release fails**, run its failed jobs again in GitHub Actions. That finishes the same version. A published version is never replaced.
- **No NuGet key is stored.** nuget.org trusts `release.yml` in this repo through a [Trusted Publishing](https://learn.microsoft.com/nuget/nuget-org/trusted-publishing) policy, so renaming that file breaks releases. The policy also names the `nuget` environment, which only `main` can deploy to, so that no other branch can publish. The `NUGET_USER` secret holds the nuget.org username that owns the policy.

The rules and steps are in [.github/release](https://github.com/davidsho/all-aboard/tree/main/.github/release).

## Licence

[Apache 2.0](https://github.com/davidsho/all-aboard/blob/main/LICENSE)
