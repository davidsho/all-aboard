# AllAboard

A small .NET library for one job: a process waits for a known list of participants to finish work on one entity, then moves on exactly once.

It needs .NET 10, EF Core 10 and PostgreSQL. You bring the consumer and the outbox.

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
- Branching, compensation, timers, scheduling, dashboards, other databases and other ORMs.

## Public API

Six public types, in one package:

| Type | Purpose |
|---|---|
| `FanInProcess<TState>` | Base class for your process. Holds what it is waiting for, and nothing else |
| `FanInCompletion<TState>` | What a participant reports: process ID, state, entity ID and participant |
| `FanInHandler<TProcess, TState, TDbContext>` | Applies one completion |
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
    public uint Version { get; }

    protected abstract void OnAllCompleted();

    protected void Await(TState state, string entityId, IReadOnlyCollection<string> participants);
    protected void Finish();
    protected void Publish(object message);
}

public sealed record FanInCompletion<TState>(Guid ProcessId, TState State, string EntityId, string Participant)
    where TState : struct, Enum;

public sealed class FanInHandler<TProcess, TState, TDbContext>
{
    public Task HandleAsync(FanInCompletion<TState> completion, CancellationToken cancellationToken = default);
}

public interface IFanInOutbox
{
    Task AddAsync(DbContext db, object message, CancellationToken cancellationToken);
}

public static class FanInDbContextExtensions
{
    public static Task StartAsync<TState>(this DbContext db, FanInProcess<TState> process, IFanInOutbox outbox,
        CancellationToken cancellationToken = default) where TState : struct, Enum;
}
```

Some mistakes would leave a process waiting forever without an error, so these throw instead, and nothing is saved:

- `Await` with no participants, a blank or repeated participant, or a blank entity ID.
- Creating a process, or returning from `OnAllCompleted`, without calling exactly one of `Await` and `Finish`.
- `Publish` before `Await` or `Finish`. The event would carry the old state, and every reply to it would be stale.
- `Await` without a `Publish`, because nobody would know to start.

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

`OnAllCompleted` can run again if a save is rejected, so it must only change the process and publish. It is synchronous to discourage anything else.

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
services.AddSingleton<FanInHandler<OrderFulfilment, OrderState, ShopDbContext>>();

// In ShopDbContext.OnModelCreating
modelBuilder.ApplyConfiguration(new FanInProcessConfiguration<OrderFulfilment, OrderState>());
```

Start a process in the same save as your own data, then pass it completions from your consumer:

```csharp
db.Add(order);
await db.StartAsync(new OrderFulfilment(order.Id, order.IsCollection), outbox, cancellationToken);
await db.SaveChangesAsync(cancellationToken);

// In your consumer. Acknowledge the message only after this returns.
await handler.HandleAsync(
    new FanInCompletion<OrderState>(message.ProcessId, message.State, message.EntityId, "warehouse"),
    cancellationToken);
```

## Data model

Each process type has its own table, holding these columns and your own. Your EF Core migrations create it. The library sets its column names, so naming conventions don't change them.

| Column | Type | Notes |
|---|---|---|
| `id` | `uuid` | Primary key, version 7 |
| `state` | `text` | The enum's name, so reordering the enum is safe |
| `awaited_entity_id` | `text` | Compared exactly, including case |
| `remaining_participants` | `text[]` | Set when a state is entered. Each valid completion removes one |
| `awaiting_since` | `timestamptz` | When the current state was entered. Completions don't change it |
| `is_completed` | `boolean` | The other columns keep their last values |
| `xmin` | `xid` | Concurrency token. PostgreSQL has it on every row, so there is no column to add |

An index on `awaiting_since`, covering only unfinished processes, keeps the overdue query fast. That query is ordinary LINQ, and its rows show who is outstanding:

```csharp
db.Set<OrderFulfilment>().Where(p => !p.IsCompleted && p.AwaitingSince < cutoff)
```

## Message flow

```mermaid
sequenceDiagram
    participant S as Your service
    participant DB as PostgreSQL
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

1. Opens a new DI scope, so the `DbContext` and outbox are fresh, and loads the process.
2. Logs a warning and stops if the process is missing or finished, the state or entity differs, or the participant isn't in the remaining list.
3. Removes the participant. If none remain, calls `OnAllCompleted`.
4. Passes any published events to the outbox and calls `SaveChangesAsync` once. That one save is the transaction.
5. Starts again from step 1 if the save was rejected because the process row had changed. Any other error goes to your consumer.

**There is no retry limit.** Each rejection means another write to that process succeeded, so completions can't block each other forever. A fixed limit would fail when many finish together: in a throwaway test with 25 at once, the slowest needed 22 attempts.

**Participants must:**

- finish their work before reporting, and act only on the process's event
- return its process ID, state and entity ID unchanged
- cope with receiving the event twice

## Failure scenarios

| What happens | Result |
|---|---|
| A completion arrives twice, or the service stops after saving but before acknowledging | The participant is no longer in the list. Logged and ignored |
| A completion arrives for an earlier state or entity | Logged and ignored |
| A participant's name is wrong or misspelt | Logged and ignored. The process keeps waiting, and the overdue query shows the name it expects |
| The last two complete at once | One save wins. The other is rejected, reloads, finds itself the last one and advances the process |
| The save fails or the service stops before it commits | Neither the state nor the events are saved. Your consumer redelivers |
| `OnAllCompleted` throws | Nothing is saved, and the last participant stays outstanding. Fix the code, then replay the completion from your dead-letter queue |
| A participant fails or its completion is lost | The process waits. Find it with the overdue query, then publish the completion again |
| A deployment adds a participant | Processes already waiting ignore it, and log its completions |
| A deployment removes a participant | Processes already waiting still need it. Keep it running until no row lists it |
| The request that starts a process is delivered twice | Two processes start. Put a unique index on your own key, such as `OrderId` |

### Limits

- **The same state and entity can't be awaited twice in one process.** A late duplicate from the first wait would count towards the second. Use a new entity ID for each attempt, such as a picking ID instead of the order ID.
- **A duplicate and an unknown participant look the same in the log.** The process only keeps who is left. The warning includes the completion and the remaining list.
- **The outbox must write through the `DbContext` it is given.** One that runs its own SQL would write outside the transaction.
- **A process needs a parameterless constructor, which can be private.** Without one, EF Core runs your other constructor on every load, which would publish the first event again. The mapping throws at startup if it is missing.
- **Don't rename or remove a state while a row is in it.** That row would no longer load.

## Test plan

xUnit tests use the public API, with a sample order process and real PostgreSQL in containers: 16 (the oldest supported) and 19.

| Rule | Tests |
|---|---|
| 1. Ignored completions | Duplicate, earlier state, wrong entity, unknown participant, unknown process and finished process. Each changes nothing, adds no event and logs one warning |
| 2. Advances once | Hold two completions until both have loaded the process, then release them: one new state, one event. Repeat with 25 at once |
| 3. Commits together | Make the outbox, and then the save, fail: neither the state nor an event is saved. A rejected save leaves no event behind |
| 4. Overdue | Finds only unfinished processes past the cutoff. A completion doesn't reset the time |
| 5. Deployments | Start a process, change the list in code, then finish it with the old list. The next state uses the new one |

Also tested: a process from start to finish, both transitions from `Preparing`, each misuse that must throw, and the column names under a snake-case naming convention.

## Compared with MassTransit and Wolverine

From their docs on 25 December 2026, for MassTransit 9.3 and Wolverine 7.4.

| | AllAboard | MassTransit sagas | Wolverine sagas |
|---|---|---|---|
| Fan-in | The only feature | [Composite events](https://masstransit.massient.com/guides/saga-state-machines/composite-event/) fire when every listed event has arrived. The list is in the state machine's code | A [fan-in guide](https://wolverinefx.net/guide/durability/saga-fan-in.html) uses the same shrinking list, which you write yourself |
| Simultaneous completions | Rejected saves retry until they succeed | EF Core sagas [lock the row by default](https://masstransit.massient.com/configuration/saga-repositories/entity-framework/). Optimistic concurrency needs a retry policy | EF Core sagas need [a mapped version and a retry policy](https://wolverinefx.net/guide/durability/sagas.html#saga-concurrency). For fan-in, the docs prefer handling one message at a time |
| Outbox | Yours | [Built in](https://masstransit.massient.com/concepts/outbox/) | [Built in](https://wolverinefx.net/guide/durability/efcore/outbox-and-inbox.html) |
| Timeouts and failed participants | None | Supported | Supported |
| Licence | Apache 2.0 | [Commercial from version 9](https://masstransit.massient.com/configuration/license/) | MIT |

**If you already use either one, use its sagas.** They are proven, do far more, and Wolverine's guide covers this exact case. The same is true if you need timeouts or have to react to failures.

AllAboard only makes sense if you already have consumers and an outbox, and don't want to adopt a messaging framework for one wait. What it adds over writing it yourself is having the concurrency, the duplicate checks and their tests done once. It is also new and unproven.

## Milestones

Each is one PR.

1. **Library set-up.** Replace the template's app, UI and container with an empty library and a test project that runs PostgreSQL in containers. Turn off image releases, and remove the container check from the ruleset.
2. **One process, start to finish.** All six types, with completions arriving one at a time. Covers the overdue query and the naming convention test.
3. **Simultaneous completions and rollback.** Rules 2 and 3. This is the riskiest part, so it comes before the rest.
4. **Everything that must not advance.** Rules 1 and 5, and the misuse that must throw.
5. **First release.** A README with the example, limits and participant rules, and publishing to NuGet.
