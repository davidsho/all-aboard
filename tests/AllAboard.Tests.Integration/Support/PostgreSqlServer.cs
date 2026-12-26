using AllAboard.Tests.Integration.Support;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

using Npgsql;

using Testcontainers.PostgreSql;

using Xunit;

[assembly: AssemblyFixture(typeof(PostgreSqlServer))]

namespace AllAboard.Tests.Integration.Support;

public sealed class PostgreSqlServer : IDatabaseServer, IAsyncLifetime
{
    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder("postgres:16-alpine").Build();

    public async ValueTask InitializeAsync() => await _container.StartAsync();

    public ValueTask DisposeAsync() => _container.DisposeAsync();

    public void Configure(DbContextOptionsBuilder options, string database) =>
        options.UseNpgsql(
            new NpgsqlConnectionStringBuilder(_container.GetConnectionString())
            {
                Database = database,
                // Each test has its own database, and so would have its own pool. Their idle connections add up to more
                // than the server allows.
                Pooling = false,
            }.ConnectionString);

    public void MapConcurrencyToken(EntityTypeBuilder entity) =>
        entity.Property<uint>("Version").IsRowVersion();
}
