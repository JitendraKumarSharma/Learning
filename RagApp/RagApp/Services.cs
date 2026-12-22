using System.Data.Common;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Npgsql;
using NpgsqlTypes;
using Pgvector;
using Pgvector.Npgsql;
using UglyToad.PdfPig;

public record AppSettings(string BaseUrl, string ApiKey, string EmbeddingModel, string ChatModel);
public record Hit(long Id, string Source, string Label, string Text, float Score);

// ---------- Storage (PostgreSQL + pgvector) ----------
public class Db
{
    public NpgsqlDataSource DataSource { get; }
    readonly HashSet<int> indexedDims = new();
    readonly object indexLock = new();

    public Db(IConfiguration config)
    {
        var cs = config.GetConnectionString("Postgres")
                 ?? throw new InvalidOperationException("Missing ConnectionStrings:Postgres in appsettings.json.");

        EnsureDatabase(cs);

        // The extension must exist before the data source loads the 'vector' type.
        using (var boot = new NpgsqlConnection(cs))
        {
            boot.Open();
            Exec(boot, "CREATE EXTENSION IF NOT EXISTS vector");
        }

        var b = new NpgsqlDataSourceBuilder(cs);
        b.UseVector();
        DataSource = b.Build();

        using var c = Open();
        Exec(c, @"
            CREATE TABLE IF NOT EXISTS settings(key TEXT PRIMARY KEY, value TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS sources(
                id BIGSERIAL PRIMARY KEY, name TEXT NOT NULL, type TEXT NOT NULL, detail TEXT NOT NULL,
                created TIMESTAMPTZ NOT NULL DEFAULT now());
            -- Dimension is not fixed: different embedding models produce different sizes.
            -- 'dims' restricts search to vectors from a compatible model and enables per-dimension HNSW indexes.
            CREATE TABLE IF NOT EXISTS chunks(
                id BIGSERIAL PRIMARY KEY,
                source_id BIGINT NOT NULL REFERENCES sources(id) ON DELETE CASCADE,
                label TEXT NOT NULL, text TEXT NOT NULL,
                dims INT NOT NULL, embedding vector NOT NULL);
            CREATE INDEX IF NOT EXISTS chunks_source_idx ON chunks(source_id);");

        var dims = new List<int>();
        using (var cmd = new NpgsqlCommand("SELECT DISTINCT dims FROM chunks", c))
        using (var r = cmd.ExecuteReader())
            while (r.Read()) dims.Add(r.GetInt32(0));
        foreach (var d in dims) EnsureVectorIndex(c, d);
    }

    // Create the target database (e.g. 'ragapp') on first run, via the server's default 'postgres' database.
    static void EnsureDatabase(string cs)
    {
        var target = new NpgsqlConnectionStringBuilder(cs);
        var dbName = target.Database;
        if (string.IsNullOrEmpty(dbName)) return;
        using var c = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(cs) { Database = "postgres", Pooling = false }.ToString());
        c.Open();
        using var check = new NpgsqlCommand("SELECT 1 FROM pg_database WHERE datname=@n", c);
        check.Parameters.AddWithValue("n", dbName);
        if (check.ExecuteScalar() is null)
            Exec(c, $"CREATE DATABASE \"{dbName.Replace("\"", "\"\"")}\"");
    }

    public NpgsqlConnection Open() => DataSource.OpenConnection();

    // HNSW needs a fixed dimension, so build a partial expression index per dimension in use.
    // Queries use the same expression (embedding::vector(N)) and predicate (dims = N) to hit it.
    public void EnsureVectorIndex(NpgsqlConnection c, int dims)
    {
        if (dims is <= 0 or > 2000) return; // HNSW on 'vector' supports up to 2000 dims; larger falls back to exact scan
        lock (indexLock)
        {
            if (indexedDims.Contains(dims)) return;
            Exec(c, $"CREATE INDEX IF NOT EXISTS chunks_embedding_{dims}_hnsw ON chunks " +
                    $"USING hnsw ((embedding::vector({dims})) vector_cosine_ops) WHERE dims = {dims}");
            indexedDims.Add(dims);
        }
    }

    public static void Exec(NpgsqlConnection c, string sql, params (string, object?)[] ps)
    {
        using var cmd = new NpgsqlCommand(sql, c);
        foreach (var (k, v) in ps) cmd.Parameters.AddWithValue(k, v ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    public string? Get(string key)
    {
        using var cmd = DataSource.CreateCommand("SELECT value FROM settings WHERE key=@k");
        cmd.Parameters.AddWithValue("k", key);
        return cmd.ExecuteScalar() as string;
    }

    public void Set(string key, string value)
    {
        using var c = Open();
        Exec(c, "INSERT INTO settings(key,value) VALUES(@k,@v) ON CONFLICT(key) DO UPDATE SET value=EXCLUDED.value",
            ("k", key), ("v", value));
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
    readonly TimeSpan timeout;

    public LlmClient(Db db, IHttpClientFactory f, IConfiguration config)
    {
        this.db = db;
        // Local models on CPU (e.g. an 8B model in Ollama) can take minutes per answer.
        timeout = TimeSpan.FromMinutes(config.GetValue("Llm:TimeoutMinutes", 15.0));
        http = f.CreateClient();
        http.Timeout = Timeout.InfiniteTimeSpan; // enforced per request below, so the error can be explained
    }

    async Task<JsonDocument> PostAsync(string path, object body, CancellationToken ct)
    {
        var s = db.GetSettings();
        using var req = new HttpRequestMessage(HttpMethod.Post, s.BaseUrl.TrimEnd('/') + path)
        {
            Content = JsonContent.Create(body)
        };
        if (!string.IsNullOrWhiteSpace(s.ApiKey))
            req.Headers.Authorization = new("Bearer", s.ApiKey);

        // Cancel when the timeout elapses OR the caller (e.g. the browser request) is aborted,
        // so a slow local model stops working instead of computing an answer nobody will read.
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        HttpResponseMessage resp;
        string txt;
        try
        {
            resp = await http.SendAsync(req, cts.Token);
            txt = await resp.Content.ReadAsStringAsync(cts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            var model = path.Contains("embeddings") ? s.EmbeddingModel : s.ChatModel;
            throw new TimeoutException(
                $"The model '{model}' at {s.BaseUrl} did not answer within {timeout.TotalMinutes:0.#} minutes. " +
                "On a CPU-only machine, choose a smaller model in Settings (e.g. llama3.2:3b), ask with fewer " +
                "passages (Top K), or raise Llm:TimeoutMinutes in appsettings.json.");
        }
        using var _ = resp;
        if (!resp.IsSuccessStatusCode)
            throw new Exception($"LLM API error {(int)resp.StatusCode}: {txt}");
        return JsonDocument.Parse(txt);
    }

    public async Task<List<float[]>> EmbedAsync(IReadOnlyList<string> inputs, CancellationToken ct = default)
    {
        var model = db.GetSettings().EmbeddingModel;
        var result = new List<float[]>();
        for (int i = 0; i < inputs.Count; i += 64)
        {
            var batch = inputs.Skip(i).Take(64).ToArray();
            using var doc = await PostAsync("/embeddings", new { model, input = batch }, ct);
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

    public async Task<string> ChatAsync(string system, string user, CancellationToken ct = default)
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
        }, ct);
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

        await using var conn = await db.DataSource.OpenConnectionAsync();
        db.EnsureVectorIndex(conn, vectors[0].Length);
        await using var tx = await conn.BeginTransactionAsync();
        long sid;
        await using (var cmd = new NpgsqlCommand(
            "INSERT INTO sources(name,type,detail) VALUES(@n,@t,@d) RETURNING id", conn, tx))
        {
            cmd.Parameters.AddWithValue("n", name);
            cmd.Parameters.AddWithValue("t", type);
            cmd.Parameters.AddWithValue("d", detail);
            sid = (long)(await cmd.ExecuteScalarAsync())!;
        }

        // Binary COPY is much faster than row-by-row INSERTs for large documents.
        await using (var w = await conn.BeginBinaryImportAsync(
            "COPY chunks(source_id,label,text,dims,embedding) FROM STDIN (FORMAT BINARY)"))
        {
            for (int i = 0; i < chunks.Count; i++)
            {
                await w.StartRowAsync();
                await w.WriteAsync(sid, NpgsqlDbType.Bigint);
                await w.WriteAsync(chunks[i].label, NpgsqlDbType.Text);
                await w.WriteAsync(chunks[i].text, NpgsqlDbType.Text);
                await w.WriteAsync(vectors[i].Length, NpgsqlDbType.Integer);
                await w.WriteAsync(new Vector(vectors[i]));
            }
            await w.CompleteAsync();
        }
        await tx.CommitAsync();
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
        if (provider == "postgres")
            conn = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(connStr)
                { Options = "-c default_transaction_read_only=on" }.ToString());
        else if (provider == "sqlserver") conn = new SqlConnection(connStr);
        else throw new ArgumentException($"Unsupported provider '{provider}'. Use 'postgres' or 'sqlserver'.");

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

    public async Task<List<Hit>> SearchAsync(string question, int k, CancellationToken ct = default)
    {
        var qv = (await llm.EmbedAsync(new[] { question }, ct))[0];
        var dims = qv.Length; // an int from our own code, safe to inline into SQL
        // <=> is cosine distance; score = 1 - distance (= dot product, since vectors are normalized).
        // Only chunks with the same dimension (i.e. a compatible embedding model) are searched,
        // and the expression/predicate match the per-dimension HNSW index.
        await using var cmd = db.DataSource.CreateCommand($@"
            SELECT c.id, s.name, c.label, c.text, 1 - (c.embedding::vector({dims}) <=> @q) AS score
            FROM chunks c JOIN sources s ON s.id = c.source_id
            WHERE c.dims = {dims}
            ORDER BY c.embedding::vector({dims}) <=> @q
            LIMIT @k");
        cmd.Parameters.AddWithValue("q", new Vector(qv));
        cmd.Parameters.AddWithValue("k", k);
        await using var r = await cmd.ExecuteReaderAsync();
        var res = new List<Hit>();
        while (await r.ReadAsync())
            res.Add(new Hit(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), (float)r.GetDouble(4)));
        return res;
    }
}