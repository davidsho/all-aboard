using Microsoft.EntityFrameworkCore;

namespace AllAboard;

public static class FanInDbContextExtensions
{
    /// <summary>
    /// Adds a new process and its first messages to <paramref name="db"/>. Nothing is stored until you call
    /// <see cref="DbContext.SaveChangesAsync(CancellationToken)"/>, which can save your own data with them.
    /// </summary>
    /// <remarks>
    /// If this or the save throws, retry with a new <see cref="DbContext"/> and a new process. The same process can't be
    /// started twice.
    /// </remarks>
    public static async Task StartAsync<TState>(
        this DbContext db,
        FanInProcess<TState> process,
        IFanInOutbox outbox,
        CancellationToken cancellationToken = default)
        where TState : struct, Enum
    {
        db.RequireConcurrencyToken(process);
        process.ValidateMove();
        db.Add(process);
        await db.AddMessagesAsync(process, outbox, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Passes what the process has published to the outbox, and makes the process ready to move again.</summary>
    internal static async Task AddMessagesAsync<TState>(
        this DbContext db,
        FanInProcess<TState> process,
        IFanInOutbox outbox,
        CancellationToken cancellationToken)
        where TState : struct, Enum
    {
        foreach (var message in process.PublishedMessages)
        {
            await outbox.AddAsync(db, message, cancellationToken).ConfigureAwait(false);
        }

        process.ForgetMove();
    }

    /// <summary>
    /// Throws if <paramref name="db"/> loaded the process and holds an unsaved completion, request or cancellation for
    /// it. That could be left over from a failed attempt, so a retry could look like a duplicate and be lost, or count
    /// twice.
    /// </summary>
    internal static void RefuseUnsavedAttempt<TState>(this DbContext db, FanInProcess<TState> process)
        where TState : struct, Enum
    {
        // A completion, request or cancellation that counts always changes one of these, and your own changes don't. None
        // of them counts as modified on a process that was started with this context and isn't saved yet.
        var entry = db.Entry(process);
        if (process.HasUnfinishedMove
            || entry.Property(changed => changed.RemainingParticipants).IsModified
            || entry.Property(changed => changed.AwaitingSince).IsModified
            || entry.Property(changed => changed.IsCompleted).IsModified)
        {
            throw new InvalidOperationException(
                $"The DbContext holds an unsaved completion, request or cancellation for process {process.Id}, so it "
                + "can't tell whether this one is a duplicate. To retry after an error, use a new DbContext. To apply "
                + "several with one DbContext, save after each.");
        }
    }

    /// <summary>
    /// Throws if the mapping of <paramref name="process"/> has no concurrency token. Two completions could then
    /// overwrite each other, and the process would wait forever without an error. This checks only that there is a
    /// token. It can't tell whether the token's value really changes on every update.
    /// </summary>
    internal static void RequireConcurrencyToken(this DbContext db, object process)
    {
        var mapping = db.Entry(process).Metadata;
        if (!mapping.GetProperties().Any(property => property.IsConcurrencyToken))
        {
            throw new InvalidOperationException(
                $"The mapping of '{mapping.DisplayName()}' has no concurrency token, so simultaneous completions "
                + "could overwrite each other and leave it waiting forever. In OnModelCreating, add a property whose "
                + "value changes on every update, such as one configured with IsRowVersion().");
        }
    }
}
