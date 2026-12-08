using System.Text.Json;
using Microsoft.Data.Sqlite;
using Zeno.Service.Protocol;

namespace Zeno.Service.Data;

public sealed record ActionRecord(string Id, string Time, string Origin, string Action, string? Title, JsonElement? Params, string? Result, bool Undoable, bool Undone);

/// <summary>
/// Log de ações que alteram o sistema (tabela <c>actions</c> no SQLite) e dados para desfazer
/// (gravados ANTES da alteração em %LOCALAPPDATA%\Zeno\undo\&lt;id&gt;.json e na própria linha).
/// Uso: <c>var id = Begin(...)</c> com o estado anterior → altera → <c>Complete(id, result)</c>.
/// </summary>
public sealed class ActionLog
{
    public delegate Task<string> UndoHandler(JsonElement undoData, CancellationToken ct);

    private readonly string _connString;
    private readonly string _undoDir;
    private readonly Dictionary<string, UndoHandler> _undo = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _undoGate = new(1, 1);

    public ActionLog(string dbPath, string dataDir)
    {
        _connString = new SqliteConnectionStringBuilder { DataSource = dbPath, Mode = SqliteOpenMode.ReadWriteCreate }.ToString();
        _undoDir = Path.Combine(dataDir, "undo");
        Directory.CreateDirectory(_undoDir);
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = @"CREATE TABLE IF NOT EXISTS actions (
                              id TEXT PRIMARY KEY, t INTEGER NOT NULL, origin TEXT NOT NULL, action TEXT NOT NULL, title TEXT,
                              params TEXT, result TEXT, undoable INTEGER NOT NULL, undone INTEGER NOT NULL DEFAULT 0, undo TEXT);
                            CREATE INDEX IF NOT EXISTS ix_actions_t ON actions(t);";
        cmd.ExecuteNonQuery();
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

    public void RegisterUndo(string action, UndoHandler handler) => _undo[action] = handler;

    /// <summary>Registra a ação antes de executá-la. <paramref name="undoData"/> null = sem desfazer.</summary>
    public string Begin(string origin, string action, string title, object? @params, object? undoData)
    {
        var id = Guid.NewGuid().ToString("N")[..12];
        string? undoJson = undoData == null ? null : JsonSerializer.Serialize(undoData, undoData.GetType(), Json.Options);
        if (undoJson != null) File.WriteAllText(Path.Combine(_undoDir, id + ".json"), undoJson);
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "INSERT INTO actions(id,t,origin,action,title,params,result,undoable,undo) VALUES ($id,$t,$o,$a,$ti,$p,NULL,$u,$ud)";
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$t", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        cmd.Parameters.AddWithValue("$o", origin == "ai" ? "ai" : "user");
        cmd.Parameters.AddWithValue("$a", action);
        cmd.Parameters.AddWithValue("$ti", title);
        cmd.Parameters.AddWithValue("$p", @params == null ? DBNull.Value : JsonSerializer.Serialize(@params, @params.GetType(), Json.Options));
        cmd.Parameters.AddWithValue("$u", undoJson != null && _undo.ContainsKey(action) ? 1 : 0);
        cmd.Parameters.AddWithValue("$ud", (object?)undoJson ?? DBNull.Value);
        cmd.ExecuteNonQuery();
        return id;
    }

    /// <summary>Grava o resultado. Se a ação falhou sem alterar nada, <paramref name="keepUndo"/>=false tira o desfazer.</summary>
    public void Complete(string id, string result, bool keepUndo = true)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = keepUndo ? "UPDATE actions SET result=$r WHERE id=$id" : "UPDATE actions SET result=$r, undoable=0 WHERE id=$id";
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$r", result);
        cmd.ExecuteNonQuery();
    }

    /// <summary>Executa a ação registrando-a; exceções viram resultado "Falhou: ..." e são relançadas.</summary>
    public async Task<T> RunAsync<T>(string origin, string action, string title, object? @params, object? undoData, Func<Task<T>> body, Func<T, string> describe)
    {
        var id = Begin(origin, action, title, @params, undoData);
        try
        {
            var r = await body().ConfigureAwait(false);
            Complete(id, describe(r));
            return r;
        }
        catch (Exception ex)
        {
            // Pode ter alterado parte do estado: mantém o desfazer disponível.
            Complete(id, "Falhou: " + ex.Message);
            throw;
        }
    }

    public List<ActionRecord> List(int limit = 300)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT id,t,origin,action,title,params,result,undoable,undone FROM actions ORDER BY t DESC LIMIT $l";
        cmd.Parameters.AddWithValue("$l", limit);
        var list = new List<ActionRecord>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            JsonElement? p = null;
            if (!r.IsDBNull(5))
            {
                try
                {
                    p = JsonDocument.Parse(r.GetString(5)).RootElement.Clone();
                }
                catch (JsonException)
                {
                }
            }
            bool undone = r.GetInt64(8) != 0;
            list.Add(new ActionRecord(r.GetString(0), Iso.Utc(DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(1)).UtcDateTime), r.GetString(2),
                r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4), p, r.IsDBNull(6) ? null : r.GetString(6),
                r.GetInt64(7) != 0 && !undone, undone));
        }
        return list;
    }

    public ActionRecord? Find(string id) => List(int.MaxValue).FirstOrDefault(a => a.Id == id);

    /// <summary>Há desfazer registrado para este tipo de ação?</summary>
    public bool HasUndo(string action) => _undo.ContainsKey(action);

    public async Task<object> UndoAsync(string id, string origin, CancellationToken ct)
    {
        await _undoGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            string action, title;
            string? undoJson;
            bool undoable, undone;
            using (var c = Open())
            using (var cmd = c.CreateCommand())
            {
                cmd.CommandText = "SELECT action,title,undoable,undone,undo FROM actions WHERE id=$id";
                cmd.Parameters.AddWithValue("$id", id);
                using var r = cmd.ExecuteReader();
                if (!r.Read()) throw new ServiceException("not_found", "Ação não encontrada no histórico.");
                action = r.GetString(0);
                title = r.IsDBNull(1) ? action : r.GetString(1);
                undoable = r.GetInt64(2) != 0;
                undone = r.GetInt64(3) != 0;
                undoJson = r.IsDBNull(4) ? null : r.GetString(4);
            }
            if (undone) throw new ServiceException("already_undone", "Esta ação já foi desfeita.");
            if (!undoable || undoJson == null || !_undo.TryGetValue(action, out var handler))
                throw new ServiceException("not_undoable", "Esta ação não pode ser desfeita automaticamente.");

            using var doc = JsonDocument.Parse(undoJson);
            string msg;
            try
            {
                msg = await handler(doc.RootElement.Clone(), ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // Falha ao desfazer também fica no histórico (a ação original continua marcada como desfazível).
                var failId = Begin(origin, "undo", "Desfazer (falhou): " + title, new { id }, null);
                Complete(failId, "Falhou: " + ex.Message);
                throw;
            }
            using (var c = Open())
            using (var cmd = c.CreateCommand())
            {
                cmd.CommandText = "UPDATE actions SET undone=1 WHERE id=$id";
                cmd.Parameters.AddWithValue("$id", id);
                cmd.ExecuteNonQuery();
            }
            var logId = Begin(origin, "undo", "Desfazer: " + title, new { id }, null);
            Complete(logId, msg);
            return new { ok = true, message = msg };
        }
        finally
        {
            _undoGate.Release();
        }
    }
}
