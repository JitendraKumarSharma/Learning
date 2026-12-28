using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;

namespace Shop.Storage;

/// <summary>
/// One SQLite file that holds everything that must survive a restart. Only one process may use it at a time,
/// because stock is reserved in memory; a second process gets a clear error instead of overselling.
/// </summary>
public sealed class ShopDatabase : IDisposable
{
    public static readonly JsonSerializerOptions Json = new() { Converters = { new JsonStringEnumConverter() } };

    private readonly Lock _gate = new();
    private readonly SqliteConnection _connection;
    private readonly FileStream _processLock;

    public ShopDatabase(string folder)
    {
        folder = Path.GetFullPath(folder);
        Directory.CreateDirectory(folder);
        try
        {
            _processLock = new FileStream(Path.Combine(folder, "shop.lock"),
                FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException ex)
        {
            throw new InvalidOperationException(
                $"The data in '{folder}' is already in use. Stop the other running copy of the shop first.", ex);
        }

        _connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(folder, "shop.db"),
            Pooling = false,
        }.ToString());
        _connection.Open();
        Execute("""
            CREATE TABLE IF NOT EXISTS orders(
                id TEXT PRIMARY KEY, created INTEGER NOT NULL, json TEXT NOT NULL,
                emailed INTEGER NOT NULL DEFAULT 0, last_email_attempt INTEGER NOT NULL DEFAULT 0);
            CREATE TABLE IF NOT EXISTS stock_movements(
                id INTEGER PRIMARY KEY, product TEXT NOT NULL, quantity INTEGER NOT NULL, reference TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS runs(
                id TEXT PRIMARY KEY, conversation TEXT NOT NULL, created INTEGER NOT NULL,
                status TEXT NOT NULL, json TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS runs_conversation ON runs(conversation, created);
            CREATE TABLE IF NOT EXISTS restock_proposals(
                id INTEGER PRIMARY KEY, created INTEGER NOT NULL, product TEXT NOT NULL, quantity INTEGER NOT NULL,
                reason TEXT NOT NULL, stock INTEGER NOT NULL, status TEXT NOT NULL);
            """);
    }

    public int Execute(string sql, params (string Name, object Value)[] parameters)
    {
        lock (_gate)
        {
            using var command = Command(sql, parameters);
            return command.ExecuteNonQuery();
        }
    }

    public List<T> Query<T>(string sql, Func<SqliteDataReader, T> read, params (string Name, object Value)[] parameters)
    {
        lock (_gate)
        {
            using var command = Command(sql, parameters);
            using var reader = command.ExecuteReader();
            var rows = new List<T>();
            while (reader.Read()) rows.Add(read(reader));
            return rows;
        }
    }

    /// <summary>Everything done inside is saved together, or not at all.</summary>
    public T InTransaction<T>(Func<T> work)
    {
        lock (_gate) // re-entrant, so work can call Execute and Query
        {
            Execute("BEGIN IMMEDIATE");
            try
            {
                var result = work();
                Execute("COMMIT");
                return result;
            }
            catch
            {
                Execute("ROLLBACK");
                throw;
            }
        }
    }

    public void Dispose()
    {
        _connection.Dispose();
        _processLock.Dispose();
    }

    private SqliteCommand Command(string sql, (string Name, object Value)[] parameters)
    {
        var command = _connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        return command;
    }
}
