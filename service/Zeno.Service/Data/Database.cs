using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Zeno.Service.Protocol;

namespace Zeno.Service.Data;

public static class AppPaths
{
    /// <summary>%LOCALAPPDATA%\Zeno (pode ser sobrescrito por ZENO_DATA_DIR, útil em testes).</summary>
    public static string DataDir()
    {
        var overrideDir = Environment.GetEnvironmentVariable("ZENO_DATA_DIR");
        var dir = !string.IsNullOrWhiteSpace(overrideDir)
            ? overrideDir
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Zeno");
        Directory.CreateDirectory(dir);
        return dir;
    }
}

/// <summary>Amostra agregada (média de 10 s) gravada no histórico.</summary>
public sealed record HistorySample(DateTime TimeUtc, double? CpuTemp, double? GpuTemp, double? CpuLoad, double? GpuLoad, double? RamLoad);

/// <summary>
/// SQLite (zeno.db): histórico de sensores, sessões de jogo e pequenos valores de estado.
/// Cada operação abre sua própria conexão (o pool do Microsoft.Data.Sqlite torna isso barato) — seguro entre threads.
/// </summary>
public sealed class Database
{
    public static readonly string[] Metrics = { "cpuTemp", "gpuTemp", "cpuLoad", "gpuLoad", "ramLoad" };

    private readonly string _connString;

    public Database(string path)
    {
        _connString = new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadWriteCreate }.ToString();
        using var c = Open();
        Exec(c, "PRAGMA journal_mode=WAL;");
        Exec(c, @"CREATE TABLE IF NOT EXISTS samples (
                    t INTEGER NOT NULL,           -- unix ms UTC
                    cpuTemp REAL, gpuTemp REAL, cpuLoad REAL, gpuLoad REAL, ramLoad REAL);
                  CREATE INDEX IF NOT EXISTS ix_samples_t ON samples(t);
                  CREATE TABLE IF NOT EXISTS game_sessions (
                    id TEXT PRIMARY KEY, process TEXT NOT NULL, startedAt INTEGER NOT NULL, endedAt INTEGER NOT NULL,
                    json TEXT NOT NULL);
                  CREATE INDEX IF NOT EXISTS ix_sessions_started ON game_sessions(startedAt);
                  CREATE TABLE IF NOT EXISTS kv (k TEXT PRIMARY KEY, v TEXT NOT NULL);");
    }

    private SqliteConnection Open()
    {
        var c = new SqliteConnection(_connString);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "PRAGMA busy_timeout=5000;";
        cmd.ExecuteNonQuery();
        return c;
    }

    private static void Exec(SqliteConnection c, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static long Ms(DateTime utc) => new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)).ToUnixTimeMilliseconds();

    private static DateTime FromMs(long ms) => DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime;

    private static object Db(double? v) => v.HasValue ? v.Value : DBNull.Value;

    public void InsertSample(HistorySample s)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "INSERT INTO samples(t,cpuTemp,gpuTemp,cpuLoad,gpuLoad,ramLoad) VALUES ($t,$a,$b,$c,$d,$e)";
        cmd.Parameters.AddWithValue("$t", Ms(s.TimeUtc));
        cmd.Parameters.AddWithValue("$a", Db(s.CpuTemp));
        cmd.Parameters.AddWithValue("$b", Db(s.GpuTemp));
        cmd.Parameters.AddWithValue("$c", Db(s.CpuLoad));
        cmd.Parameters.AddWithValue("$d", Db(s.GpuLoad));
        cmd.Parameters.AddWithValue("$e", Db(s.RamLoad));
        cmd.ExecuteNonQuery();
    }

    public int PurgeSamples(TimeSpan retention)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "DELETE FROM samples WHERE t < $t";
        cmd.Parameters.AddWithValue("$t", Ms(DateTime.UtcNow - retention));
        return cmd.ExecuteNonQuery();
    }

    /// <summary>Série de uma métrica em [now-hours, now], agregada por média em no máximo <paramref name="maxPoints"/> baldes.</summary>
    public List<HistoryPoint> History(string metric, int hours, int maxPoints = 600)
    {
        if (!Metrics.Contains(metric))
            throw new ServiceException("invalid_params", "Métrica inválida. Use cpuTemp, gpuTemp, cpuLoad, gpuLoad ou ramLoad.");
        var end = DateTime.UtcNow;
        var start = end.AddHours(-hours);
        long startMs = Ms(start);
        long spanMs = Ms(end) - startMs;
        long bucketMs = Math.Max(10_000, (long)Math.Ceiling(spanMs / (double)maxPoints));

        using var c = Open();
        using var cmd = c.CreateCommand();
        // metric vem de uma lista fixa (validada acima) — seguro interpolar o nome da coluna.
        cmd.CommandText = $@"SELECT (t - $s) / $b AS bucket, AVG({metric}) AS v, MIN(t) AS t0
                             FROM samples WHERE t >= $s AND {metric} IS NOT NULL
                             GROUP BY bucket ORDER BY bucket";
        cmd.Parameters.AddWithValue("$s", startMs);
        cmd.Parameters.AddWithValue("$b", bucketMs);
        var list = new List<HistoryPoint>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            long bucket = r.GetInt64(0);
            double v = r.GetDouble(1);
            var t = FromMs(startMs + bucket * bucketMs + bucketMs / 2);
            if (t > end) t = end;
            list.Add(new HistoryPoint(Iso.Utc(t), Math.Round(v, 1)));
        }
        return list;
    }

    /// <summary>Máximos de temperatura registrados numa janela (para enriquecer explicações de crash).</summary>
    public (double? MaxCpu, double? MaxGpu, int Count) MaxTemps(DateTime fromUtc, DateTime toUtc)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT MAX(cpuTemp), MAX(gpuTemp), COUNT(*) FROM samples WHERE t >= $a AND t <= $b";
        cmd.Parameters.AddWithValue("$a", Ms(fromUtc));
        cmd.Parameters.AddWithValue("$b", Ms(toUtc));
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return (null, null, 0);
        return (r.IsDBNull(0) ? null : r.GetDouble(0), r.IsDBNull(1) ? null : r.GetDouble(1), r.GetInt32(2));
    }

    public void SaveSession(GameSession s)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        using (var cmd = c.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "INSERT OR REPLACE INTO game_sessions(id,process,startedAt,endedAt,json) VALUES ($id,$p,$s,$e,$j)";
            cmd.Parameters.AddWithValue("$id", s.Id);
            cmd.Parameters.AddWithValue("$p", s.Process);
            cmd.Parameters.AddWithValue("$s", Ms(DateTime.Parse(s.StartedAt, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal)));
            cmd.Parameters.AddWithValue("$e", Ms(DateTime.Parse(s.EndedAt, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal)));
            cmd.Parameters.AddWithValue("$j", JsonSerializer.Serialize(s, Json.Options));
            cmd.ExecuteNonQuery();
        }
        using (var cmd = c.CreateCommand())
        {
            // Mantém só as 200 sessões mais recentes no disco (o método retorna no máx. 50).
            cmd.Transaction = tx;
            cmd.CommandText = "DELETE FROM game_sessions WHERE id NOT IN (SELECT id FROM game_sessions ORDER BY startedAt DESC LIMIT 200)";
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public List<GameSession> Sessions(int limit = 50)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT json FROM game_sessions ORDER BY startedAt DESC LIMIT $l";
        cmd.Parameters.AddWithValue("$l", limit);
        var list = new List<GameSession>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var s = JsonSerializer.Deserialize<GameSession>(r.GetString(0), Json.Options);
            if (s != null) list.Add(s);
        }
        return list;
    }

    public string? GetValue(string key)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT v FROM kv WHERE k = $k";
        cmd.Parameters.AddWithValue("$k", key);
        return cmd.ExecuteScalar() as string;
    }

    public void SetValue(string key, string value)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "INSERT OR REPLACE INTO kv(k,v) VALUES ($k,$v)";
        cmd.Parameters.AddWithValue("$k", key);
        cmd.Parameters.AddWithValue("$v", value);
        cmd.ExecuteNonQuery();
    }

    public void DeleteValue(string key)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "DELETE FROM kv WHERE k = $k";
        cmd.Parameters.AddWithValue("$k", key);
        cmd.ExecuteNonQuery();
    }
}
