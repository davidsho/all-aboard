using System.Reflection;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace AllAboard;

/// <summary>
/// Maps the properties of <see cref="FanInProcess{TState}"/>. You map your own, the table, and a concurrency token.
/// </summary>
public class FanInProcessConfiguration<TProcess, TState> : IEntityTypeConfiguration<TProcess>
    where TProcess : FanInProcess<TState>
    where TState : struct, Enum
{
    public void Configure(EntityTypeBuilder<TProcess> builder)
    {
        ValidateParameterlessConstructor();
        builder.HasKey(process => process.Id);
        builder.Property(process => process.Id).ValueGeneratedNever();
        // By name, so that reordering the enum doesn't change what the saved rows mean.
        builder.Property(process => process.State).HasConversion<string>();
        builder.Property(process => process.AwaitedEntityId);
        builder.PrimitiveCollection(process => process.RemainingParticipants);
        builder.Property(process => process.AwaitingSince);
        builder.Property(process => process.IsCompleted);
        // For finding overdue processes.
        builder.HasIndex(process => new { process.IsCompleted, process.AwaitingSince });
    }

    private static void ValidateParameterlessConstructor()
    {
        const BindingFlags AnyAccess = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        if (typeof(TProcess).GetConstructor(AnyAccess, Type.EmptyTypes) is null)
        {
            throw new InvalidOperationException(
                $"'{typeof(TProcess).Name}' needs a parameterless constructor, which can be private. Without one, "
                + "EF Core runs another constructor on every load, which would publish its first message again.");
        }
    }
}
