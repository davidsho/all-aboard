using AllAboard.Tests.Integration.Support;

using Microsoft.EntityFrameworkCore;

using Shouldly;

using Xunit;

namespace AllAboard.Tests.Integration;

/// <summary>Proves that the tests reach a real database. The classes below run them on each one.</summary>
public abstract class SaveAndReadTests(IDatabaseServer server)
{
    [Fact]
    public async Task A_saved_row_can_be_read_back()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var database = $"notes_{Guid.NewGuid():N}";
        await using (var db = new NotesContext(server, database))
        {
            await db.Database.EnsureCreatedAsync(cancellationToken);
            db.Add(new Note { Text = "All aboard" });
            await db.SaveChangesAsync(cancellationToken);
        }

        // A context of its own, because the first one would return the object it still holds.
        await using var reader = new NotesContext(server, database);
        var note = await reader.Set<Note>().SingleAsync(cancellationToken);

        note.Text.ShouldBe("All aboard");
    }

    private sealed class Note
    {
        public int Id { get; init; }
        public required string Text { get; init; }
    }

    private sealed class NotesContext(IDatabaseServer server, string database) : DbContext
    {
        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder) =>
            server.Configure(optionsBuilder, database);

        protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.Entity<Note>();
    }
}

public sealed class SqlServerSaveAndReadTests(SqlServer server) : SaveAndReadTests(server);

public sealed class PostgreSqlSaveAndReadTests(PostgreSqlServer server) : SaveAndReadTests(server);
