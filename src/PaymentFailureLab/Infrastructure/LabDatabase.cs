using Npgsql;

namespace PaymentFailureLab.Infrastructure;

/// <summary>
/// A throwaway PostgreSQL schema for one scenario run. Every run starts from an
/// empty schema, so runs cannot influence each other, and the schema is dropped
/// when the run ends.
/// </summary>
internal sealed class LabDatabase : IAsyncDisposable
{
    private readonly NpgsqlDataSource _admin;
    private readonly string _schema;

    private LabDatabase(NpgsqlDataSource admin, NpgsqlDataSource dataSource, string schema)
    {
        _admin = admin;
        DataSource = dataSource;
        _schema = schema;
    }

    public NpgsqlDataSource DataSource { get; }

    public static async Task<LabDatabase> CreateAsync(string connectionString, string schemaSql, CancellationToken ct)
    {
        var schema = $"lab_{Guid.NewGuid():N}";
        var admin = NpgsqlDataSource.Create(connectionString);
        await using (var create = admin.CreateCommand($"CREATE SCHEMA {schema}"))
        {
            await create.ExecuteNonQueryAsync(ct);
        }

        var builder = new NpgsqlConnectionStringBuilder(connectionString)
        {
            SearchPath = schema,
            MaxPoolSize = 80,
            // Lock waits are part of what we measure; never let a lab run hang.
            CommandTimeout = 60,
            Timeout = 60,
        };
        var dataSource = NpgsqlDataSource.Create(builder.ConnectionString);
        await using (var setup = dataSource.CreateCommand(schemaSql))
        {
            await setup.ExecuteNonQueryAsync(ct);
        }

        return new LabDatabase(admin, dataSource, schema);
    }

    public async Task<T> ScalarAsync<T>(string sql, CancellationToken ct, params object[] args)
    {
        await using var command = DataSource.CreateCommand(sql);
        foreach (var arg in args)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = arg });
        }

        var value = await command.ExecuteScalarAsync(ct);
        return value is null or DBNull ? default! : (T)Convert.ChangeType(value, typeof(T), System.Globalization.CultureInfo.InvariantCulture);
    }

    public async Task ExecuteAsync(string sql, CancellationToken ct, params object[] args)
    {
        await using var command = DataSource.CreateCommand(sql);
        foreach (var arg in args)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = arg });
        }

        await command.ExecuteNonQueryAsync(ct);
    }

    public async ValueTask DisposeAsync()
    {
        await DataSource.DisposeAsync();
        await using (var drop = _admin.CreateCommand($"DROP SCHEMA {_schema} CASCADE"))
        {
            await drop.ExecuteNonQueryAsync();
        }

        await _admin.DisposeAsync();
    }
}
