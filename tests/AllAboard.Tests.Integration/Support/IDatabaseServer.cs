using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace AllAboard.Tests.Integration.Support;

/// <summary>
/// A real database server in a container of its own. All the tests in a run share it, so each test should use a
/// database with a new name.
/// </summary>
public interface IDatabaseServer
{
    /// <summary>Points a context at a database on this server. The database doesn't have to exist yet.</summary>
    void Configure(DbContextOptionsBuilder options, string database);

    /// <summary>Maps the concurrency token that SPEC.md shows for this database.</summary>
    void MapConcurrencyToken(EntityTypeBuilder entity);
}
