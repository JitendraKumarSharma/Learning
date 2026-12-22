using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http.Features;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddSingleton<Db>();
builder.Services.AddHttpClient();
builder.Services.AddSingleton<LlmClient>();
builder.Services.AddSingleton<Ingestor>();
builder.Services.Configure<FormOptions>(o => o.MultipartBodyLengthLimit = 200_000_000);
builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = 200_000_000);

var app = builder.Build();

app.UseExceptionHandler(a => a.Run(async ctx =>
{
    var ex = ctx.Features.Get<IExceptionHandlerFeature>()?.Error;
    ctx.Response.StatusCode = 500;
    await ctx.Response.WriteAsJsonAsync(new { error = ex?.Message ?? "Unknown error" });
}));
app.UseDefaultFiles();
app.UseStaticFiles();

// ----- Settings -----
app.MapGet("/api/settings", (Db db) =>
{
    var s = db.GetSettings();
    return new { s.BaseUrl, s.EmbeddingModel, s.ChatModel, ApiKeySet = s.ApiKey != "" };
});
app.MapPut("/api/settings", (SettingsReq r, Db db) =>
{
    if (!string.IsNullOrWhiteSpace(r.BaseUrl)) db.Set("BaseUrl", r.BaseUrl.Trim());
    if (!string.IsNullOrWhiteSpace(r.EmbeddingModel)) db.Set("EmbeddingModel", r.EmbeddingModel.Trim());
    if (!string.IsNullOrWhiteSpace(r.ChatModel)) db.Set("ChatModel", r.ChatModel.Trim());
    if (!string.IsNullOrWhiteSpace(r.ApiKey)) db.Set("ApiKey", r.ApiKey.Trim());
    return Results.Ok();
});

// ----- Sources -----
app.MapGet("/api/sources", async (Db db) =>
{
    await using var cmd = db.DataSource.CreateCommand(
        @"SELECT s.id, s.name, s.type, s.detail, s.created, COUNT(c.id)
          FROM sources s LEFT JOIN chunks c ON c.source_id=s.id GROUP BY s.id ORDER BY s.id DESC");
    await using var r = await cmd.ExecuteReaderAsync();
    var list = new List<object>();
    while (await r.ReadAsync())
        list.Add(new
        {
            id = r.GetInt64(0), name = r.GetString(1), type = r.GetString(2), detail = r.GetString(3),
            created = r.GetFieldValue<DateTime>(4).ToString("u"), chunks = r.GetInt64(5)
        });
    return list;
});

app.MapDelete("/api/sources/{id:long}", (long id, Db db) =>
{
    using var c = db.Open();
    Db.Exec(c, "DELETE FROM sources WHERE id=@i", ("i", id)); // chunks removed via ON DELETE CASCADE
    return Results.Ok();
});

app.MapPost("/api/sources/file", async (HttpRequest req, Ingestor ing) =>
{
    var form = await req.ReadFormAsync();
    var results = new List<object>();
    foreach (var f in form.Files)
    {
        using var ms = new MemoryStream();
        await f.CopyToAsync(ms);
        ms.Position = 0;
        var n = await ing.IngestFileAsync(f.FileName, ms);
        results.Add(new { file = f.FileName, chunks = n });
    }
    return Results.Ok(results);
});

app.MapPost("/api/sources/url", async (UrlReq r, Ingestor ing) =>
    Results.Ok(new { chunks = await ing.IngestUrlAsync(r.Url) }));

app.MapPost("/api/sources/database", async (DbReq r, Ingestor ing) =>
    Results.Ok(new { chunks = await ing.IngestDatabaseAsync(r.Name, r.Provider, r.ConnectionString, r.Query) }));

// ----- Ask -----
app.MapPost("/api/ask", async (AskReq r, Ingestor ing, LlmClient llm, CancellationToken ct) =>
{
    var hits = await ing.SearchAsync(r.Question, Math.Clamp(r.TopK ?? 5, 1, 20), ct);
    if (hits.Count == 0)
        return Results.Ok(new { answer = "No indexed content yet. Add sources first.", sources = Array.Empty<object>() });

    var context = string.Join("\n\n", hits.Select((h, i) => $"[{i + 1}] ({h.Label})\n{h.Text}"));
    var system = "You answer questions using ONLY the numbered context passages provided. " +
                 "Always reply with a complete sentence that states the answer itself (names, numbers, prices), " +
                 "then add citations like [1] or [2] at the end. Never reply with only a citation. " +
                 "If the answer is not in the context, say you don't know.";
    var answer = await llm.ChatAsync(system, $"Context:\n{context}\n\nQuestion: {r.Question}", ct);
    return Results.Ok(new
    {
        answer,
        sources = hits.Select((h, i) => new { n = i + 1, source = h.Source, label = h.Label, score = h.Score, text = h.Text })
    });
});

app.Run();

record SettingsReq(string? BaseUrl, string? ApiKey, string? EmbeddingModel, string? ChatModel);
record UrlReq(string Url);
record DbReq(string Name, string Provider, string ConnectionString, string Query);
record AskReq(string Question, int? TopK);