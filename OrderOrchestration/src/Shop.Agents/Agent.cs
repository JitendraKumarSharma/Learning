using System.Diagnostics;
using System.Text.Json.Nodes;

namespace Shop.Agents;

/// <param name="IsAnswer">The result goes to the customer word for word, so a model cannot change its figures.</param>
public sealed record AgentTool(
    string Name,
    string Description,
    JsonObject Parameters,
    Func<JsonObject, AgentRun, CancellationToken, Task<string>> Invoke,
    bool IsAnswer = false)
{
    public JsonObject ToSchema() => new()
    {
        ["type"] = "function",
        ["function"] = new JsonObject
        {
            ["name"] = Name,
            ["description"] = Description,
            ["parameters"] = Parameters.DeepClone(),
        },
    };
}

/// <param name="HandOverTo">Set when the agent passed the work to a colleague instead of answering.</param>
public sealed record AgentResult(string? Answer, string? HandOverTo = null);

/// <summary>
/// The agent loop: the model picks a tool, sees the result, and decides again until it can answer.
/// Nothing here fixes the order of steps.
/// </summary>
/// <param name="colleagues">Agents this one may hand its work to, each with what it does.</param>
/// <param name="review">Checks an answer against the tool results. Returns what is wrong, or null.</param>
public sealed class Agent(
    string name,
    string instructions,
    IReadOnlyList<AgentTool> tools,
    IChatModel model,
    IReadOnlyDictionary<string, string>? colleagues = null,
    Func<string, string, string?>? review = null)
{
    private const int MaxTurns = 6;
    private const string HandOver = "hand_over";

    /// <summary>The answer is null if the agent did not reach one based on its tools.</summary>
    public async Task<AgentResult> RunAsync(string input, AgentRun run, CancellationToken ct)
    {
        var messages = new JsonArray(Message("system", instructions), Message("user", input));
        var schemas = new JsonArray(tools.Select(t => (JsonNode)t.ToSchema()).ToArray());
        if (colleagues is { Count: > 0 }) schemas.Add(HandOverSchema(colleagues));

        var made = new HashSet<string>();
        var evidence = new List<string>();
        var reminded = false;
        var reviewed = false;

        for (var turn = 0; turn < MaxTurns; turn++)
        {
            var reply = await model.ChatAsync(messages, schemas, ct);
            messages.Add(reply.RawMessage.DeepClone());

            if (reply.ToolCalls.Count == 0)
            {
                // An answer without any tool call is a guess, so it is not accepted.
                if (made.Count == 0 || reply.Text.Length == 0)
                {
                    if (reminded) return new AgentResult(null);
                    reminded = true;
                    messages.Add(Message("user", "Do not answer from memory. Call one of your tools first."));
                    continue;
                }

                var facts = string.Join("\n", evidence);
                if (review?.Invoke(reply.Text, $"{input}\n{facts}") is not { } problem)
                    return new AgentResult(reply.Text);

                run.Change(() => run.Steps.Add(new AgentStep(name, "self_check", reply.Text, problem)));
                // One chance to correct it. After that the facts themselves are the safest answer.
                if (reviewed) return new AgentResult(evidence.LastOrDefault());
                reviewed = true;
                messages.Add(Message("user", $"{problem} Correct your answer, using only the tool results."));
                continue;
            }

            var answers = new List<string>();
            foreach (var call in reply.ToolCalls)
            {
                if (call.Name == HandOver && call.Arguments["agent"]?.ToString() is { } colleague &&
                    colleagues?.ContainsKey(colleague) == true)
                {
                    run.Change(() => run.Steps.Add(new AgentStep(name, HandOver, colleague, "Handed over.")));
                    return new AgentResult(null, colleague);
                }

                var output = await InvokeAsync(call, made, run, ct);
                if (run.Reply is not null) return new AgentResult(null);

                if (!output.StartsWith("Error", StringComparison.Ordinal))
                {
                    evidence.Add(output);
                    if (tools.Any(t => t.Name == call.Name && t.IsAnswer)) answers.Add(output);
                }
                var result = Message("tool", output);
                result["tool_name"] = call.Name;
                messages.Add(result);
            }
            if (answers.Count > 0) return new AgentResult(string.Join("\n", answers));
        }
        return new AgentResult(null);
    }

    private async Task<string> InvokeAsync(ToolCall call, HashSet<string> made, AgentRun run, CancellationToken ct)
    {
        var input = call.Arguments.ToJsonString();
        var clock = Stopwatch.StartNew();
        string output;
        if (tools.FirstOrDefault(t => t.Name == call.Name) is not { } tool)
            output = $"Error: there is no tool '{call.Name}'. Use one of: {string.Join(", ", tools.Select(t => t.Name))}.";
        else if (!made.Add(call.Name + input))
            output = "Error: you already made this call. Use its earlier result and answer now.";
        else
            output = await tool.Invoke(call.Arguments, run, ct);

        run.Change(() => run.Steps.Add(new AgentStep(name, call.Name, input, output, clock.ElapsedMilliseconds)));
        return output;
    }

    private static JsonNode HandOverSchema(IReadOnlyDictionary<string, string> colleagues) => new AgentTool(HandOver,
        "Only if this work is not yours: passes it to a colleague. " +
            string.Join("; ", colleagues.Select(c => $"{c.Key}: {c.Value}")) + ".",
        new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["agent"] = new JsonObject
                {
                    ["type"] = "string",
                    ["enum"] = new JsonArray(colleagues.Keys.Select(k => (JsonNode)k).ToArray()),
                },
            },
            ["required"] = new JsonArray("agent"),
        },
        (_, _, _) => Task.FromResult("")).ToSchema();

    private static JsonObject Message(string role, string content) => new() { ["role"] = role, ["content"] = content };
}
