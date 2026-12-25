using System.Text.Json;

using Microsoft.EntityFrameworkCore;

namespace AllAboard.Tests.Integration.Orders;

/// <summary>A simple outbox table. Nothing sends its messages, because the tests only read them.</summary>
public sealed class OutboxMessage
{
    public int Id { get; init; }
    public required string Type { get; init; }
    public required string Body { get; init; }

    public static OutboxMessage From(object message) => new()
    {
        Type = message.GetType().FullName!,
        Body = JsonSerializer.Serialize(message),
    };

    public object ToMessage() =>
        JsonSerializer.Deserialize(Body, typeof(OutboxMessage).Assembly.GetType(Type, throwOnError: true)!)!;
}

public sealed class ShopOutbox : IFanInOutbox
{
    public Task AddAsync(DbContext db, object message, CancellationToken cancellationToken)
    {
        db.Add(OutboxMessage.From(message));
        return Task.CompletedTask;
    }
}
