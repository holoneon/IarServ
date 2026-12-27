using System.Collections.Concurrent;
using System.Data.Common;
using MySqlConnector;
#if !NO_NPGSQL
using Npgsql;
#endif

namespace IarServ.Data;

public enum DbProvider { MySql, PostgreSql }

/// <summary>
/// Thin ADO.NET wrapper that hides the MySQL / PostgreSQL differences in the
/// OpenSim schemas: identifier quoting, and PG columns that may be typed uuid
/// (later OpenSim PG migrations) or varchar (older ones).
/// </summary>
public sealed class Db
{
    public DbProvider Provider { get; }
    private readonly string _cs;
    private readonly ConcurrentDictionary<string, bool> _uuidColumns = new(StringComparer.Ordinal);
    private volatile bool _columnTypesLoaded;
    private readonly SemaphoreSlim _typeLock = new(1, 1);

    public Db(string provider, string connectionString)
    {
        Provider = ParseProvider(provider);
        _cs = connectionString;
        if (string.IsNullOrWhiteSpace(_cs))
            throw new InvalidOperationException("Database connection string is empty");
#if NO_NPGSQL
        if (Provider == DbProvider.PostgreSql)
            throw new InvalidOperationException("This build was compiled without PostgreSQL support");
#endif
    }

    public static DbProvider ParseProvider(string s) => (s ?? "").Trim().ToLowerInvariant() switch
    {
        "mysql" or "mariadb" or "" => DbProvider.MySql,
        "pgsql" or "postgres" or "postgresql" or "npgsql" => DbProvider.PostgreSql,
        _ => throw new InvalidOperationException($"Unknown database provider '{s}' (use mysql or pgsql)")
    };

    public async Task<DbConnection> OpenAsync(CancellationToken ct = default)
    {
        DbConnection c = Provider switch
        {
            DbProvider.MySql => new MySqlConnection(_cs),
#if !NO_NPGSQL
            DbProvider.PostgreSql => new NpgsqlConnection(_cs),
#endif
            _ => throw new InvalidOperationException("unsupported provider")
        };
        await c.OpenAsync(ct);
        return c;
    }

    /// <summary>Quote an identifier. OpenSim's PG schema uses quoted camelCase names.</summary>
    public string Q(string ident) => Provider == DbProvider.MySql ? $"`{ident}`" : $"\"{ident}\"";

    /// <summary>
    /// Add a UUID parameter, typed to match the column it is compared against.
    /// </summary>
    public async Task AddUuidAsync(DbCommand cmd, string name, Guid value, string table, string column, CancellationToken ct)
    {
        var p = cmd.CreateParameter();
        p.ParameterName = name;
        if (Provider == DbProvider.PostgreSql && await IsUuidColumnAsync(cmd.Connection!, table, column, ct))
            p.Value = value;
        else
            p.Value = value.ToString("D");
        cmd.Parameters.Add(p);
    }

    private async Task<bool> IsUuidColumnAsync(DbConnection conn, string table, string column, CancellationToken ct)
    {
        if (!_columnTypesLoaded)
        {
            await _typeLock.WaitAsync(ct);
            try
            {
                if (!_columnTypesLoaded)
                {
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText =
                        "SELECT table_name, column_name, data_type FROM information_schema.columns " +
                        "WHERE table_schema = current_schema()";
                    using var r = await cmd.ExecuteReaderAsync(ct);
                    while (await r.ReadAsync(ct))
                    {
                        string key = r.GetString(0) + "." + r.GetString(1);
                        _uuidColumns[key] = string.Equals(r.GetString(2), "uuid", StringComparison.OrdinalIgnoreCase);
                    }
                    _columnTypesLoaded = true;
                }
            }
            finally { _typeLock.Release(); }
        }
        return _uuidColumns.TryGetValue(table + "." + column, out bool isUuid) && isUuid;
    }

    // ---- value helpers (MySQL returns strings/unsigned, PG returns Guid/signed) ----

    public static Guid G(object? o)
    {
        if (o is null || o is DBNull) return Guid.Empty;
        if (o is Guid g) return g;
        return Guid.TryParse(Convert.ToString(o), out var r) ? r : Guid.Empty;
    }

    public static string S(object? o) => o is null || o is DBNull ? "" : Convert.ToString(o) ?? "";

    public static int I(object? o) => o is null || o is DBNull ? 0 : unchecked((int)Convert.ToInt64(o));

    public static uint U(object? o) => o is null || o is DBNull ? 0u : unchecked((uint)Convert.ToInt64(o));

    public static bool B(object? o) => o switch
    {
        null or DBNull => false,
        bool b => b,
        _ => Convert.ToInt64(o) != 0
    };
}
