using System.Text.Json;
using Microsoft.Data.Sqlite;
using Zeno.Service.Protocol;
using Zeno.Service.Util;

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
        cmd.CommandText = "SELECT COUNT(*) FROM pragma_table_info('actions') WHERE name='sig'";
        if (Convert.ToInt64(cmd.ExecuteScalar()) == 0)
        {
            cmd.CommandText = "ALTER TABLE actions ADD COLUMN sig TEXT";
            cmd.ExecuteNonQuery();
        }
        SignLegacyOnce(c);
    }

    private const string Purpose = "action.undo";

    /// <summary>Assinatura do que o desfazer usa: o processo elevado só desfaz o que ele mesmo gravou.</summary>
    internal static string?[] SignedParts(string id, string action, string? title, string undoJson) => [id, action, title, undoJson];

    /// <summary>
    /// Atualização a partir de versão sem assinatura: o primeiro processo elevado assina os registros existentes,
    /// uma única vez (marca na pasta protegida). Registros sem assinatura criados depois disso são recusados.
    /// </summary>
    private static void SignLegacyOnce(SqliteConnection c)
    {
        if (!Integrity.Available || !Integrity.TryClaimOnce("actions-legacy-signed")) return;
        var rows = new List<(string Id, string Action, string? Title, string Undo)>();
        using (var q = c.CreateCommand())
        {
            q.CommandText = "SELECT id,action,title,undo FROM actions WHERE undo IS NOT NULL AND sig IS NULL";
            using var r = q.ExecuteReader();
            while (r.Read()) rows.Add((r.GetString(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2), r.GetString(3)));
        }
        foreach (var row in rows)
        {
            using var u = c.CreateCommand();
            u.CommandText = "UPDATE actions SET sig=$s WHERE id=$id";
            u.Parameters.AddWithValue("$id", row.Id);
            u.Parameters.AddWithValue("$s", Integrity.Sign(Purpose, SignedParts(row.Id, row.Action, row.Title, row.Undo))!);
            u.ExecuteNonQuery();
        }
        if (rows.Count > 0) Log.Info($"Registros de desfazer de versões anteriores assinados: {rows.Count}.");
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
        cmd.CommandText = "INSERT INTO actions(id,t,origin,action,title,params,result,undoable,undo,sig) VALUES ($id,$t,$o,$a,$ti,$p,NULL,$u,$ud,$sig)";
        var sig = undoJson == null ? null : Integrity.Sign(Purpose, SignedParts(id, action, title, undoJson));
        cmd.Parameters.AddWithValue("$sig", (object?)sig ?? DBNull.Value);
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

    private (string Action, string? Title, bool Undoable, bool Undone, string? Undo, string? Sig)? Row(string id)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT action,title,undoable,undone,undo,sig FROM actions WHERE id=$id";
        cmd.Parameters.AddWithValue("$id", id);
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return null;
        return (r.GetString(0), r.IsDBNull(1) ? null : r.GetString(1), r.GetInt64(2) != 0, r.GetInt64(3) != 0,
            r.IsDBNull(4) ? null : r.GetString(4), r.IsDBNull(5) ? null : r.GetString(5));
    }

    private static bool Authentic(string id, (string Action, string? Title, bool Undoable, bool Undone, string? Undo, string? Sig) row) =>
        row.Undo != null && Integrity.Verify(row.Sig, Purpose, SignedParts(id, row.Action, row.Title, row.Undo));

    /// <summary>Título para a confirmação nativa, só se o registro estiver íntegro (senão o desfazer será recusado).</summary>
    public string? VerifiedTitle(string id) => Row(id) is { } row && Authentic(id, row) ? row.Title ?? row.Action : null;

    /// <summary>Há desfazer registrado para este tipo de ação?</summary>
    public bool HasUndo(string action) => _undo.ContainsKey(action);

    public async Task<object> UndoAsync(string id, string origin, CancellationToken ct)
    {
        await _undoGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var row = Row(id) ?? throw new ServiceException("not_found", "Ação não encontrada no histórico.");
            string action = row.Action, title = row.Title ?? row.Action;
            string? undoJson = row.Undo;
            if (row.Undone) throw new ServiceException("already_undone", "Esta ação já foi desfeita.");
            if (!row.Undoable || undoJson == null || !_undo.TryGetValue(action, out var handler))
                throw new ServiceException("not_undoable", "Esta ação não pode ser desfeita automaticamente.");
            // O desfazer roda como administrador com dados de uma pasta que qualquer programa da conta altera:
            // só vale o que um processo elevado do Zeno assinou.
            if (!Authentic(id, row))
                throw new ServiceException("integrity_failed", Integrity.Available
                    ? "O registro para desfazer esta ação foi alterado fora do Zeno (ou é de uma versão sem proteção) e não será usado. Desfaça pelas configurações do Windows ou com um ponto de restauração."
                    : "Desfazer exige o Zeno com permissão de administrador.");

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
