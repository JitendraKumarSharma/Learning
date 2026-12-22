using System.Data.Common;
using System.Net;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using UglyToad.PdfPig;

public record AppSettings(string BaseUrl, string ApiKey, string EmbeddingModel, string ChatModel);
public record Hit(long Id, string Source, string Label, string Text, float Score);

// ---------- Storage (SQLite file: rag.db) ----------
public class Db
{
    const string Cs = "Data Source=rag.db";

    public Db()
    {
        using var c = Open();
        Exec(c, @"
            CREATE TABLE IF NOT EXISTS settings(key TEXT PRIMARY KEY, value TEXT);
            CREATE TABLE IF NOT EXISTS sources(id INTEGER PRIMARY KEY AUTOINCREMENT, name TEXT, type TEXT, detail TEXT, created TEXT);
            CREATE TABLE IF NOT EXISTS chunks(id INTEGER PRIMARY KEY AUTOINCREMENT, source_id INTEGER, label TEXT, text TEXT, embedding BLOB);");
    }

    public SqliteConnection Open()
    {
        var c = new SqliteConnection(Cs);
        c.Open();
        return c;
    }

    public static void Exec(SqliteConnection c, string sql, params (string, object?)[] ps)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (k, v) in ps) cmd.Parameters.AddWithValue(k, v ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    public string? Get(string key)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT value FROM settings WHERE key=$k";
        cmd.Parameters.AddWithValue("$k", key);
        return cmd.ExecuteScalar() as string;
    }

    public void Set(string key, string value)
    {
        using var c = Open();
        Exec(c, "INSERT INTO settings(key,value) VALUES($k,$v) ON CONFLICT(key) DO UPDATE SET value=$v",
            ("$k", key), ("$v", value));
    }

    public AppSettings GetSettings() => new(
        Get("BaseUrl") ?? "https://api.openai.com/v1",
        Get("ApiKey") ?? "",
        Get("EmbeddingModel") ?? "text-embedding-3-small",
        Get("ChatModel") ?? "gpt-4o-mini");
}

// ---------- LLM client (any OpenAI-compatible API: OpenAI, Ollama, LM Studio, Azure-compatible...) ----------
public class LlmClient
{
    readonly Db db;
    readonly HttpClient http;

    public LlmClient(Db db, IHttpClientFactory f)
    {
        this.db = db;
        http = f.CreateClient();
        http.Timeout = TimeSpan.FromMinutes(5);
    }

    async Task<JsonDocument> PostAsync(string path, object body)
    {
        var s = db.GetSettings();
        using var req = new HttpRequestMessage(HttpMethod.Post, s.BaseUrl.TrimEnd('/') + path)
        {
            Content = JsonContent.Create(body)
        };
        if (!string.IsNullOrWhiteSpace(s.ApiKey))
            req.Headers.Authorization = new("Bearer", s.ApiKey);
        using var resp = await http.SendAsync(req);
        var txt = await resp.Content.ReadAsStringAsync();
        if (!resp.IsSuccessStatusCode)
            throw new Exception($"LLM API error {(int)resp.StatusCode}: {txt}");
        return JsonDocument.Parse(txt);
    }

    public async Task<List<float[]>> EmbedAsync(IReadOnlyList<string> inputs)
    {
        var model = db.GetSettings().EmbeddingModel;
        var result = new List<float[]>();
        for (int i = 0; i < inputs.Count; i += 64)
        {
            var batch = inputs.Skip(i).Take(64).ToArray();
            using var doc = await PostAsync("/embeddings", new { model, input = batch });
            foreach (var item in doc.RootElement.GetProperty("data").EnumerateArray())
            {
                var v = item.GetProperty("embedding").EnumerateArray().Select(x => x.GetSingle()).ToArray();
                var norm = MathF.Sqrt(v.Sum(x => x * x));
                if (norm > 0) for (int j = 0; j < v.Length; j++) v[j] /= norm;
                result.Add(v);
            }
        }
        return result;
    }

    public async Task<string> ChatAsync(string system, string user)
    {
        var model = db.GetSettings().ChatModel;
        using var doc = await PostAsync("/chat/completions", new
        {
            model,
            temperature = 0.2,
            messages = new object[]
            {
                new { role = "system", content = system },
                new { role = "user", content = user }
            }
        });
        return doc.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString() ?? "";
    }
}

// ---------- Chunking ----------
public static class Chunker
{
    public static IEnumerable<string> Split(string text, int size = 1000, int overlap = 150)
    {
        text = Regex.Replace(text, @"[ \t]+", " ").Trim();
        int i = 0;
        while (i < text.Length)
        {
            int end = Math.Min(i + size, text.Length);
            if (end < text.Length)
            {
                int sp = text.LastIndexOf(' ', end - 1, Math.Min(200, end - i));
                if (sp > i) end = sp;
            }
            var piece = text[i..end].Trim();
            if (piece.Length > 0) yield return piece;
            if (end >= text.Length) break;
            i = Math.Max(end - overlap, i + 1);
        }
    }
}

// ---------- Ingestion + search ----------
public class Ingestor
{
    readonly Db db;
    readonly LlmClient llm;
    readonly IHttpClientFactory hf;

    public Ingestor(Db db, LlmClient llm, IHttpClientFactory hf)
    {
        this.db = db; this.llm = llm; this.hf = hf;
    }

    // Core: chunk -> embed -> store
    public async Task<int> IngestAsync(string name, string type, string detail, IEnumerable<(string label, string text)> pieces)
    {
        var chunks = new List<(string label, string text)>();
        foreach (var (label, text) in pieces)
            foreach (var c in Chunker.Split(text)) chunks.Add((label, c));
        if (chunks.Count == 0) throw new InvalidOperationException("No text found in this source (scanned PDF? empty query?).");

        var vectors = await llm.EmbedAsync(chunks.Select(c => c.text).ToList());

        using var conn = db.Open();
        using var tx = conn.BeginTransaction();
        long sid;
        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "INSERT INTO sources(name,type,detail,created) VALUES($n,$t,$d,$c); SELECT last_insert_rowid();";
            cmd.Parameters.AddWithValue("$n", name);
            cmd.Parameters.AddWithValue("$t", type);
            cmd.Parameters.AddWithValue("$d", detail);
            cmd.Parameters.AddWithValue("$c", DateTime.UtcNow.ToString("u"));
            sid = (long)cmd.ExecuteScalar()!;
        }
        for (int i = 0; i < chunks.Count; i++)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "INSERT INTO chunks(source_id,label,text,embedding) VALUES($s,$l,$t,$e)";
            cmd.Parameters.AddWithValue("$s", sid);
            cmd.Parameters.AddWithValue("$l", chunks[i].label);
            cmd.Parameters.AddWithValue("$t", chunks[i].text);
            cmd.Parameters.AddWithValue("$e", MemoryMarshal.AsBytes(vectors[i].AsSpan()).ToArray());
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
        return chunks.Count;
    }

    public Task<int> IngestFileAsync(string fileName, Stream stream)
    {
        var ext = Path.GetExtension(fileName).ToLowerInvariant();
        IEnumerable<(string, string)> pieces;
        if (ext == ".pdf")
        {
            var list = new List<(string, string)>();
            using var pdf = PdfDocument.Open(stream);
            foreach (var page in pdf.GetPages())
                list.Add(($"{fileName} p.{page.Number}", page.Text));
            pieces = list;
        }
        else if (ext is ".txt" or ".md" or ".csv" or ".json" or ".log" or ".xml" or ".html" or ".htm")
        {
            using var sr = new StreamReader(stream);
            var text = sr.ReadToEnd();
            if (ext is ".html" or ".htm") text = HtmlToText(text);
            pieces = new[] { (fileName, text) };
        }
        else throw new NotSupportedException($"File type '{ext}' is not supported.");
        return IngestAsync(fileName, "file", ext, pieces);
    }

    public async Task<int> IngestUrlAsync(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != "http" && uri.Scheme != "https"))
            throw new ArgumentException("Enter a full http(s) URL.");
        var http = hf.CreateClient();
        http.DefaultRequestHeaders.UserAgent.ParseAdd("RagApp/1.0");
        var html = await http.GetStringAsync(uri);
        return await IngestAsync(uri.Host + uri.AbsolutePath, "url", url, new[] { (url, HtmlToText(html)) });
    }

    public async Task<int> IngestDatabaseAsync(string name, string provider, string connStr, string query)
    {
        var q = query.Trim().TrimEnd(';').Trim();
        if (!Regex.IsMatch(q, @"^(select|with)\b", RegexOptions.IgnoreCase) || q.Contains(';'))
            throw new ArgumentException("Only a single SELECT query is allowed.");

        DbConnection conn;
        if (provider == "sqlserver") conn = new SqlConnection(connStr);
        else conn = new SqliteConnection(new SqliteConnectionStringBuilder(connStr) { Mode = SqliteOpenMode.ReadOnly }.ToString());

        var pieces = new List<(string, string)>();
        using (conn)
        {
            await conn.OpenAsync();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = q;
            cmd.CommandTimeout = 60;
            using var r = await cmd.ExecuteReaderAsync();
            var cols = Enumerable.Range(0, r.FieldCount).Select(r.GetName).ToArray();
            var sb = new System.Text.StringBuilder();
            int rows = 0, startRow = 1;
            while (await r.ReadAsync() && rows < 20000)
            {
                var line = string.Join("; ", cols.Select((c, i) => $"{c}: {(r.IsDBNull(i) ? "" : r.GetValue(i))}"));
                // Flush BEFORE adding a row that would overflow, so the chunker never cuts a row in half.
                // Small groups (~500 chars) also give each product a sharper embedding.
                if (sb.Length > 0 && sb.Length + line.Length > 500)
                {
                    pieces.Add(($"{name} rows {startRow}-{rows}", sb.ToString()));
                    sb.Clear(); startRow = rows + 1;
                }
                rows++;
                sb.AppendLine(line);
            }
            if (sb.Length > 0) pieces.Add(($"{name} rows {startRow}-{rows}", sb.ToString()));
        }
        return await IngestAsync(name, "database", provider + ": " + q, pieces);
    }

    public static string HtmlToText(string html)
    {
        html = Regex.Replace(html, @"<(script|style)[\s\S]*?</\1>", " ", RegexOptions.IgnoreCase);
        html = Regex.Replace(html, @"<[^>]+>", " ");
        html = WebUtility.HtmlDecode(html);
        return Regex.Replace(html, @"\s+", " ").Trim();
    }

    public async Task<List<Hit>> SearchAsync(string question, int k)
    {
        var qv = (await llm.EmbedAsync(new[] { question }))[0];
        var pq = new PriorityQueue<Hit, float>();
        using var conn = db.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT c.id, s.name, c.label, c.text, c.embedding FROM chunks c JOIN sources s ON s.id=c.source_id";
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var emb = MemoryMarshal.Cast<byte, float>(r.GetFieldValue<byte[]>(4).AsSpan());
            if (emb.Length != qv.Length) continue; // embedded with a different model
            float score = 0;
            for (int i = 0; i < qv.Length; i++) score += qv[i] * emb[i];
            pq.Enqueue(new Hit(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), score), score);
            if (pq.Count > k) pq.Dequeue();
        }
        var res = new List<Hit>();
        while (pq.Count > 0) res.Add(pq.Dequeue());
        res.Reverse();
        return res;
    }
}