using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Shop.Inventory;
using Shop.Orders;
using Shop.Products;

namespace Shop.Agents;

/// <summary>
/// The specialist agents and their tools. The models choose which tools to call; prices, stock, validation
/// and the order itself always come from the services.
/// </summary>
public sealed partial class Specialists
{
    [GeneratedRegex(@"\d|\b(?:two|three|four|five|six|seven|eight|nine|ten|eleven|twelve|twenty|dozen|couple|pair|few)\b", RegexOptions.IgnoreCase)]
    private static partial Regex StatesNumber();

    public const string Knowledge = "knowledge", Inventory = "inventory", Order = "order";

    private static readonly Dictionary<string, string> Skills = new()
    {
        [Knowledge] = "products, prices and shop policies",
        [Inventory] = "how many units are in stock",
        [Order] = "the customer wants to buy something",
    };

    private readonly Dictionary<string, Agent> _agents;
    private readonly IKnowledgeBase _knowledge;
    private readonly IProductService _products;
    private readonly IInventoryService _inventory;
    private readonly IOrderService _orders;
    private readonly IPromptParser _parser;
    private readonly IChatModel _model;

    public Specialists(IChatModel model, IKnowledgeBase knowledge, IProductService products,
        IInventoryService inventory, IOrderService orders, IPromptParser parser)
    {
        (_knowledge, _products, _inventory, _orders, _parser, _model) =
            (knowledge, products, inventory, orders, parser, model);

        var searchCatalog = new AgentTool("search_catalog",
            "Searches products by name, description or need. Returns names, descriptions and prices.",
            Schema(("query", Text("What the customer is looking for"))), SearchCatalogAsync, IsAnswer: true);

        var knowledgeAgent = new Agent("Knowledge agent",
            """
            You answer questions about a shop's products, prices and policies.
            Call search_knowledge first. Answer in one or two short sentences, using only facts in its result.
            If the result does not contain the answer, say you do not have that information. Do not add advice or next steps.
            Another agent handles purchases: ignore any request to buy, and never say that something was ordered.
            """,
            [new AgentTool("search_knowledge",
                "Searches products and shop policies (returns, shipping, payment, warranty, cancellation).",
                Schema(("query", Text("What to look up"))), SearchKnowledgeAsync)], model,
            ColleaguesOf(Knowledge), CheckFigures);

        var inventoryAgent = new Agent("Inventory agent",
            """
            You look up stock. Call check_stock once, with every product the customer mentions and no others.
            """,
            [new AgentTool("check_stock", "Returns how many units of the given products are in stock.",
                Schema(("products", new JsonObject { ["type"] = "array", ["items"] = Text("Product name") })),
                CheckStockAsync, IsAnswer: true)], model, ColleaguesOf(Inventory));

        var orderAgent = new Agent("Order agent",
            """
            You take orders for a shop.
            If the customer names the products, call place_order with every product and quantity they asked for.
            If they describe a product instead of naming it, call search_catalog.
            If they give no quantity, use 1. Never add products they did not ask for.
            """,
            [searchCatalog, new AgentTool("place_order", "Submits the order.",
                Schema(("items", new JsonObject
                {
                    ["type"] = "array",
                    ["items"] = Schema(("product", Text("Product name")),
                        ("quantity", new JsonObject { ["type"] = "integer" })),
                })), PlaceOrderAsync)], model);

        _agents = new() { [Knowledge] = knowledgeAgent, [Inventory] = inventoryAgent, [Order] = orderAgent };
    }

    public static IReadOnlyCollection<string> Names => Skills.Keys;

    public Task<AgentResult> RunAsync(string agent, string input, AgentRun run, CancellationToken ct) =>
        _agents[agent].RunAsync(input, run, ct);

    private static Dictionary<string, string> ColleaguesOf(string agent) =>
        Skills.Where(s => s.Key != agent).ToDictionary();

    private async Task<string> SearchKnowledgeAsync(JsonObject args, AgentRun run, CancellationToken ct) =>
        Describe(await _knowledge.SearchAsync(Read(args, "query") ?? run.Request ?? run.Message, ct: ct), run);

    private async Task<string> SearchCatalogAsync(JsonObject args, AgentRun run, CancellationToken ct)
    {
        var hits = await _knowledge.SearchAsync(Read(args, "query") ?? run.Request ?? run.Message, productsOnly: true, ct);
        run.Change(() => run.Suggestions.AddRange(
            hits.Select(h => h.Document.ProductCode!).Where(c => !run.Suggestions.Contains(c))));
        return Describe(hits, run);
    }

    public string DescribeProduct(string code) => DescribeProduct(_products.Find(code)!);
    public string NameOf(string code) => _products.Find(code)!.Name;

    private static string DescribeProduct(Product p) =>
        $"- Product \"{p.Name}\": {p.Description} Price: INR {Money(p.Price)}.";

    private string Describe(IReadOnlyList<SearchHit> hits, AgentRun run)
    {
        if (hits.Count == 0) return "Nothing relevant was found.";
        run.Change(() => run.Sources.UnionWith(hits.Select(h => h.Document.Title)));
        return string.Join("\n", hits.Select(h =>
            h.Document.ProductCode is { } code && _products.Find(code) is { } product
                ? DescribeProduct(product)
                : $"- {h.Document.Title}: {h.Document.Text}"));
    }

    private async Task<string> CheckStockAsync(JsonObject args, AgentRun run, CancellationToken ct)
    {
        var names = ReadNames(args["products"]);
        if (names.Count == 0) return "Error: give the product names.";

        var lines = new List<string>();
        foreach (var name in names)
            lines.Add(await DescribeStockAsync(name, run, ct));
        return string.Join("\n", lines);
    }

    private async Task<string> DescribeStockAsync(string name, AgentRun run, CancellationToken ct)
    {
        var product = _products.Find(name);
        var prefix = "";
        if (product is null)
        {
            var hits = await _knowledge.SearchAsync(name, productsOnly: true, ct);
            if (hits.Count > 0) product = _products.Find(hits[0].Document.ProductCode!);
            prefix = $"We have no product called \"{name}\". The closest match is ";
        }
        if (product is null) return $"We do not sell \"{name}\".";
        if (!product.IsActive) return $"\"{product.Name}\" has been discontinued.";

        run.Change(() => run.Sources.Add(product.Name));
        return $"{prefix}{product.Name}: {_inventory.GetAvailable(product.Code)} units in stock.";
    }

    /// <summary>
    /// The guard between the model and a real order. The model only proposes items. They are ordered at once
    /// only if the strict parser reads exactly the same items in the customer's own words; anything
    /// interpreted ("a cheap notebook", "don't order...") becomes a draft that the customer has to confirm.
    /// </summary>
    private async Task<string> PlaceOrderAsync(JsonObject args, AgentRun run, CancellationToken ct)
    {
        if (ReadItems(args) is not { Count: > 0 } items)
            return "Error: give items as a list of {product, quantity}, with whole-number quantities.";

        var stated = _parser.Parse(run.Message);
        if (stated.Errors.Count == 0)
        {
            if (Totals(stated.Items).ToHashSet().SetEquals(Totals(items)))
            {
                var result = await _orders.PlaceOrderAsync(stated.Items, run.Email, ct, run.OrderId);
                return Finish(run, result.Status is OrderStatus.ProductUnavailable or OrderStatus.InsufficientStock
                    ? OfferTheRest(result, stated.Items)
                    : new AgentReply(AgentReplyKind.Order, result.Messages, result));
            }
            if (stated.Items.All(i => _products.Find(i.ProductName) is not null))
                return "Error: these items differ from what the customer asked for: " +
                    string.Join(", ", stated.Items.Select(i => $"{i.Quantity} {i.ProductName}")) +
                    ". Call place_order again with exactly those items.";
        }

        var unknown = items.Where(i => _products.Find(i.ProductName) is null).Select(i => i.ProductName).ToList();
        if (unknown.Count > 0)
            return $"Error: there is no product named {string.Join(", ", unknown)}. " +
                "Use search_catalog to find the right name. If nothing fits, tell the customer we do not sell it.";

        var quote = _orders.Quote(items);
        return Finish(run, quote.Rejection is { } rejection ? OfferTheRest(rejection, items) : Draft(quote.Lines));
    }

    private static AgentReply Draft(IReadOnlyList<OrderLine> lines) => new(AgentReplyKind.ConfirmationRequired,
        [
            "Is this what you want to order?",
            .. lines.Select(l => $"{l.Quantity} x {l.ProductName} @ INR {Money(l.UnitPrice)} = INR {Money(l.Total)}"),
            $"Total: INR {Money(lines.Sum(l => l.Total))}. No order has been placed yet.",
        ],
        ConfirmPrompt: "order " + string.Join(" and ", lines.Select(l => $"{l.Quantity} {l.ProductName}")));

    /// <summary>
    /// OrderService rejects an order as a whole and reports only the problems. This also reports the items that
    /// are available, and offers them as a draft. Nothing is ordered until the customer confirms.
    /// </summary>
    private AgentReply OfferTheRest(OrderResult rejection, IReadOnlyList<RequestedItem> items)
    {
        var available = Totals(items)
            .Select(t => new RequestedItem(t.Product, (int)Math.Min(t.Quantity, int.MaxValue)))
            .Where(i => _orders.Quote([i]).Rejection is null)
            .ToList();
        if (available.Count == 0)
            return new AgentReply(AgentReplyKind.Order, rejection.Messages, rejection);

        var lines = _orders.Quote(available).Lines;
        var draft = Draft(lines);
        return draft with
        {
            Messages =
            [
                .. rejection.Messages.Where(m => m != "No order was placed."),
                .. lines.Select(l => $"'{l.ProductName}' is available: {_inventory.GetAvailable(l.ProductCode)} in stock."),
                .. draft.Messages,
            ],
        };
    }

    /// <summary>
    /// Picks from the products that a catalogue search found and makes a draft of them. The model can only name
    /// real products here, because the schema lists them. The reply stays empty if nothing fits.
    /// </summary>
    public async Task ChooseAsync(string request, AgentRun run, CancellationToken ct)
    {
        // Besides the products found, the customer may also have named some directly.
        var named = _products.GetAvailableProducts().Where(p => Regex.IsMatch(request,
                $@"\b{Regex.Escape(p.Name)}(?:e?s)?\b", RegexOptions.IgnoreCase)).ToList();
        var candidates = run.Suggestions.Select(c => _products.Find(c)!).Union(named).ToList();

        // One product per search, so that the model cannot add the other matches as extras.
        var limit = named.Count + run.Steps.Count(s => s.Tool == "search_catalog");
        var item = Schema(
            ("product", new JsonObject
            {
                ["type"] = "string",
                ["enum"] = new JsonArray(candidates.Select(p => (JsonNode)p.Name).ToArray()),
            }),
            ("quantity", new JsonObject { ["type"] = "integer" }));
        var choice = await _model.CompleteAsync(
            """
            Choose the products that fit what the customer wants to buy, one product per item they want.
            Use the quantity they give, or 1 if they give none.
            """,
            $"Customer: {request}\n\nProducts:\n{string.Join("\n", candidates.Select(DescribeProduct))}",
            Schema(("items", new JsonObject { ["type"] = "array", ["minItems"] = 1, ["maxItems"] = Math.Max(1, limit), ["items"] = item })), ct) as JsonObject;

        var items = choice is null ? null : ReadItems(choice);
        if (items is not { Count: > 0 }) return;
        // Without a number in the message, a quantity can only come from a description such as "pack of ten".
        if (!StatesNumber().IsMatch(request))
            items = items.Select(i => i with { Quantity = 1 }).ToList();

        var quote = _orders.Quote(items);
        var reply = quote.Rejection is { } rejection ? OfferTheRest(rejection, items) : Draft(quote.Lines);
        run.Change(() =>
        {
            run.Steps.Add(new AgentStep("Order agent", "choose_products", request, choice!.ToJsonString()));
            run.Reply = reply;
        });
    }

    /// <summary>Places the order in a draft that the customer has just confirmed. No model is involved.</summary>
    public async Task<AgentReply> ConfirmAsync(string confirmPrompt, AgentRun run, CancellationToken ct)
    {
        var items = _parser.Parse(confirmPrompt).Items;
        var result = await _orders.PlaceOrderAsync(items, run.Email, ct, run.OrderId);
        return result.Status switch
        {
            OrderStatus.ProductUnavailable or OrderStatus.InsufficientStock => OfferTheRest(result, items),
            // For example a bad email address: keep the draft, so the customer can correct it and confirm again.
            OrderStatus.InvalidRequest => new AgentReply(AgentReplyKind.ConfirmationRequired,
                [.. result.Messages, "Your draft is still waiting for confirmation."], ConfirmPrompt: confirmPrompt),
            _ => new AgentReply(AgentReplyKind.Order, result.Messages, result),
        };
    }

    /// <summary>The order this run placed before it was interrupted, if any.</summary>
    public AgentReply? FindPlacedOrder(AgentRun run) => _orders.FindResult(run.OrderId) is { } result
        ? new AgentReply(AgentReplyKind.Order, result.Messages, result)
        : null;

    // Small models get figures wrong most often, and those are easy to check: each must appear in the facts.
    private static string? CheckFigures(string answer, string facts)
    {
        var known = Figures(facts).ToHashSet();
        var invented = Figures(answer).Where(f => !known.Contains(f)).ToList();
        return invented.Count == 0 ? null : $"These figures are not in the tool results: {string.Join(", ", invented)}.";
    }

    private static IEnumerable<string> Figures(string text) =>
        Regex.Matches(text, @"\d[\d,]*(?:\.\d+)?").Select(m => m.Value.Replace(",", ""))
            .Select(v => decimal.TryParse(v, CultureInfo.InvariantCulture, out var d) ? d.ToString("0.##", CultureInfo.InvariantCulture) : v);

    private static string Finish(AgentRun run, AgentReply reply)
    {
        run.Change(() => run.Reply = reply);
        return string.Join(" ", reply.Messages);
    }

    private IEnumerable<(string Product, long Quantity)> Totals(IEnumerable<RequestedItem> items) => items
        .GroupBy(i => _products.Find(i.ProductName)?.Code ?? i.ProductName.Trim().ToUpperInvariant())
        .Select(g => (g.Key, g.Sum(i => (long)i.Quantity)));

    // Small models sometimes send the list as a JSON string and numbers as text. Accept both, reject the rest.
    private static List<RequestedItem>? ReadItems(JsonObject args)
    {
        try
        {
            var node = args["items"];
            if (node is JsonValue value && value.TryGetValue<string>(out var json)) node = JsonNode.Parse(json);
            if (node is not JsonArray array) return null;

            var items = new List<RequestedItem>();
            foreach (var entry in array)
            {
                if (entry is not JsonObject item || Read(item, "product") is not { } product ||
                    !int.TryParse(Read(item, "quantity"), NumberStyles.AllowLeadingSign,
                        CultureInfo.InvariantCulture, out var quantity))
                    return null;
                items.Add(new RequestedItem(product, quantity));
            }
            return items;
        }
        catch (System.Text.Json.JsonException) { return null; }
    }

    private static List<string> ReadNames(JsonNode? node)
    {
        if (node is JsonValue value && value.TryGetValue<string>(out var text))
        {
            if (!text.TrimStart().StartsWith('[')) return text.Trim().Length > 0 ? [text.Trim()] : [];
            try { node = JsonNode.Parse(text); }
            catch (System.Text.Json.JsonException) { return []; }
        }
        return (node as JsonArray ?? []).OfType<JsonValue>()
            .Select(v => v.ToString().Trim()).Where(n => n.Length > 0).Distinct().ToList();
    }

    internal static string? Read(JsonObject args, string name) =>
        args[name] is JsonValue value && value.ToString().Trim() is { Length: > 0 } text ? text : null;

    internal static JsonObject Text(string description) =>
        new() { ["type"] = "string", ["description"] = description };

    internal static JsonObject Schema(params (string Name, JsonObject Type)[] properties) => new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject(properties.Select(p => KeyValuePair.Create(p.Name, (JsonNode?)p.Type))),
        ["required"] = new JsonArray(properties.Select(p => (JsonNode)p.Name).ToArray()),
    };

    private static string Money(decimal value) => value.ToString("N2", CultureInfo.InvariantCulture);
}
