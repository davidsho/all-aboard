using Microsoft.EntityFrameworkCore;

namespace AllAboard;

public static class FanInDbContextExtensions
{
    /// <summary>
    /// Adds a new process and its first messages to <paramref name="db"/>. Nothing is stored until you call
    /// <see cref="DbContext.SaveChangesAsync(CancellationToken)"/>, which can save your own data with them.
    /// </summary>
    public static async Task StartAsync<TState>(
        this DbContext db,
        FanInProcess<TState> process,
        IFanInOutbox outbox,
        CancellationToken cancellationToken = default)
        where TState : struct, Enum
    {
        db.Add(process);
        foreach (var message in process.PublishedMessages)
        {
            await outbox.AddAsync(db, message, cancellationToken).ConfigureAwait(false);
        }
    }
}
