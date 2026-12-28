using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Shop.Agents;

public sealed class AgentOptions
{
    /// <summary>Orders, stock changes, conversations and unfinished work are kept here.</summary>
    public string DataFolder { get; set; } = "shop-data";
    public int MaxParallelAgents { get; set; } = 2;

    /// <summary>How often the restock agent looks at the stock. 0 turns it off.</summary>
    public int RestockCheckSeconds { get; set; } = 60;
    public int LowStockThreshold { get; set; } = 2;
}

public interface IShopAssistant
{
    /// <summary>Works on the run until run.Reply is set. Continues where it stopped if the run was interrupted.</summary>
    Task ExecuteAsync(AgentRun run, CancellationToken ct = default);
}

/// <summary>
/// The supervisor. It understands the message in the light of the conversation, has the model plan the work,
/// and runs the plan: agents that only read work in parallel, and an order waits for what they found.
/// </summary>
public sealed partial class ShopAssistant(
    IChatModel model, Specialists specialists, IRunStore runs, AgentOptions options) : IShopAssistant
{
    private const int MaxPlanSteps = 6;
    private const int RememberedTurns = 3;

    private const string PlanInstructions = """
        You plan work for a shop's agents. Split the customer's message into steps, one per separate request.
        Agents:
        - knowledge: questions about products, prices, returns, shipping, payment, warranty
        - inventory: questions about how many units are in stock
        - order: the customer wants to buy, order or get something, by name or by description
        Use the fewest steps. Never add a step the customer did not ask for. Copy names and numbers exactly.
        If the customer asks for nothing, or says not to order, return no steps.
        Examples:
        "can I pay by card?" -> {"steps":[{"agent":"knowledge","task":"can I pay by card?"}]}
        "are lamps in stock and how long is delivery?" -> {"steps":[{"agent":"inventory","task":"are lamps in stock"},{"agent":"knowledge","task":"how long is delivery"}]}
        "get me 2 lamps and 1 chair" -> {"steps":[{"agent":"order","task":"get me 2 lamps and 1 chair"}]}
        "I need something to sit on" -> {"steps":[{"agent":"order","task":"I need something to sit on"}]}
        "please do not order lamps" -> {"steps":[]}
        "hello" -> {"steps":[]}
        """;

    private const string RewriteInstructions = """
        Rewrite the customer's last message so that it can be understood without the conversation.
        Replace words such as "it", "that" or "instead" with the product and quantity they refer to.
        Keep every number in the last message. Do not answer the message. A question stays a question.
        Examples:
        Customer: order 1 lamp. Last message: make it 3 instead -> {"message":"order 3 lamps"}
        Customer: I need something to sit on. Shop: 1 x chair. Last message: make it 4 -> {"message":"order 4 chairs"}
        Customer: how much is the lamp? Last message: is it in stock? -> {"message":"is the lamp in stock?"}
        Customer: how much is the lamp? Last message: I will take it -> {"message":"order 1 lamp"}
        """;

    // Words that point back at the conversation. Other messages are not rewritten, so they cannot be distorted.
    [GeneratedRegex(@"\b(?:it|its|that|this|these|those|them|they|one more|another|more|same|instead|again|also|make|what about|how about|the (?:first|second|last|other|cheaper) one)\b", RegexOptions.IgnoreCase)]
    private static partial Regex RefersBack();

    [GeneratedRegex(@"^(?:yes|yep|yeah|y|ok|okay|sure|confirm(?:ed)?|go ahead|place (?:it|the order))(?:[ ,]+(?:please|confirm|go ahead|thanks|place (?:it|the order)))*[.! ]*$", RegexOptions.IgnoreCase)]
    private static partial Regex Yes();

    [GeneratedRegex(@"^(?:no|nope|n|cancel|stop|forget it|never mind)(?:[ ,]+(?:thanks|thank you|please|cancel|cancel it|it))*[.! ]*$", RegexOptions.IgnoreCase)]
    private static partial Regex No();

    // Only OrderService can say that something was ordered, so a model's sentence claiming it is dropped.
    [GeneratedRegex(@"\b(?:you(?:'ve| have)? ordered|(?:i|we)(?:'ve| have)? (?:ordered|placed)|order (?:is|was|has been|is now) (?:placed|confirmed|created|complete))\b", RegexOptions.IgnoreCase)]
    private static partial Regex OrderClaim();

    public async Task ExecuteAsync(AgentRun run, CancellationToken ct = default)
    {
        if (run.Reply is not null) return; // cut off after the work was done

        // The run may have been cut off right after the order was saved.
        if ((specialists.FindPlacedOrder(run) ?? await AnswerDraftAsync(run, ct)) is { } known)
        {
            run.Change(() => run.Reply = known);
            return;
        }

        if (run.Request is null)
        {
            var request = await UnderstandAsync(run, ct);
            run.Change(() => run.Request = request);
        }
        if (run.Plan is null)
        {
            var plan = await PlanAsync(run.Request!, ct);
            run.Change(() => run.Plan = plan);
        }

        await CarryOutAsync(run, ct);
        run.Change(() => run.Reply = Compose(run));
    }

    /// <summary>"Yes" and "no" to a waiting draft are handled without a model, so they cannot be misread.</summary>
    private async Task<AgentReply?> AnswerDraftAsync(AgentRun run, CancellationToken ct)
    {
        var yes = Yes().IsMatch(run.Message);
        if (!yes && !No().IsMatch(run.Message)) return null;

        // Only the latest reply counts: "yes" after another question must not place an old draft.
        var draft = runs.GetConversation(run.ConversationId, 1).LastOrDefault()?.Reply?.ConfirmPrompt;
        if (draft is null) return Answer("There is no order waiting for your confirmation.");
        return yes
            ? await specialists.ConfirmAsync(draft, run, ct)
            : Answer("The draft has been cancelled. No order was placed.");
    }

    private async Task<string> UnderstandAsync(AgentRun run, CancellationToken ct)
    {
        if (!RefersBack().IsMatch(run.Message)) return run.Message;
        var history = runs.GetConversation(run.ConversationId, RememberedTurns);
        if (history.Count == 0) return run.Message;

        var conversation = string.Join("\n", history.Select(h =>
            $"Customer: {h.Request ?? h.Message}\nShop: {Shorten(string.Join(" ", h.Reply!.Messages))}"));
        var reply = await model.CompleteAsync(RewriteInstructions,
            $"Conversation:\n{conversation}\n\nLast message: {run.Message}",
            Specialists.Schema(("message", Specialists.Text("The rewritten message"))), ct);

        var rewritten = (reply as JsonObject)?["message"]?.ToString().Trim();
        // A rewrite may only use what was said, and must keep the customer's own numbers.
        var usable = !string.IsNullOrEmpty(rewritten) && rewritten.Length <= 500 &&
            Numbers(rewritten).IsSubsetOf(Numbers(conversation).Union(Numbers(run.Message))) &&
            Numbers(run.Message).IsSubsetOf(Numbers(rewritten));
        return usable ? rewritten! : run.Message;
    }

    private async Task<List<PlanStep>> PlanAsync(string request, CancellationToken ct)
    {
        var step = Specialists.Schema(
            ("agent", new JsonObject
            {
                ["type"] = "string",
                ["enum"] = new JsonArray(Specialists.Names.Select(n => (JsonNode)n).ToArray()),
            }),
            ("task", Specialists.Text("What to do")));
        var reply = await model.CompleteAsync(PlanInstructions, request, Specialists.Schema(
            ("steps", new JsonObject { ["type"] = "array", ["maxItems"] = 4, ["items"] = step })), ct);

        var steps = ((reply as JsonObject)?["steps"] as JsonArray ?? []).OfType<JsonObject>()
            .Select(s => (Agent: Specialists.Read(s, "agent"), Task: Specialists.Read(s, "task")))
            .Where(s => s.Task is not null && Specialists.Names.Contains(s.Agent))
            .Distinct().ToList();

        // One order per message: the order agent reads the whole request and collects every item itself.
        var plan = steps.Where(s => s.Agent != Specialists.Order)
            .Select(s => new PlanStep { Agent = s.Agent!, Task = steps.Count == 1 ? request : s.Task! }).ToList();
        if (steps.Any(s => s.Agent == Specialists.Order))
            plan.Add(new PlanStep { Agent = Specialists.Order, Task = request });
        return plan;
    }

    private async Task CarryOutAsync(AgentRun run, CancellationToken ct)
    {
        // Steps that were running when the app stopped start again. Reading twice does no harm,
        // and an order cannot be placed twice because its number belongs to the run.
        run.Change(() => run.Plan!.Where(s => s.Status == WorkStatus.Running).ToList()
            .ForEach(s => s.Status = WorkStatus.Pending));

        while (run.Reply is null)
        {
            var pending = run.Plan!.Where(s => s.Status == WorkStatus.Pending).ToList();
            var readers = pending.Where(s => s.Agent != Specialists.Order).ToList();
            var batch = readers.Count > 0 ? readers : pending.Take(1).ToList();
            if (batch.Count == 0) return;

            await Parallel.ForEachAsync(batch,
                new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, options.MaxParallelAgents), CancellationToken = ct },
                async (step, token) => await WorkAsync(step, run, token));
        }
    }

    private async Task WorkAsync(PlanStep step, AgentRun run, CancellationToken ct)
    {
        run.Change(() => step.Status = WorkStatus.Running);

        var input = step.Task;
        if (step.Agent == Specialists.Order)
        {
            var found = run.Plan!.Select(s => s.Answer).OfType<string>().ToList();
            if (found.Count > 0) input += $"\n\nAlready found by other agents:\n{string.Join("\n", found)}";
        }
        var result = await specialists.RunAsync(step.Agent, input, run, ct);
        if (step.Agent == Specialists.Order && run.Reply is null && run.Suggestions.Count > 0)
            await specialists.ChooseAsync(step.Task, run, ct);

        run.Change(() =>
        {
            // After a catalogue search the products found are shown instead of the order agent's own description.
            step.Answer = step.Agent == Specialists.Order && run.Suggestions.Count > 0 ? null : result.Answer;
            step.Status = result.HandOverTo is null ? WorkStatus.Done : WorkStatus.HandedOver;

            // An agent that already has this work does not get it again, so agents cannot pass it in circles.
            if (result.HandOverTo is { } colleague && run.Plan!.Count < MaxPlanSteps &&
                !run.Plan.Any(s => s.Agent == colleague && (s.Task == step.Task || colleague == Specialists.Order)))
                run.Plan.Add(new PlanStep { Agent = colleague, Task = step.Task, From = step.Agent });
        });
    }

    /// <summary>
    /// The agents' answers are used as they are: they are based on tool results, and having the model
    /// merge them costs time and lets it add things.
    /// </summary>
    private AgentReply Compose(AgentRun run)
    {
        var messages = run.Plan!.Select(s => s.Answer).OfType<string>()
            .Select(RemoveOrderClaims).Where(m => m.Length > 0).Distinct().ToList();

        if (run.Reply is { } outcome)
            return outcome with { Messages = [.. messages, .. outcome.Messages] };

        // The order agent looked for products but did not choose one: show what it found, not its summary.
        if (run.Suggestions.Count > 0)
        {
            messages.Add("These products may fit:\n" + string.Join("\n", run.Suggestions.Select(specialists.DescribeProduct)));
            messages.Add($"To order, give the name and quantity, for example: order 1 {specialists.NameOf(run.Suggestions[0])}");
        }
        if (messages.Count == 0)
            messages.Add("I can help with products, stock, shop policies and orders.");
        if (run.Plan!.Count == 0 || run.Plan.Any(s => s.Agent == Specialists.Order))
            messages.Add("No order was placed.");
        return new AgentReply(AgentReplyKind.Answer, messages);
    }

    private static HashSet<string> Numbers(string text) =>
        Regex.Matches(text, @"\d+").Select(m => m.Value).ToHashSet();

    private static AgentReply Answer(string text) => new(AgentReplyKind.Answer, [text]);

    private static string Shorten(string text) => text.Length <= 400 ? text : text[..400];

    private static string RemoveOrderClaims(string answer) => string.Concat(
        Regex.Split(answer, @"(?<=[.!?]\s+)").Where(sentence => !OrderClaim().IsMatch(sentence))).Trim();
}
