# AllAboard

A small .NET library for one job: a process waits for a known list of participants to finish work on one entity, then moves on exactly once. It can also wait for your own service, such as for a second API request, and your service can cancel it.

It needs .NET 10 and EF Core 10, and has no code for any particular database. Its tests run on SQL Server and PostgreSQL. You bring the database, the concurrency token, the outbox, and a consumer that saves and retries.

## The problem

An order can't ship until the warehouse has picked it and payments has charged for it. Both work at their own pace and report back by message. Something has to remember who is still outstanding, and act once when nobody is. The usual hand-written version goes wrong when a message arrives twice, or when the last two arrive together and the order ships twice or never.

Some steps wait for your own service instead. A change to an order might need someone to approve it before billing and inventory apply it. No participant reports that, so without support for it a service would have to invent one.

Sometimes the work isn't wanted any more, such as when a customer cancels an order that the warehouse is still picking. Your service then has to end the process and say so in the same save, even if the last participant completes at that moment.

### Rules

1. A duplicate, stale or unexpected completion must never advance the process, and must be logged.
2. If the last participants complete at the same moment, the process must advance exactly once.
3. A state change and its outgoing events must commit together or not at all.
4. A process that has waited too long must be easy to query.
5. A change to the expected participants must only affect states entered after it is deployed.
6. A state that waits for a request must be left only when your service advances it, never by a completion. A request that doesn't count must change nothing and tell the caller, and isn't logged.
7. Your service can cancel an unfinished process, whatever it is waiting for. It must never move on afterwards. A cancellation that doesn't count must change nothing and tell the caller, and isn't logged.

### Out of scope

- Participant failures. Participants use their own dead-letter queues, and the process keeps waiting.
- Waiting for several entities at once, or for a request and participants in the same state.
- Undoing work that participants have done, or telling them to stop, when a process is cancelled. Publish an event for that.
- Deciding which states can be cancelled. Check first, with the same `DbContext`.
- Passing a request's data through the library. Set it on the process first.
- Waiting for the same state and entity twice in one process (see [Limits](#limits)).
- Branching, compensation, timers, scheduling, dashboards and other ORMs.

## Public API

Six public types, in one package:

| Type | Purpose |
|---|---|
| `FanInProcess<TState>` | Base class for your process. Holds what it is waiting for, and nothing else |
| `FanInCompletion<TState>` | What a participant reports: process ID, state, entity ID and participant |
| `FanInHandler<TProcess, TState>` | Applies one completion, request or cancellation to your `DbContext`, which you then save |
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

    protected abstract void OnAdvance();
    protected virtual void OnCancel(); // Calls Finish by default.

    protected void Await(TState state, string entityId, IReadOnlyCollection<string> participants);
    protected void AwaitRequest(TState state);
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

    // Returns whether the request counted. Never saves.
    public Task<bool> AdvanceAsync(DbContext db, Guid processId, TState state,
        CancellationToken cancellationToken = default);

    // Returns whether the cancellation counted. Never saves.
    public Task<bool> CancelAsync(DbContext db, Guid processId, CancellationToken cancellationToken = default);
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

Some mistakes would leave a process waiting forever, or lose a cancellation, without an error, so these throw instead, before anything is saved:

- `Await` with no participants, a blank or repeated participant, or a blank entity ID.
- Creating a process, or returning from `OnAdvance`, without calling exactly one of `Await`, `AwaitRequest` and `Finish`.
- Returning from `OnCancel` without calling `Finish`.
- `Publish` before `Await`, `AwaitRequest` or `Finish`. The event would carry the old state, and every reply to it would be stale.
- `Await` without a `Publish`, because nobody would know to start. `AwaitRequest` without one is allowed, because your service does the next step.
- Applying a completion that doesn't count while the `DbContext` holds an unsaved completion, request or cancellation for a process that it loaded. That could be a retry with the context of a failed attempt, which would look like a duplicate.
- Advancing or cancelling a process while the `DbContext` holds an unsaved completion, request or cancellation for it, even if this one would count. A failed attempt can leave the process waiting in the same state, so a retry would move it on twice.
- Starting, handling, advancing or cancelling a process whose mapping has no concurrency token. Two completions could overwrite each other, and the process would never finish.

`Await`, `AwaitRequest`, `Finish` and `Publish` check what they can when they are called. `StartAsync` checks the rest for a new process, and the handler does after `OnAdvance` or `OnCancel`. The base class constructor can't check anything, because EF Core also runs it on every load.

**Only call `Publish` from your constructor, `OnAdvance` or `OnCancel`.** The library passes messages to the outbox only after it has run one of them. From any other method, `Publish` either throws or loses the message.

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
```

`OnAdvance` and `OnCancel` run again if your consumer or request retries, so they must only change the process and publish. They are synchronous to discourage anything else.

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

### Example: waiting for a request

Someone has to approve a change to an order before `billing` and `inventory` apply it. A rejected change waits until it is revised or withdrawn.

```csharp
public enum OrderChangeState { Created, Rejected, Applying }

public enum OrderChangeDecision { Approve, Reject, Revise, Withdraw }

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

`OnAdvance` gets no data from the request. Set it on the process first, and save only if advancing counts:

```csharp
// Where you handle a decision on a new change, with db and handler injected from a scope that is new for every attempt.
var change = await db.Set<OrderChange>().FindAsync([request.ChangeId], cancellationToken);

// This change can return to Created, so check that the request is for the wait that the client saw.
var counted = false;
if (change is not null && change.AwaitingSince == request.AwaitingSince)
{
    change.Decide(request.Decision);
    counted = await handler.AdvanceAsync(db, change.Id, OrderChangeState.Created, cancellationToken);
}

if (counted)
{
    db.Add(new DecisionNote(request.ChangeId, request.Note)); // Your own changes, if you have any.
    await db.SaveChangesAsync(cancellationToken);
}

// If it didn't count, don't save, because the decision is already set on the process. Tell the client instead,
// such as with 409 Conflict. If the save throws DbUpdateConcurrencyException, retry all of it in a new scope.
```

The client gets `AwaitingSince` when it reads the change, and sends it back unchanged. Read it from the database, because PostgreSQL stores it less precisely than .NET holds it. A client must not round it either, as JavaScript's `Date` does, so treat it as text there.

### Example: cancelling

A customer can cancel an order until it ships. `CancelAsync` works in any state, so check the state first:

```csharp
// Where you handle a cancellation, with db and handler injected from a scope that is new for every attempt.
var order = await db.Set<OrderFulfilment>().FindAsync([request.ProcessId], cancellationToken);
var counted = order is { State: OrderState.Preparing }
    && await handler.CancelAsync(db, order.Id, cancellationToken);
if (counted)
{
    db.Add(new CancellationNote(request.ProcessId, request.Reason)); // Your own changes, if you have any.
    await db.SaveChangesAsync(cancellationToken);
}

// If it didn't count, tell the client. If the save throws DbUpdateConcurrencyException, retry all of it in a new scope.
```

The retry checks the state again. If the last completion saved first, the order is now `Shipping`, and this example no longer cancels it.

A process that doesn't override `OnCancel` finishes without publishing anything. Participants aren't told either way, so publish an event if they should stop. Their completions no longer count, and are logged.

## Data model

Each process type has its own table, holding these properties and your own. You choose the table and column names, and your EF Core migrations create it.

| Property | SQL Server | PostgreSQL | Notes |
|---|---|---|---|
| `Id` | `uniqueidentifier` | `uuid` | Primary key, set by the library |
| `State` | `nvarchar(max)` | `text` | The enum's name, so reordering the enum doesn't affect saved rows |
| `AwaitedEntityId` | `nvarchar(max)` | `text` | Compared exactly, including case. Empty while waiting for a request |
| `RemainingParticipants` | `nvarchar(max)`, as JSON | `text[]` | Set when a state is entered. Each valid completion removes one. If it is empty and the process isn't finished, it is waiting for a request |
| `AwaitingSince` | `datetimeoffset` | `timestamptz` | When the current state was entered. Completions don't change it |
| `IsCompleted` | `bit` | `boolean` | The other properties keep their last values, so a cancelled process still shows who hadn't finished |
| Your concurrency token | `rowversion` | `xmin` | Not part of the base class |

EF Core picks these types. An index on `IsCompleted` and `AwaitingSince` keeps the overdue query fast. That query is ordinary LINQ, and its rows show who is outstanding. The last condition leaves out processes that wait for a request, because no participant is late:

```csharp
db.Set<OrderFulfilment>()
    .Where(p => !p.IsCompleted && p.AwaitingSince < cutoff && p.RemainingParticipants.Any())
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
2. Logs a warning and returns `false` if the process is missing, finished or waiting for a request, the state or entity differs, or the participant isn't in the remaining list.
3. Removes the participant. If none remain, calls `OnAdvance`.
4. Passes any published events to the outbox and returns `true`.

For each request, `AdvanceAsync` finds the process the same way. It returns `false`, without a warning, if the process is missing, finished, in another state or waiting for participants. Otherwise it calls `OnAdvance`, passes any published events to the outbox and returns `true`.

For each cancellation, `CancelAsync` finds the process the same way. It returns `false`, without a warning, if the process is missing or finished. Otherwise it calls `OnCancel`, passes any published events to the outbox and returns `true`.

None of them saves. Your consumer calls `SaveChangesAsync` once, and that one save is the transaction, including any changes of your own.

If another completion saved first, the save throws EF Core's `DbUpdateConcurrencyException`, and none of it is stored. **Retry the whole consumer with a new `DbContext`**, which loads the new state and carries on from there. The old one still holds the failed attempt. There is no retry helper, because a retry must also repeat your own changes.

**Your consumer must allow at least as many attempts as there are participants.** Each participant that saves first can cause one rejection, so when 5 finish together, the last may need 5 attempts. That is the minimum, and it assumes that only completions change the row. Your own writes to it can cause rejections too, so allow a few more. These rejections are normal, not a sign of a fault. Handling one process's completions one at a time, such as by using the process ID as the Kafka message key, mostly avoids them.

The same applies to requests. If two overlap, one save throws, and its retry with a new `DbContext` returns `false` because the process has moved on. If a cancellation overlaps a completion or request, one save also throws. After a cancellation has saved, the other's retry returns `false`. After a completion or request has saved, the cancellation's retry cancels the process in its new state, or returns `false` if that finished it.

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
| A completion arrives while the process waits for a request | Logged and ignored |
| A request arrives twice, or for a process that has moved on | It doesn't count, and `AdvanceAsync` tells the caller. If the process is waiting for a request in the same state again, see [Limits](#limits) |
| Two requests arrive at once | One save wins and the other is rejected. Its retry doesn't count |
| A process is cancelled as its last participant completes | One save wins and the other is rejected. If the cancellation won, the retried completion is logged and ignored. If the completion won, the retried cancellation cancels the process in its new state |
| A completion arrives after the process was cancelled | Logged and ignored |
| A cancellation arrives twice, or for a finished process | It doesn't count, and `CancelAsync` tells the caller |
| Your consumer runs out of retries | The completion goes to your dead-letter queue and the process waits. Replay it |
| The save fails or the service stops before it commits | Neither the state, the events nor your own changes are saved. The message is delivered again |
| Your consumer never saves | Nothing is stored, and the process keeps waiting |
| `OnAdvance` throws for a completion | Don't save. Nothing is stored, and the last participant stays outstanding. Fix the code, then replay the completion from your dead-letter queue |
| `OnAdvance` throws for a request, or `OnCancel` throws | Don't save. Nothing is stored, and the process keeps waiting. The error reaches the caller, so tell the client that it failed. Nothing replays it, so the client must send it again once the cause is fixed |
| A participant fails or its completion is lost | The process waits. Find it with the overdue query, then publish the completion again |
| A deployment adds a participant | Processes already waiting ignore it, and log its completions |
| A deployment removes a participant | Processes already waiting still need it. Keep it running until no row lists it |
| The request that starts a process is delivered twice | Two processes start. Put a unique index on your own key, such as `OrderId` |

### Limits

- **The same state and entity can't be awaited twice in one process.** A late duplicate from the first wait would count towards the second. Use a new entity ID for each attempt, such as a picking ID instead of the order ID.
- **The library can't tell that a request is a late duplicate from an earlier wait in the same state.** If a process can return to a state, compare the `AwaitingSince` that the client saw, as it was read from the database, with the process's own before you advance it. The [example](#example-waiting-for-a-request) does this.
- **A duplicate and an unknown participant look the same in the log.** The process only keeps who is left. The warning includes the completion and the remaining list.
- **Use a new `DbContext` for each message or request, and for each retry.** EF Core returns the copy of the process that a context already holds, so one that is out of date could make a valid completion look like a duplicate. Retrying with the context of a failed attempt throws instead of losing the completion, request or cancellation.
- **A process instance can only be started once.** If the save fails, retry with a new `DbContext` and a new process. Starting the same instance again throws.
- **The outbox must write through the `DbContext` it is given.** One that runs its own SQL would write outside the transaction.
- **A process needs a parameterless constructor, which can be private.** Without one, EF Core runs your other constructor on every load, which would publish the first event again. The mapping throws if it is missing. That happens when EF Core first builds the model: when you add a migration, or the first time the app uses the `DbContext`.
- **The library can't tell whether a concurrency token really changes.** It checks only that there is one. A version number that you forget to increase would let completions overwrite each other.
- **Messages must carry the state as its name.** .NET's JSON serialiser sends enums as numbers by default. If someone then reorders the enum, messages already on their way mean a different state, so their completions are ignored and the process keeps waiting. `JsonStringEnumConverter` avoids this.
- **Don't rename or remove a state while a row or message uses it.** The row would no longer load, and the message would no longer match.

## Test plan

xUnit tests use the public API, with sample order processes. All of them run on both SQL Server 2022 and PostgreSQL 16, in containers. Other EF Core relational databases may work, but are untested.

| Rule | Tests |
|---|---|
| 1. Ignored completions | Duplicate, earlier state, wrong entity, unknown participant, unknown process and finished process. Each changes nothing, adds no event and logs one warning |
| 2. Advances once | Hold two completions until both have loaded the process, then release them: one throws `DbUpdateConcurrencyException`, and its retry advances the process with one event. Repeat with 25 at once, allowing 25 attempts each. On SQL Server, run both with `READ_COMMITTED_SNAPSHOT` on and off, because it changes how reads and writes block each other |
| 3. Commits together | Make the outbox, and then the save, fail: neither the state, an event nor the consumer's own row is saved. The same is true if the consumer never saves, or its save is rejected |
| 4. Overdue | Finds only unfinished processes past the cutoff that wait for participants. A completion doesn't reset the time |
| 5. Deployments | Start a process, change the list in code, then finish it with the old list. The next state uses the new one |
| 6. Requests | Advance a process with your own row, then make the save fail or never happen. Overlap two requests: one throws `DbUpdateConcurrencyException`, and its retry doesn't count. Advance a process that is missing, finished, in another state or waiting for participants: nothing changes or is logged. Complete one that waits for a request: it stays, and logs one warning. Return to a state, then send the first wait's `AwaitingSince`: it doesn't count |
| 7. Cancelling | Cancel a process that waits for participants, with your own row, then make the save fail or never happen. Cancel one that waits for a request, and one that doesn't override `OnCancel`. Cancel one that is missing or finished: nothing changes or is logged. Overlap a cancellation with the last completion, with each one saving first: the other throws `DbUpdateConcurrencyException`, then retry it. On SQL Server, run this with `READ_COMMITTED_SNAPSHOT` on and off |

Also tested: a process from start to finish, starting and completing, advancing or cancelling one with a single `DbContext`, a retry that wrongly uses the same one, retrying a failed start, both transitions from `Preparing`, and each misuse that must throw, including a missing concurrency token. A missing parameterless constructor must throw when the model is first built.

## Compared with MassTransit and Wolverine

From their docs on 25 December 2026, for MassTransit 9.3 and Wolverine 7.4.

| | AllAboard | MassTransit sagas | Wolverine sagas |
|---|---|---|---|
| Fan-in | The main feature. It can also wait for a request, and be cancelled | [Composite events](https://masstransit.massient.com/guides/saga-state-machines/composite-event/) fire when every listed event has arrived. The list is in the state machine's code | A [fan-in guide](https://wolverinefx.net/guide/durability/saga-fan-in.html) uses the same shrinking list, which you write yourself |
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
5. **Waiting for a request.** Rule 6.
6. **Cancelling.** Rule 7.
7. **First release.** A README with the example, limits and participant rules, and publishing to NuGet.
