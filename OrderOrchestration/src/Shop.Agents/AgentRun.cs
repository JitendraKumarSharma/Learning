using System.Text.Json;
using Shop.Orders;
using Shop.Storage;

namespace Shop.Agents;

public enum AgentReplyKind { Answer, ConfirmationRequired, Order, Unavailable }

/// <param name="ConfirmPrompt">For ConfirmationRequired: the exact order that "yes" will place.</param>
public sealed record AgentReply(
    AgentReplyKind Kind,
    IReadOnlyList<string> Messages,
    OrderResult? Order = null,
    string? ConfirmPrompt = null);

/// <summary>One tool call, kept so people can see what the agents decided and why.</summary>
public sealed record AgentStep(string Agent, string Tool, string Input, string Output, long Milliseconds = 0);

public enum WorkStatus { Pending, Running, Done, HandedOver }

/// <summary>One piece of the plan, given to one agent.</summary>
public sealed class PlanStep
{
    public required string Agent { get; init; }
    public required string Task { get; init; }

    /// <summary>The agent that passed this on, if it was not planned by the supervisor.</summary>
    public string? From { get; init; }
    public WorkStatus Status { get; set; }
    public string? Answer { get; set; }
}

public enum RunStatus { Queued, Running, Completed, Failed }

/// <summary>
/// Everything known about one customer message. It is saved after every step, so a run that was cut off
/// by a crash or restart continues from there.
/// </summary>
public sealed class AgentRun
{
    private readonly Lock _gate = new(); // agents work in parallel

    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string ConversationId { get; init; } = Guid.NewGuid().ToString("N");
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
    public required string Message { get; init; }

    /// <summary>Comes from the caller, never from a model.</summary>
    public string? Email { get; init; }

    /// <summary>The message with references such as "it" filled in from the conversation.</summary>
    public string? Request { get; set; }

    public RunStatus Status { get; set; }
    public int Attempts { get; set; }
    public List<PlanStep>? Plan { get; set; }
    public List<AgentStep> Steps { get; init; } = [];
    public HashSet<string> Sources { get; init; } = [];

    /// <summary>Codes of products the order agent found while looking for something to order, best match first.</summary>
    public List<string> Suggestions { get; init; } = [];
    public AgentReply? Reply { get; set; }

    /// <summary>Derived from the run, so repeating the run cannot create a second order.</summary>
    public string OrderId => OrderService.NewOrderId(Guid.Parse(Id));

    /// <summary>Called after every change worth saving.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public Action<AgentRun>? Save { get; set; }

    public void Change(Action change)
    {
        lock (_gate)
        {
            change();
            Save?.Invoke(this);
        }
    }

    public string ToJson()
    {
        lock (_gate) return JsonSerializer.Serialize(this, ShopDatabase.Json);
    }
}

/// <summary>Saved runs are also the conversation memory: a conversation is the list of its runs.</summary>
public interface IRunStore
{
    void Save(AgentRun run);
    AgentRun? Get(string id);
    IReadOnlyList<AgentRun> GetUnfinished();

    /// <summary>The latest finished runs, oldest first.</summary>
    IReadOnlyList<AgentRun> GetConversation(string conversationId, int count);
}

public sealed class SqliteRunStore(ShopDatabase db) : IRunStore
{
    public void Save(AgentRun run) => db.Execute("""
        INSERT INTO runs(id, conversation, created, status, json) VALUES($id, $c, $t, $s, $j)
        ON CONFLICT(id) DO UPDATE SET status = excluded.status, json = excluded.json
        """,
        ("$id", run.Id), ("$c", run.ConversationId), ("$t", run.CreatedAt.ToUnixTimeMilliseconds()),
        ("$s", run.Status.ToString()), ("$j", run.ToJson()));

    public AgentRun? Get(string id) => Read("WHERE id = $id", ("$id", id)).FirstOrDefault();

    public IReadOnlyList<AgentRun> GetUnfinished() => Read("WHERE status IN ('Queued', 'Running') ORDER BY created");

    public IReadOnlyList<AgentRun> GetConversation(string conversationId, int count)
    {
        var runs = Read("WHERE conversation = $c AND status IN ('Completed', 'Failed') ORDER BY created DESC LIMIT $n",
            ("$c", conversationId), ("$n", count));
        runs.Reverse();
        return runs;
    }

    private List<AgentRun> Read(string filter, params (string, object)[] parameters) =>
        db.Query($"SELECT json FROM runs {filter}",
            r => JsonSerializer.Deserialize<AgentRun>(r.GetString(0), ShopDatabase.Json)!, parameters);
}
