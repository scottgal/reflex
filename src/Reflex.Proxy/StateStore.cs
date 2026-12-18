using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Data.Sqlite;

// One writer per state directory. The request path never opens a database.
internal sealed class StateStore(string origin, string grouping, string mode, string digest) : IDisposable
{
    private readonly string _scope = Discovery.Digest($"{origin}\n{grouping}");
    private readonly SqliteConnection _db = new();
    private FileStream? _writer;
    private long _lastRequests, _lastRefusals;

    public void Open(Learning policy, bool fresh)
    {
        if (OperatingSystem.IsWindows())
            SQLitePCL.raw.SetProvider(new SQLitePCL.SQLite3Provider_winsqlite3());
        else
        {
            if (OperatingSystem.IsLinux())
                NativeLibrary.SetDllImportResolver(typeof(SQLitePCL.SQLite3Provider_sqlite3).Assembly,
                    (name, _, _) => name == "sqlite3" ? NativeLibrary.Load("libsqlite3.so.0") : IntPtr.Zero);
            SQLitePCL.raw.SetProvider(new SQLitePCL.SQLite3Provider_sqlite3());
        }

        var dir = Environment.GetEnvironmentVariable("REFLEX_STATE_DIR") ?? ".";
        Directory.CreateDirectory(dir);
        var path = Path.GetFullPath(Path.Combine(dir, "reflex.db"));
        _writer = File.Open(path + ".lock", FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
        if (!OperatingSystem.IsWindows() && !File.Exists(path))
            new FileStream(path, new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite }).Dispose();
        _db.ConnectionString = new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString();
        _db.Open();
        using var setup = _db.CreateCommand();
        setup.CommandText = """
            CREATE TABLE IF NOT EXISTS checkpoints (
                scope TEXT, mode TEXT, policy TEXT, snapshot BLOB NOT NULL,
                PRIMARY KEY(scope,mode,policy));
            CREATE TABLE IF NOT EXISTS history (
                scope TEXT, mode TEXT, policy TEXT, hour_utc INTEGER,
                requests INTEGER, refusals INTEGER, trends TEXT,
                PRIMARY KEY(scope,mode,policy,hour_utc));
            """;
        setup.ExecuteNonQuery();
        using var read = Command(fresh ? "DELETE FROM checkpoints" : "SELECT snapshot FROM checkpoints");
        read.CommandText += " WHERE scope=$scope AND mode=$mode AND policy=$policy";
        if (read.ExecuteScalar() is byte[] bytes)
        {
            var saved = JsonSerializer.Deserialize(bytes, StateJson.Default.Checkpoint)
                ?? throw new InvalidDataException("Missing checkpoint.");
            saved.Restore(policy, mode == "learn");
            Console.WriteLine($"Resumed {mode} from {path} ({saved.Routes.Length} route and family records).");
        }
        else Console.WriteLine($"Starting {mode} with new state in {path}.");
    }

    private SqliteCommand Command(string sql)
    {
        var cmd = _db.CreateCommand();
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("$scope", _scope);
        cmd.Parameters.AddWithValue("$mode", mode);
        cmd.Parameters.AddWithValue("$policy", digest);
        return cmd;
    }

    public void Save(Checkpoint snapshot, long requests, long refusals)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(snapshot, StateJson.Default.Checkpoint);
        var trends = Trends(snapshot);
        using var tx = _db.BeginTransaction();
        using var cmd = Command("""
            INSERT OR REPLACE INTO checkpoints VALUES ($scope,$mode,$policy,$snapshot);
            INSERT INTO history VALUES ($scope,$mode,$policy,$hour,$requests,$refusals,$trends)
            ON CONFLICT(scope,mode,policy,hour_utc) DO UPDATE SET
                requests=requests+excluded.requests, refusals=refusals+excluded.refusals, trends=excluded.trends;
            DELETE FROM history WHERE hour_utc <= $hour - 604800;
            """);
        cmd.Transaction = tx;
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        cmd.Parameters.AddWithValue("$hour", now - now % 3600);
        cmd.Parameters.AddWithValue("$snapshot", bytes);
        cmd.Parameters.AddWithValue("$requests", requests - _lastRequests);
        cmd.Parameters.AddWithValue("$refusals", refusals - _lastRefusals);
        cmd.Parameters.AddWithValue("$trends", trends);
        cmd.ExecuteNonQuery();
        tx.Commit();
        _lastRequests = requests;
        _lastRefusals = refusals;
    }

    private static string Trends(Checkpoint snapshot)
    {
        using var stream = new MemoryStream();
        using (var json = new Utf8JsonWriter(stream))
        {
            json.WriteStartArray();
            foreach (var route in snapshot.Routes)
            foreach (var (label, group) in route.Groups)
            {
                if (group.Samples == 0) continue;
                json.WriteStartObject();
                json.WriteString("route", route.Name);
                json.WriteString("group", label);
                json.WriteNumber("bursts", group.Samples);
                if (group.P95 is int peak) json.WriteNumber("p95", peak);
                json.WriteEndObject();
            }
            json.WriteEndArray();
        }
        return System.Text.Encoding.UTF8.GetString(stream.ToArray());
    }

    public void Dispose()
    {
        _db.Dispose();
        _writer?.Dispose();
    }
}
