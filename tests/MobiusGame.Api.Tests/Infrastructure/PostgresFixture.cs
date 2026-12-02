using Npgsql;
using Testcontainers.PostgreSql;

namespace MobiusGame.Api.Tests.Infrastructure;

/// <summary>
/// 整合測試共用一個真的 PostgreSQL 容器（需要 Docker）。
/// 併發測試必須用真的資料庫，記憶體模擬測不出列鎖與交易的行為。
/// </summary>
public sealed class PostgresFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder("postgres:17").Build();

    public string ConnectionString => _container.GetConnectionString();

    public NpgsqlDataSource DataSource { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        await _container.StartAsync();
        DataSource = NpgsqlDataSource.Create(ConnectionString);
    }

    public async Task DisposeAsync()
    {
        await DataSource.DisposeAsync();
        await _container.DisposeAsync();
    }
}

[CollectionDefinition(Name)]
public sealed class DbCollection : ICollectionFixture<PostgresFixture>
{
    public const string Name = "db";
}
