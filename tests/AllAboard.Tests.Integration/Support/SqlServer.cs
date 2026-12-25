using AllAboard.Tests.Integration.Support;

using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

using Testcontainers.MsSql;

using Xunit;

[assembly: AssemblyFixture(typeof(SqlServer))]

namespace AllAboard.Tests.Integration.Support;

public sealed class SqlServer : IDatabaseServer, IAsyncLifetime
{
    private readonly MsSqlContainer _container = new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest").Build();

    public async ValueTask InitializeAsync() => await _container.StartAsync();

    public ValueTask DisposeAsync() => _container.DisposeAsync();

    public void Configure(DbContextOptionsBuilder options, string database) =>
        options.UseSqlServer(
            new SqlConnectionStringBuilder(_container.GetConnectionString()) { InitialCatalog = database }.ConnectionString);

    public void MapConcurrencyToken(EntityTypeBuilder entity) =>
        entity.Property<byte[]>("RowVersion").IsRowVersion();
}
