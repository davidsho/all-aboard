# AllAboard

A small .NET library for one job: a process waits for a known list of participants to finish work on one entity, then moves on exactly once.

It needs .NET 10 and EF Core 10, and has no code for any particular database. Its tests run on SQL Server and PostgreSQL. You bring the database, the concurrency token, the outbox, and a consumer that saves and retries.

## The problem

An order can't ship until the warehouse has picked it and payments has charged for it. Both work at their own pace and report back by message. Something has to remember who is still outstanding, and act once when nobody is. The usual hand-written version goes wrong when a message arrives twice, or when the last two arrive together and the order ships twice or never.

### Rules

1. A duplicate, stale or unexpected completion must never advance the process, and must be logged.
2. If the last participants complete at the same moment, the process must advance exactly once.
3. A state change and its outgoing events must commit together or not at all.
4. A process that has waited too long must be easy to query.
5. A change to the expected participants must only affect states entered after it is deployed.

### Out of scope

- Participant failures. Participants use their own dead-letter queues, and the process keeps waiting.
- Waiting for several entities at once.
- Waiting for the same state and entity twice in one process (see [Limits](#limits)).
- Branching, compensation, timers, scheduling, dashboards and other ORMs.

## Public API

Six public types, in one package:

| Type | Purpose |
|---|---|
| `FanInProcess<TState>` | Base class for your process. Holds what it is waiting for, and nothing else |
| `FanInCompletion<TState>` | What a participant reports: process ID, state, entity ID and participant |
| `FanInHandler<TProcess, TState>` | Applies one completion to your `DbContext`, which you then save |
| `IFanInOutbox` | One method, which you implement over your existing outbox |
| `FanInProcessConfiguration<TProcess, TState>` | EF Core mapping for the base class |
| `FanInDbContextExtensions` | `StartAsync`, which adds a new process and its first events |

```csharp
public abstract class FanInProcess<TState> where TState : struct, Enum
{
    public Guid Id { get; }
    public TState State { get; }
    public string AwaitedEntityId { get; }
    public IReadOnlyList<string> RemainingParticipants { get; }
    public DateTimeOffset AwaitingSince { get; }
    public bool IsCompleted { get; }

    protected abstract void OnAllCompleted();

    protected void Await(TState state, string entityId, IReadOnlyCollection<string> participants);
    protected void Finish();
    protected void Publish(object message);
}

public sealed record FanInCompletion<TState>(Guid ProcessId, TState State, string EntityId, string Participant)
    where TState : struct, Enum;

public sealed class FanInHandler<TProcess, TState>
    where TProcess : FanInProcess<TState>
    where TState : struct, Enum
{
    public FanInHandler(IFanInOutbox outbox, ILogger<FanInHandler<TProcess, TState>> logger);

    // Returns whether the completion counted. Never saves.
    public Task<bool> ApplyAsync(DbContext db, FanInCompletion<TState> completion,
        CancellationToken cancellationToken = default);
}

public interface IFanInOutbox
{
    Task AddAsync(DbContext db, object message, CancellationToken cancellationToken);
}

public class FanInProcessConfiguration<TProcess, TState> : IEntityTypeConfiguration<TProcess>
    where TProcess : FanInProcess<TState>
    where TState : struct, Enum
{
    public void Configure(EntityTypeBuilder<TProcess> builder);
}

public static class FanInDbContextExtensions
{
    public static Task StartAsync<TState>(this DbContext db, FanInProcess<TState> process, IFanInOutbox outbox,
        CancellationToken cancellationToken = default) where TState : struct, Enum;
}
```

Some mistakes would leave a process waiting forever without an error, so these throw instead, before anything is saved:

- `Await` with no participants, a blank or repeated participant, or a blank entity ID.
- Creating a process, or returning from `OnAllCompleted`, without calling exactly one of `Await` and `Finish`.
- `Publish` before `Await` or `Finish`. The event would carry the old state, and every reply to it would be stale.
- `Await` without a `Publish`, because nobody would know to start.
- Applying a completion that doesn't count while the `DbContext` holds an unsaved one for a process that it loaded. That could be a retry with the context of a failed attempt, which would look like a duplicate.
- Starting or handling a process whose mapping has no concurrency token. Two completions could overwrite each other, and the process would never finish.

`Await`, `Finish` and `Publish` check what they can when they are called. `StartAsync` checks the rest for a new process, and the handler does after `OnAllCompleted`. The base class constructor can't check anything, because EF Core also runs it on every load.

### Example: order fulfilment

The process owns every transition. Here, an order that the customer collects skips shipping.

```csharp
public enum OrderState { Preparing, Shipping }

public sealed class OrderFulfilment : FanInProcess<OrderState>
{
    // For EF Core. See Limits.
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

    protected override void OnAllCompleted()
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
}
```

`OnAllCompleted` runs again if your consumer retries, so it must only change the process and publish. It is synchronous to discourage anything else.

Set-up is an outbox adapter, two registrations and the mapping:

```csharp
public sealed class ShopOutbox : IFanInOutbox
{
    // Adds a row to the DbContext it is given. It must not save, commit or send.
    public Task AddAsync(DbContext db, object message, CancellationToken cancellationToken)
    {
        db.Add(OutboxMessage.From(message));
        return Task.CompletedTask;
    }
}

services.AddScoped<IFanInOutbox, ShopOutbox>();
services.AddScoped<FanInHandler<OrderFulfilment, OrderState>>();

// In ShopDbContext.OnModelCreating
modelBuilder.ApplyConfiguration(new FanInProcessConfiguration<OrderFulfilment, OrderState>());
modelBuilder.Entity<OrderFulfilment>().Property<byte[]>("RowVersion").IsRowVersion();
```

The last line is your concurrency token, here for SQL Server. On PostgreSQL it would be `Property<uint>("Version").IsRowVersion()`, which uses the built-in `xmin` column. Any EF Core concurrency token works, as long as its value changes on every update.

Start a process in the same save as your own data. Your consumer applies completions the same way:

```csharp
// Where you create the order. db (ShopDbContext) and outbox (IFanInOutbox) are injected, from the same scope.
db.Add(order);
await db.StartAsync(new OrderFulfilment(order.Id, order.IsCollection), outbox, cancellationToken);
await db.SaveChangesAsync(cancellationToken);

// In your consumer, with db and handler injected from a scope that is new for every attempt.
var counted = await handler.ApplyAsync(
    db,
    new FanInCompletion<OrderState>(message.ProcessId, message.State, message.EntityId, "warehouse"),
    cancellationToken);
if (counted)
{
    db.Add(new Picking(message.EntityId)); // Your own changes, if you have any.
}

await db.SaveChangesAsync(cancellationToken);
// Acknowledge the message only now. If anything above throws, retry all of it in a new scope.
```

## Data model

Each process type has its own table, holding these properties and your own. You choose the table and column names, and your EF Core migrations create it.

| Property | SQL Server | PostgreSQL | Notes |
|---|---|---|---|
| `Id` | `uniqueidentifier` | `uuid` | Primary key, set by the library |
| `State` | `nvarchar(max)` | `text` | The enum's name, so reordering the enum doesn't affect saved rows |
| `AwaitedEntityId` | `nvarchar(max)` | `text` | Compared exactly, including case |
| `RemainingParticipants` | `nvarchar(max)`, as JSON | `text[]` | Set when a state is entered. Each valid completion removes one |
| `AwaitingSince` | `datetimeoffset` | `timestamptz` | When the current state was entered. Completions don't change it |
| `IsCompleted` | `bit` | `boolean` | The other properties keep their last values |
| Your concurrency token | `rowversion` | `xmin` | Not part of the base class |

EF Core picks these types. An index on `IsCompleted` and `AwaitingSince` keeps the overdue query fast. That query is ordinary LINQ, and its rows show who is outstanding:

```csharp
db.Set<OrderFulfilment>().Where(p => !p.IsCompleted && p.AwaitingSince < cutoff)
```

## Message flow

```mermaid
sequenceDiagram
    participant S as Your service
    participant DB as Database
    participant P as Participants
    S->>DB: Save the process and PrepareOrder (one transaction)
    DB-->>P: Your outbox delivers PrepareOrder
    P-->>S: warehouse completed
    S->>DB: Remove warehouse
    P-->>S: payments completed
    S->>DB: Remove payments, enter Shipping, add ShipOrder (one transaction)
    DB-->>P: Your outbox delivers ShipOrder
```

For each completion, the handler:

1. Finds the process with your `DbContext`, including one that you started with it but haven't saved.
2. Logs a warning and returns `false` if the process is missing or finished, the state or entity differs, or the participant isn't in the remaining list.
3. Removes the participant. If none remain, calls `OnAllCompleted`.
4. Passes any published events to the outbox and returns `true`.

It never saves. Your consumer calls `SaveChangesAsync` once, and that one save is the transaction, including any changes of your own.

If another completion saved first, the save throws EF Core's `DbUpdateConcurrencyException`, and none of it is stored. **Retry the whole consumer with a new `DbContext`**, which loads the new state and carries on from there. The old one still holds the failed attempt. There is no retry helper, because a retry must also repeat your own changes.

**Your consumer must allow at least as many attempts as there are participants.** Each participant that saves first can cause one rejection, so when 5 finish together, the last may need 5 attempts. That is the minimum, and it assumes that only completions change the row. Your own writes to it can cause rejections too, so allow a few more. These rejections are normal, not a sign of a fault. Handling one process's completions one at a time, such as by using the process ID as the Kafka message key, mostly avoids them.

**Participants must:**

- finish their work before reporting, and act only on the process's event
- return its process ID, state and entity ID unchanged, with the state sent as its name, not its number
- cope with receiving the event twice

## Failure scenarios

| What happens | Result |
|---|---|
| A completion arrives twice, or the service stops after saving but before acknowledging | The participant is no longer in the list. Logged and ignored |
| A completion arrives for an earlier state or entity | Logged and ignored |
| A participant's name is wrong or misspelt | Logged and ignored. The process keeps waiting, and the overdue query shows the name it expects |
| The last two complete at once | One save wins and the other is rejected. Your consumer retries it, and it is now the last one, so it advances the process |
| Your consumer runs out of retries | The completion goes to your dead-letter queue and the process waits. Replay it |
| The save fails or the service stops before it commits | Neither the state, the events nor your own changes are saved. The message is delivered again |
| Your consumer never saves | Nothing is stored, and the process keeps waiting |
| `OnAllCompleted` throws | Don't save. Nothing is stored, and the last participant stays outstanding. Fix the code, then replay the completion from your dead-letter queue |
| A participant fails or its completion is lost | The process waits. Find it with the overdue query, then publish the completion again |
| A deployment adds a participant | Processes already waiting ignore it, and log its completions |
| A deployment removes a participant | Processes already waiting still need it. Keep it running until no row lists it |
| The request that starts a process is delivered twice | Two processes start. Put a unique index on your own key, such as `OrderId` |

### Limits

- **The same state and entity can't be awaited twice in one process.** A late duplicate from the first wait would count towards the second. Use a new entity ID for each attempt, such as a picking ID instead of the order ID.
- **A duplicate and an unknown participant look the same in the log.** The process only keeps who is left. The warning includes the completion and the remaining list.
- **Use a new `DbContext` for each message, and for each retry.** EF Core returns the copy of the process that a context already holds, so one that is out of date could make a valid completion look like a duplicate. Retrying with the context of a failed attempt throws instead of losing the completion.
- **A process instance can only be started once.** If the save fails, retry with a new `DbContext` and a new process. Starting the same instance again throws.
- **The outbox must write through the `DbContext` it is given.** One that runs its own SQL would write outside the transaction.
- **A process needs a parameterless constructor, which can be private.** Without one, EF Core runs your other constructor on every load, which would publish the first event again. The mapping throws if it is missing. That happens when EF Core first builds the model: when you add a migration, or the first time the app uses the `DbContext`.
- **The library can't tell whether a concurrency token really changes.** It checks only that there is one. A version number that you forget to increase would let completions overwrite each other.
- **Messages must carry the state as its name.** .NET's JSON serialiser sends enums as numbers by default. If someone then reorders the enum, messages already on their way mean a different state, so their completions are ignored and the process keeps waiting. `JsonStringEnumConverter` avoids this.
- **Don't rename or remove a state while a row or message uses it.** The row would no longer load, and the message would no longer match.

## Test plan

xUnit tests use the public API, with a sample order process. All of them run on both SQL Server 2022 and PostgreSQL 16, in containers. Other EF Core relational databases may work, but are untested.

| Rule | Tests |
|---|---|
| 1. Ignored completions | Duplicate, earlier state, wrong entity, unknown participant, unknown process and finished process. Each changes nothing, adds no event and logs one warning |
| 2. Advances once | Hold two completions until both have loaded the process, then release them: one throws `DbUpdateConcurrencyException`, and its retry advances the process with one event. Repeat with 25 at once, allowing 25 attempts each. On SQL Server, run both with `READ_COMMITTED_SNAPSHOT` on and off, because it changes how reads and writes block each other |
| 3. Commits together | Make the outbox, and then the save, fail: neither the state, an event nor the consumer's own row is saved. The same is true if the consumer never saves, or its save is rejected |
| 4. Overdue | Finds only unfinished processes past the cutoff. A completion doesn't reset the time |
| 5. Deployments | Start a process, change the list in code, then finish it with the old list. The next state uses the new one |

Also tested: a process from start to finish, starting and completing one with a single `DbContext`, a retry that wrongly uses the same one, retrying a failed start, both transitions from `Preparing`, and each misuse that must throw, including a missing concurrency token. A missing parameterless constructor must throw when the model is first built.

## Compared with MassTransit and Wolverine

From their docs on 25 December 2026, for MassTransit 9.3 and Wolverine 7.4.

| | AllAboard | MassTransit sagas | Wolverine sagas |
|---|---|---|---|
| Fan-in | The only feature | [Composite events](https://masstransit.massient.com/guides/saga-state-machines/composite-event/) fire when every listed event has arrived. The list is in the state machine's code | A [fan-in guide](https://wolverinefx.net/guide/durability/saga-fan-in.html) uses the same shrinking list, which you write yourself |
| Simultaneous completions | Uses your concurrency token and your consumer's retries | EF Core sagas [lock the row by default](https://masstransit.massient.com/configuration/saga-repositories/entity-framework/). Optimistic concurrency needs a retry policy | EF Core sagas need [a mapped version and a retry policy](https://wolverinefx.net/guide/durability/sagas.html#saga-concurrency). For fan-in, the docs prefer handling one message at a time |
| Outbox | Yours | [Built in](https://masstransit.massient.com/concepts/outbox/) | [Built in](https://wolverinefx.net/guide/durability/efcore/outbox-and-inbox.html) |
| Timeouts and failed participants | None | Supported | Supported |
| Licence | Apache 2.0 | [Commercial from version 9](https://masstransit.massient.com/configuration/license/) | MIT |

**If you already use either one, use its sagas.** They are proven, do far more, and Wolverine's guide covers this exact case. The same is true if you need timeouts or have to react to failures.

AllAboard only makes sense if you already have consumers and an outbox, and don't want to adopt a messaging framework for one wait. What it adds over writing it yourself is having the duplicate checks, the safe handling of simultaneous completions and their tests done once. It is also new and unproven.

## Milestones

Each is one PR.

1. **Library set-up.** Replace the template's app, UI and container with an empty library and a test project that runs SQL Server and PostgreSQL in containers. Turn off image releases, and remove the container check from the ruleset.
2. **One process, start to finish, on both databases.** All six types, with completions arriving one at a time. Covers the overdue query.
3. **Simultaneous completions and rollback.** Rules 2 and 3. This is the riskiest part, so it comes before the rest.
4. **Everything that must not advance.** Rules 1 and 5, and the misuse that must throw.
5. **First release.** A README with the example, limits and participant rules, and publishing to NuGet.
