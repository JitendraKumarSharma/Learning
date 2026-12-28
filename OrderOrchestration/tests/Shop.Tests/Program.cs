// Dependency-free test runner: dotnet run --project tests/Shop.Tests
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Shop.Agents;
using Shop.Inventory;
using Shop.Notifications;
using Shop.Orders;
using Shop.Products;
using Shop.Storage;

var failures = 0;
void Check(string name, bool ok)
{
    Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {name}");
    if (!ok) failures++;
}

const string Mail = "user@example.com";

(OrderService Service, InventoryService Stock, FakeEmail Email, InMemoryOrderRepository Orders) Create(
    bool mailFails = false, IOrderRepository? repository = null)
{
    var stock = new InventoryService(new InMemoryInventoryRepository());
    var email = new FakeEmail(mailFails);
    var saved = new InMemoryOrderRepository();
    var service = new OrderService(new RuleBasedPromptParser(), new ProductService(new InMemoryProductRepository()),
        stock, repository ?? saved, email, NullLogger<OrderService>.Instance);
    return (service, stock, email, saved);
}

// Success
{
    var t = Create();
    var r = await t.Service.PlaceOrderAsync("I want to order 2 abc and 3 xyz", Mail);
    Check("order is created", r.Status == OrderStatus.Created && r.Order!.Total == 950m);
    Check("stock is reduced", t.Stock.GetAvailable("ABC") == 8 && t.Stock.GetAvailable("XYZ") == 2);
    Check("one email is sent", t.Email.Sent == 1 && r.EmailSent);
}

// Prompt styles
foreach (var prompt in new[]
{
    "order 2 abc", "Please order 2x abc.", "buy abc x 2", "abc with quantity 2",
    "I'd like to buy two units of abc, please", "can you order abc: 2 for me", "2 ABCs",
})
{
    var t = Create();
    var r = await t.Service.PlaceOrderAsync(prompt, Mail);
    Check($"understands \"{prompt}\"", r.Status == OrderStatus.Created && t.Stock.GetAvailable("ABC") == 8);
}

// Rejections: nothing reserved, nothing saved, no email
foreach (var (prompt, expected, text) in new (string, OrderStatus, string)[]
{
    ("order 50 abc", OrderStatus.InsufficientStock, "only 10 available"),
    ("order 2 abc and 9 xyz", OrderStatus.InsufficientStock, "only 5 available"),
    ("order 1 pqr", OrderStatus.InsufficientStock, "out of stock"),
    ("order 2 abc and 1 def", OrderStatus.ProductUnavailable, "'def' is not available"),
    ("order 1 lmn", OrderStatus.ProductUnavailable, "discontinued"),
    ("order 6 abc and 6 abc", OrderStatus.InsufficientStock, "asked for 12"),
    ("order 0 abc", OrderStatus.InvalidRequest, "at least 1"),
    ("order 101 abc", OrderStatus.InvalidRequest, "at most 100"),
    ("order 99999999999 abc", OrderStatus.InvalidRequest, "too large"),
    ("order -2 abc", OrderStatus.InvalidRequest, "couldn't understand"),
    ("order 2.5 abc", OrderStatus.InvalidRequest, "couldn't understand"),
    ("order abc", OrderStatus.InvalidRequest, "with a quantity"),
    ("order 2 abc and xyz", OrderStatus.InvalidRequest, "couldn't understand \"xyz\""),
    ("don't order 2 abc", OrderStatus.InvalidRequest, "couldn't understand"),
    ("", OrderStatus.InvalidRequest, "what you want to order"),
})
{
    var t = Create();
    var r = await t.Service.PlaceOrderAsync(prompt, Mail);
    Check($"rejects \"{prompt}\"",
        r.Status == expected && r.Messages.Any(m => m.Contains(text)) &&
        t.Stock.GetAvailable("ABC") == 10 && t.Orders.GetAll().Count == 0 && t.Email.Sent == 0);
}

{
    var t = Create();
    var r = await t.Service.PlaceOrderAsync("order 1 abc", "not-an-email");
    Check("rejects a bad email", r.Status == OrderStatus.InvalidRequest && t.Stock.GetAvailable("ABC") == 10);
}
{
    var t = Create(mailFails: true);
    var r = await t.Service.PlaceOrderAsync("order 1 abc", Mail);
    Check("mail failure keeps the order",
        r.Status == OrderStatus.Created && !r.EmailSent && t.Orders.GetAll().Count == 1);
}
{
    var t = Create(repository: new BrokenRepository());
    var r = await t.Service.PlaceOrderAsync("order 1 abc", Mail);
    Check("save failure releases stock",
        r.Status == OrderStatus.Failed && t.Stock.GetAvailable("ABC") == 10 && t.Email.Sent == 0);
}
{
    var t = Create();
    var results = await Task.WhenAll(Enumerable.Range(0, 50)
        .Select(_ => Task.Run(() => t.Service.PlaceOrderAsync("order 1 abc", Mail))));
    Check("50 parallel orders never oversell 10 units",
        results.Count(r => r.Status == OrderStatus.Created) == 10 && t.Stock.GetAvailable("ABC") == 0);
}

// Agents, driven by a scripted model
var folders = new List<string>();
string NewFolder()
{
    folders.Add(Path.Combine(Path.GetTempPath(), "shop-tests-" + Guid.NewGuid().ToString("N")));
    return folders[^1];
}

(TestAssistant Assistant, ScriptedModel Model, InventoryService Stock, IOrderRepository Orders, FakeEmail Email)
    CreateAgents(params ModelReply[] script)
{
    var model = new ScriptedModel(script);
    var t = CreateAgentsWith(model);
    return (t.Assistant, model, t.Stock, t.Orders, t.Email);
}

(TestAssistant Assistant, InventoryService Stock, IOrderRepository Orders, FakeEmail Email)
    CreateAgentsWith(IChatModel model, ShopDatabase? db = null)
{
    db ??= new ShopDatabase(NewFolder());
    var repository = new InMemoryProductRepository();
    var products = new ProductService(repository);
    var stock = new InventoryService(new SqliteInventoryRepository(db));
    var orders = new SqliteOrderRepository(db);
    var email = new FakeEmail(false);
    var parser = new RuleBasedPromptParser();
    var knowledge = new KnowledgeBase(new WordEmbedder(),
        KnowledgeBase.LoadDocuments(repository, Path.Combine(AppContext.BaseDirectory, "knowledge")));
    var store = new SqliteRunStore(db);
    var service = new OrderService(parser, products, stock, orders, email, NullLogger<OrderService>.Instance);
    var specialists = new Specialists(model, knowledge, products, stock, service, parser);
    return (new TestAssistant(new ShopAssistant(model, specialists, store, new AgentOptions()), store), stock, orders, email);
}

ModelReply Say(string text) => new(text, [], new JsonObject { ["role"] = "assistant", ["content"] = text });
ModelReply Call(string tool, string args = "{}") =>
    new("", [new ToolCall(tool, JsonNode.Parse(args)!.AsObject())], new JsonObject { ["role"] = "assistant", ["content"] = "" });
ModelReply Place(string items) => Call("place_order", $$"""{"items":{{items}}}""");
ModelReply Plan(params string[] agents) =>
    Say(JsonSerializer.Serialize(new { steps = agents.Select(a => new { agent = a, task = "part for " + a }) }));

{
    var t = CreateAgents(Plan("order"), Place("""[{"product":"abc","quantity":2},{"product":"xyz","quantity":3}]"""));
    var r = await t.Assistant.AskAsync("I want to order 2 abc and 3 xyz", Mail);
    Check("agents place a clear order",
        r.Kind == AgentReplyKind.Order && r.Order!.Status == OrderStatus.Created && r.Order.Order!.Total == 950m &&
        t.Stock.GetAvailable("ABC") == 8 && t.Email.Sent == 1);
}
{
    var t = CreateAgents(Plan("order"), Place("""[{"product":"abc","quantity":2}]"""),
        Place("""[{"product":"abc","quantity":2},{"product":"xyz","quantity":3}]"""));
    var r = await t.Assistant.AskAsync("order 2 abc and 3 xyz", Mail);
    Check("a dropped item is sent back to the agent",
        r.Order?.Status == OrderStatus.Created && r.Order.Order!.Lines.Count == 2 && t.Orders.GetAll().Count == 1);
}
{
    var t = CreateAgents(Plan("order"), Call("place_order", """{"items":"[{\"product\":\"abc\",\"quantity\":\"2\"}]"}"""));
    var r = await t.Assistant.AskAsync("order 2 abc", Mail);
    Check("items sent as a JSON string are accepted", r.Order?.Status == OrderStatus.Created);
}
foreach (var (message, items, confirm) in new[]
{
    ("don't order 2 abc", """[{"product":"abc","quantity":2}]""", "order 2 abc"),
    ("a cordless thing for my computer", """[{"product":"wireless mouse","quantity":1}]""", "order 1 wireless mouse"),
})
{
    var t = CreateAgents(Plan("order"), Place(items));
    var r = await t.Assistant.AskAsync(message, Mail);
    Check($"\"{message}\" needs confirmation",
        r.Kind == AgentReplyKind.ConfirmationRequired && r.ConfirmPrompt == confirm &&
        t.Orders.GetAll().Count == 0 && t.Email.Sent == 0 && t.Stock.GetAvailable("ABC") == 10);
    Check("  and the confirmation text can be ordered",
        new RuleBasedPromptParser().Parse(r.ConfirmPrompt).Errors.Count == 0);
}
{
    var t = CreateAgents(Plan("order"), Place("""[{"product":"laptop","quantity":9}]"""));
    var r = await t.Assistant.AskAsync("nine portable computers for my team", Mail);
    Check("a draft without enough stock is rejected", r.Order?.Status == OrderStatus.InsufficientStock);
}
{
    var t = CreateAgents(Plan("order"), Place("""[{"product":"banana","quantity":1}]"""),
        Say("Your order is placed!"), Say("Your order is placed!"));
    var r = await t.Assistant.AskAsync("get me something yellow", Mail);
    Check("a false claim of an order is corrected",
        r.Kind == AgentReplyKind.Answer && r.Messages.Contains("No order was placed.") && t.Orders.GetAll().Count == 0);
}
{
    var t = CreateAgents(Plan("order"), Place("""[{"product":"abc","quantity":1}]"""));
    var r = await t.Assistant.AskAsync("order 1 abc", "not-an-email");
    Check("agents cannot bypass the email check", r.Order?.Status == OrderStatus.InvalidRequest && t.Orders.GetAll().Count == 0);
}
{
    var t = CreateAgents(Plan("knowledge"), Call("search_knowledge", """{"query":"returned refund"}"""),
        Say("Within 7 days."));
    var r = await t.Assistant.AskAsync("can I send it back?", null);
    Check("a question is answered with its source",
        r.Kind == AgentReplyKind.Answer && r.Sources.Contains("Returns and refunds") && r.Steps.Count == 1 &&
        r.Messages.SequenceEqual(["Within 7 days."]) && r.Steps[0].Output.Contains("7 days"));
}
{
    var t = CreateAgents(Plan("knowledge", "order"), Call("search_knowledge", """{"query":"returned"}"""), Say("Within 7 days. You have ordered it."),
        Place("""[{"product":"abc","quantity":1}]"""));
    var r = await t.Assistant.AskAsync("can I return pens? if so I want abc", Mail);
    Check("a mixed request gets the answer and the draft",
        r.Kind == AgentReplyKind.ConfirmationRequired && r.Messages[0] == "Within 7 days." && t.Orders.GetAll().Count == 0);
}
{
    var t = CreateAgents(Plan("inventory"), Call("check_stock", """{"products":["laptops","xyz"]}"""));
    var r = await t.Assistant.AskAsync("how many laptops and xyz are left?", null);
    Check("stock figures reach the customer word for word",
        r.Messages.SequenceEqual(["laptop: 3 units in stock.\nxyz: 5 units in stock."]));
}
{
    var t = CreateAgents(Plan("order"), Call("search_catalog", """{"query":"abc"}"""), Say("""{"items":[]}"""));
    var r = await t.Assistant.AskAsync("something for my computer", Mail);
    Check("found products are named when none was chosen",
        r.Messages[0].Contains("\"abc\"") && r.Messages[1].EndsWith("order 1 abc") &&
        r.Messages.Contains("No order was placed."));
}
foreach (var message in new[] { "I need one laptop and a product named pqr let me know what is available", "order 1 laptop and 1 pqr" })
{
    var t = CreateAgents(Plan("order"), Place("""[{"product":"laptop","quantity":1},{"product":"pqr","quantity":1}]"""));
    var r = await t.Assistant.AskAsync(message, Mail);
    Check($"available items are offered: \"{message}\"",
        r.Kind == AgentReplyKind.ConfirmationRequired && r.ConfirmPrompt == "order 1 laptop" &&
        r.Messages.Contains("'pqr' is out of stock.") && r.Messages.Contains("'laptop' is available: 3 in stock.") &&
        t.Orders.GetAll().Count == 0 && t.Stock.GetAvailable("LAP") == 3);
}
{
    var t = CreateAgents(Plan("knowledge"), Say("We sell bananas."), Say("We sell bananas."));
    var r = await t.Assistant.AskAsync("what do you sell?", null);
    Check("an answer without any tool call is not used", !r.Messages[0].Contains("bananas"));
}
{
    var t = CreateAgents([Plan("inventory"), .. Enumerable.Range(0, 20).Select(_ => Call("made_up_tool"))]);
    var r = await t.Assistant.AskAsync("hello", null);
    Check("a confused model is stopped", r.Kind == AgentReplyKind.Answer && t.Model.Calls <= 7);
}


// ----- Follow-ups, parallel work, handover, recovery and background agents -----

ModelReply Rewrite(string message) => Say(JsonSerializer.Serialize(new { message }));

{
    var t = CreateAgents(Plan("order"), Place("""[{"product":"laptop","quantity":1}]"""),
        Rewrite("order 2 laptops"), Plan("order"), Place("""[{"product":"laptop","quantity":2}]"""));
    await t.Assistant.AskAsync("a portable computer please", Mail, "c1");
    var second = await t.Assistant.AskAsync("make it 2 instead", Mail, "c1");
    Check("a follow-up is understood from the conversation",
        second.Run.Request == "order 2 laptops" && second.ConfirmPrompt == "order 2 laptop" && t.Orders.GetAll().Count == 0);
    var third = await t.Assistant.AskAsync("Yes, please!", Mail, "c1");
    Check("\"yes\" places the latest draft without a model",
        third.Order?.Status == OrderStatus.Created && t.Stock.GetAvailable("LAP") == 1 && t.Model.Calls == 5);
    var fourth = await t.Assistant.AskAsync("yes", Mail, "c1");
    Check("a second \"yes\" orders nothing", fourth.Kind == AgentReplyKind.Answer && t.Orders.GetAll().Count == 1);
}
{
    var t = CreateAgents(Plan("order"), Place("""[{"product":"laptop","quantity":1}]"""));
    await t.Assistant.AskAsync("a portable computer please", Mail, "c1");
    var other = await t.Assistant.AskAsync("yes", Mail, "c2");
    Check("another conversation cannot confirm the draft", other.Kind == AgentReplyKind.Answer && t.Orders.GetAll().Count == 0);
    var bad = await t.Assistant.AskAsync("yes", "not-an-email", "c1");
    Check("a bad email keeps the draft", bad.ConfirmPrompt == "order 1 laptop" && t.Orders.GetAll().Count == 0);
    await t.Assistant.AskAsync("no thanks", Mail, "c1");
    await t.Assistant.AskAsync("yes", Mail, "c1");
    Check("a cancelled draft cannot be confirmed", t.Orders.GetAll().Count == 0);
}
{
    var t = CreateAgents(Plan("order"), Place("""[{"product":"laptop","quantity":1}]"""),
        Rewrite("order 77 laptops"), Plan());
    await t.Assistant.AskAsync("a portable computer please", Mail, "c1");
    var r = await t.Assistant.AskAsync("make it cheaper", Mail, "c1");
    Check("a rewrite with an invented number is not used", r.Run.Request == "make it cheaper");
}
{
    var t = CreateAgents(Plan("order"), Call("search_catalog", """{"query":"abc"}"""),
        Say("""{"items":[{"product":"abc","quantity":3}]}"""));
    var r = await t.Assistant.AskAsync("three packs of something to write with", Mail);
    Check("a described product becomes a draft with the right quantity",
        r.ConfirmPrompt == "order 3 abc" && t.Orders.GetAll().Count == 0);
}
{
    var t = CreateAgents(Plan("order"), Call("search_catalog", """{"query":"abc"}"""),
        Say("""{"items":[{"product":"abc","quantity":10}]}"""));
    var r = await t.Assistant.AskAsync("something to write with", Mail);
    Check("a quantity nobody asked for becomes 1", r.ConfirmPrompt == "order 1 abc");
}
{
    var t = CreateAgents(Plan());
    var r = await t.Assistant.AskAsync("please don't order anything", Mail);
    Check("an empty plan does nothing and says so", r.Messages.Contains("No order was placed.") && r.Steps.Count == 0);
}
{
    var t = CreateAgents(Plan("inventory"), Call("hand_over", """{"agent":"knowledge"}"""),
        Call("search_knowledge", """{"query":"returned"}"""), Say("Within 7 days."));
    var r = await t.Assistant.AskAsync("can I return pens?", null);
    Check("an agent hands work that is not its own to a colleague",
        r.Messages.SequenceEqual(["Within 7 days."]) && r.Run.Plan![1] is { Agent: "knowledge", From: "inventory" });
}
{
    var t = CreateAgents(Plan("inventory"), Call("hand_over", """{"agent":"knowledge"}"""),
        Call("hand_over", """{"agent":"inventory"}"""));
    var r = await t.Assistant.AskAsync("hmm", null);
    Check("agents cannot pass work in circles", r.Kind == AgentReplyKind.Answer && t.Model.Calls == 3);
}
{
    var t = CreateAgents(Plan("knowledge"), Call("search_knowledge", """{"query":"returned"}"""),
        Say("Within 30 days."), Say("Within 7 days."));
    var r = await t.Assistant.AskAsync("can I return pens?", null);
    Check("a wrong figure is caught and corrected",
        r.Messages.SequenceEqual(["Within 7 days."]) && r.Steps.Any(s => s.Tool == "self_check"));
}
{
    var t = CreateAgents(Plan("knowledge"), Call("search_knowledge", """{"query":"returned"}"""),
        Say("Within 30 days."), Say("Within 60 days."));
    var r = await t.Assistant.AskAsync("can I return pens?", null);
    Check("a figure that stays wrong is replaced by the source text",
        r.Messages[0].Contains("within 7 days") && !r.Messages[0].Contains("60"));
}
{
    var model = new MeetingModel();
    var t = CreateAgentsWith(model);
    var r = await t.Assistant.AskAsync("how many laptops and how many xyz?", null);
    Check("agents that only read work in parallel", model.Met && r.Messages.Count == 2);
}

// Restart: the same data folder is opened again
{
    var folder = NewFolder();
    var run = new AgentRun { Message = "order 2 abc", Email = Mail, ConversationId = "c1" };
    using (var db = new ShopDatabase(folder))
    {
        var t = CreateAgentsWith(new ScriptedModel([Plan("order"), Place("""[{"product":"abc","quantity":2}]""")]), db);
        var saved = "";
        run.Save = r => { if (r.Reply is null) saved = r.ToJson(); }; // the last state before the order was reported
        await t.Assistant.Inner.ExecuteAsync(run);
        run = JsonSerializer.Deserialize<AgentRun>(saved, ShopDatabase.Json)!;
        Check("the run was cut off after its order was saved", run.Reply is null && t.Orders.GetAll().Count == 1);

        var refused = false;
        try { using var second = new ShopDatabase(folder); } catch (InvalidOperationException) { refused = true; }
        Check("a second process cannot use the same data", refused);
    }
    using (var db = new ShopDatabase(folder))
    {
        var t = CreateAgentsWith(new ScriptedModel([]), db);
        Check("orders and stock survive a restart", t.Orders.GetAll().Count == 1 && t.Stock.GetAvailable("ABC") == 8);
        await t.Assistant.Inner.ExecuteAsync(run);
        Check("continuing the run does not order twice",
            run.Reply?.Order?.Status == OrderStatus.Created && t.Orders.GetAll().Count == 1 && t.Stock.GetAvailable("ABC") == 8);
    }
}
{
    using var db = new ShopDatabase(NewFolder());
    var store = new SqliteRunStore(db);
    store.Save(new AgentRun { Message = "recent", Status = RunStatus.Running });
    var old = new AgentRun { Message = "old", Status = RunStatus.Running, CreatedAt = DateTimeOffset.UtcNow.AddHours(-3) };
    var crashing = new AgentRun { Message = "crashing", Status = RunStatus.Running, Attempts = 3 };
    store.Save(old);
    store.Save(crashing);

    var assistant = new RecordingAssistant();
    using var service = new RunService(assistant, store, NullLogger<RunService>.Instance);
    await service.StartAsync(CancellationToken.None);
    var (run, _) = service.Submit("new", Mail, null);
    var done = await service.WaitAsync(run!).WaitAsync(TimeSpan.FromSeconds(10));
    Check("interrupted work continues before new work", assistant.Seen.SequenceEqual(["recent", "new"]) && done.Status == RunStatus.Completed);
    Check("old or repeatedly failing work is closed",
        store.Get(old.Id)!.Status == RunStatus.Failed && store.Get(crashing.Id)!.Status == RunStatus.Failed);

    assistant.Failure = new ModelUnavailableException("Cannot reach Ollama");
    (run, _) = service.Submit("offline", Mail, null);
    done = await service.WaitAsync(run!).WaitAsync(TimeSpan.FromSeconds(10));
    Check("an unavailable model is reported", done.Reply!.Kind == AgentReplyKind.Unavailable && done.Reply.Messages[0].Contains("Ollama"));
    await service.StopAsync(CancellationToken.None);
}
{
    using var db = new ShopDatabase(NewFolder());
    var stock = new InventoryService(new SqliteInventoryRepository(db));
    var restocks = new RestockStore(db, stock);
    var model = new ScriptedModel([Call("get_sales"), Call("propose_restock", """{"quantity":5000,"reason":"x"}"""),
        Call("propose_restock", """{"quantity":"12","reason":"No stock left."}""")]);
    var agent = new RestockAgent(model, new ProductService(new InMemoryProductRepository()), stock,
        new SqliteOrderRepository(db), restocks, new SqliteRunStore(db), new AgentOptions());

    var low = agent.FindLowStock();
    Check("low stock is noticed without a message", low?.Code == "PQR");
    await agent.ProposeAsync(low!, CancellationToken.None);
    var proposal = restocks.GetPending().Single();
    Check("an unreasonable quantity is refused, a proposal changes nothing",
        proposal.Quantity == 12 && stock.GetAvailable("PQR") == 0 && agent.FindLowStock() is null);
    Check("approving adds the stock once",
        restocks.Decide(proposal.Id, true) && !restocks.Decide(proposal.Id, true) && stock.GetAvailable("PQR") == 12 &&
        new SqliteInventoryRepository(db).GetQuantity("PQR") == 12);
}
{
    using var db = new ShopDatabase(NewFolder());
    var orders = new SqliteOrderRepository(db);
    orders.Add(new Order("ORD-1", Mail, [new OrderLine("ABC", "abc", 1, 100m)], DateTimeOffset.UtcNow.AddMinutes(-10)));
    var now = DateTimeOffset.UtcNow;
    var waiting = orders.GetAwaitingEmail(now.AddDays(-1), now.AddMinutes(-5)).Count;
    orders.RecordEmailAttempt("ORD-1", sent: false);
    var afterFailure = orders.GetAwaitingEmail(now.AddDays(-1), now.AddMinutes(-5)).Count;
    orders.RecordEmailAttempt("ORD-1", sent: true);
    Check("unsent confirmations are retried, but not at once",
        waiting == 1 && afterFailure == 0 && orders.GetAwaitingEmail(now.AddDays(-1), now.AddDays(1)).Count == 0);
}

foreach (var folder in folders)
    try { Directory.Delete(folder, true); } catch (IOException) { /* only a temporary folder */ }

Console.WriteLine(failures == 0 ? "\nAll tests passed." : $"\n{failures} test(s) failed.");
return failures == 0 ? 0 : 1;

sealed class FakeEmail(bool fails) : IEmailSender
{
    private int _sent;
    public int Sent => _sent;
    public Task SendAsync(string to, string subject, string body, CancellationToken ct = default)
    {
        if (fails) throw new InvalidOperationException("SMTP down");
        Interlocked.Increment(ref _sent);
        return Task.CompletedTask;
    }
}

sealed class BrokenRepository : IOrderRepository
{
    public void Add(Order order) => throw new IOException("disk full");
    public IReadOnlyList<Order> GetAll() => [];
    public Order? Find(string id) => null;
    public bool WasEmailed(string id) => false;
    public void RecordEmailAttempt(string id, bool sent) { }
    public IReadOnlyList<Order> GetAwaitingEmail(DateTimeOffset createdAfter, DateTimeOffset lastTriedBefore) => [];
}

/// <summary>Plays back fixed replies in place of a language model.</summary>
sealed class ScriptedModel(IReadOnlyList<ModelReply> script) : IChatModel
{
    public int Calls { get; private set; }
    public Task<ModelReply> ChatAsync(JsonArray messages, JsonArray tools, CancellationToken ct = default) =>
        Task.FromResult(script[Calls++]);
    public Task<JsonNode?> CompleteAsync(string instructions, string input, JsonObject schema, CancellationToken ct = default) =>
        Task.FromResult(JsonNode.Parse(script[Calls++].Text));
}

/// <summary>Separates texts about returns from all others, which is enough to test retrieval without a model.</summary>
sealed class WordEmbedder : IEmbedder
{
    public Task<IReadOnlyList<float[]>> EmbedAsync(IReadOnlyList<string> texts, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<float[]>>(texts.Select(text =>
        {
            var vector = new float[2];
            var words = text.ToLowerInvariant();
            vector[words.Contains("returned") ? 0 : 1] = 1;
            return vector;
        }).ToList());
}

/// <summary>Sends messages the way RunService does, without the queue.</summary>
sealed class TestAssistant(ShopAssistant inner, IRunStore store)
{
    public ShopAssistant Inner => inner;
    public async Task<TestReply> AskAsync(string message, string? email, string conversation = "c")
    {
        var run = new AgentRun { Message = message, Email = email, ConversationId = conversation, Save = store.Save };
        await inner.ExecuteAsync(run);
        run.Change(() => run.Status = RunStatus.Completed);
        await Task.Delay(2); // runs are ordered by the millisecond
        return new TestReply(run);
    }
}

sealed record TestReply(AgentRun Run)
{
    public AgentReplyKind Kind => Run.Reply!.Kind;
    public IReadOnlyList<string> Messages => Run.Reply!.Messages;
    public OrderResult? Order => Run.Reply!.Order;
    public string? ConfirmPrompt => Run.Reply!.ConfirmPrompt;
    public IReadOnlyCollection<string> Sources => Run.Sources;
    public IReadOnlyList<AgentStep> Steps => Run.Steps;
}

/// <summary>Each of two agents waits for the other to start, which only works if they run in parallel.</summary>
sealed class MeetingModel : IChatModel
{
    private readonly TaskCompletionSource _both = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _started;
    public bool Met => _both.Task.IsCompletedSuccessfully;

    public Task<JsonNode?> CompleteAsync(string instructions, string input, JsonObject schema, CancellationToken ct = default) =>
        Task.FromResult(JsonNode.Parse("""{"steps":[{"agent":"inventory","task":"laptop"},{"agent":"inventory","task":"xyz"}]}"""));

    public async Task<ModelReply> ChatAsync(JsonArray messages, JsonArray tools, CancellationToken ct = default)
    {
        if (Interlocked.Increment(ref _started) == 2) _both.TrySetResult();
        await Task.WhenAny(_both.Task, Task.Delay(3000, ct));
        var product = messages[1]!["content"]!.ToString();
        return new ModelReply("", [new ToolCall("check_stock", new JsonObject { ["products"] = new JsonArray(product) })],
            new JsonObject { ["role"] = "assistant", ["content"] = "" });
    }
}

sealed class RecordingAssistant : IShopAssistant
{
    public List<string> Seen { get; } = [];
    public Exception? Failure { get; set; }
    public Task ExecuteAsync(AgentRun run, CancellationToken ct = default)
    {
        if (Failure is not null) throw Failure;
        Seen.Add(run.Message);
        run.Change(() => run.Reply = new AgentReply(AgentReplyKind.Answer, ["ok"]));
        return Task.CompletedTask;
    }
}
