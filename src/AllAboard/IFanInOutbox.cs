using Microsoft.EntityFrameworkCore;

namespace AllAboard;

/// <summary>Your outbox, which stores the messages that a process publishes.</summary>
public interface IFanInOutbox
{
    /// <summary>
    /// Adds the message to <paramref name="db"/>, so that it is saved together with the process. It must not save,
    /// commit or send.
    /// </summary>
    Task AddAsync(DbContext db, object message, CancellationToken cancellationToken);
}
