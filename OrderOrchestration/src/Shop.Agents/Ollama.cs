using System.Net.Http.Json;
using System.Text.Json.Nodes;

namespace Shop.Agents;

public sealed class OllamaOptions
{
    public string BaseUrl { get; set; } = "http://localhost:11434";
    public string ChatModel { get; set; } = "llama3.2:3b";
    public string EmbeddingModel { get; set; } = "nomic-embed-text";
    public int ContextLength { get; set; } = 4096;

    /// <summary>Limit for one model call. The first call also loads the model, which is slow on a CPU.</summary>
    public int TimeoutSeconds { get; set; } = 300;
}

public sealed record ToolCall(string Name, JsonObject Arguments);
public sealed record ModelReply(string Text, IReadOnlyList<ToolCall> ToolCalls, JsonObject RawMessage);

public interface IChatModel
{
    Task<ModelReply> ChatAsync(JsonArray messages, JsonArray tools, CancellationToken ct = default);

    /// <summary>Returns JSON that follows the schema, or null if the model did not finish it.</summary>
    Task<JsonNode?> CompleteAsync(string instructions, string input, JsonObject schema, CancellationToken ct = default);
}

public interface IEmbedder
{
    Task<IReadOnlyList<float[]>> EmbedAsync(IReadOnlyList<string> texts, CancellationToken ct = default);
}

/// <summary>Ollama is not running, is too slow, or does not have the model.</summary>
public sealed class ModelUnavailableException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Talks to Ollama's native REST API, so no NuGet package is needed.</summary>
public sealed class OllamaClient(HttpClient http, OllamaOptions options) : IChatModel, IEmbedder
{
    public async Task<ModelReply> ChatAsync(JsonArray messages, JsonArray tools, CancellationToken ct = default)
    {
        var reply = await PostAsync("api/chat", ChatBody(messages, "tools", tools), ct);

        var message = reply["message"] as JsonObject
            ?? throw new ModelUnavailableException("Ollama returned a reply without a message.");
        var calls = (message["tool_calls"] as JsonArray ?? [])
            .Select(c => c?["function"])
            .Where(f => f?["name"] is not null)
            .Select(f => new ToolCall(f!["name"]!.ToString(), f["arguments"] as JsonObject ?? []))
            .ToList();
        return new ModelReply(message["content"]?.ToString().Trim() ?? "", calls, message);
    }

    public async Task<JsonNode?> CompleteAsync(
        string instructions, string input, JsonObject schema, CancellationToken ct = default)
    {
        var reply = await PostAsync("api/chat", ChatBody(new JsonArray(
            new JsonObject { ["role"] = "system", ["content"] = instructions },
            new JsonObject { ["role"] = "user", ["content"] = input }), "format", schema), ct);
        try { return JsonNode.Parse(reply["message"]?["content"]?.ToString() ?? ""); }
        catch (System.Text.Json.JsonException) { return null; }
    }

    private JsonObject ChatBody(JsonArray messages, string extraName, JsonNode extra) => new()
    {
        ["model"] = options.ChatModel,
        ["stream"] = false,
        ["keep_alive"] = "30m",
        ["options"] = new JsonObject
        {
            ["temperature"] = 0,
            ["num_ctx"] = options.ContextLength,
            ["num_predict"] = 300, // stops a small model from rambling for minutes
        },
        ["messages"] = messages.DeepClone(),
        [extraName] = extra.DeepClone(),
    };

    public async Task<IReadOnlyList<float[]>> EmbedAsync(IReadOnlyList<string> texts, CancellationToken ct = default)
    {
        var reply = await PostAsync("api/embed", new JsonObject
        {
            ["model"] = options.EmbeddingModel,
            ["keep_alive"] = "30m",
            ["input"] = new JsonArray(texts.Select(t => (JsonNode)t).ToArray()),
        }, ct);

        var vectors = (reply["embeddings"] as JsonArray ?? [])
            .Select(v => v!.AsArray().Select(x => x!.GetValue<float>()).ToArray())
            .ToList();
        return vectors.Count == texts.Count
            ? vectors
            : throw new ModelUnavailableException("Ollama returned an unexpected number of embeddings.");
    }

    private async Task<JsonNode> PostAsync(string path, JsonObject body, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(options.TimeoutSeconds));
        try
        {
            using var response = await http.PostAsJsonAsync(
                $"{options.BaseUrl.TrimEnd('/')}/{path}", body, timeout.Token);
            var text = await response.Content.ReadAsStringAsync(timeout.Token);
            if (!response.IsSuccessStatusCode)
                throw new ModelUnavailableException(
                    $"Ollama returned {(int)response.StatusCode} for model '{body["model"]}': {text}");
            return JsonNode.Parse(text)!;
        }
        catch (HttpRequestException ex)
        {
            throw new ModelUnavailableException($"Cannot reach Ollama at {options.BaseUrl}. Is it running?", ex);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new ModelUnavailableException(
                $"Model '{body["model"]}' did not answer within {options.TimeoutSeconds} seconds.", ex);
        }
    }
}
