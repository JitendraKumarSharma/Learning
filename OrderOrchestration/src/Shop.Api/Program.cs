using System.Text.Json.Serialization;
using Shop.Agents;
using Shop.Inventory;
using Shop.Orders;
using Shop.Products;

var builder = WebApplication.CreateBuilder(args);
builder.Services.ConfigureHttpJsonOptions(o =>
    o.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
builder.Services.AddShop(builder.Configuration);

var app = builder.Build();

// Serve wwwroot/index.html at "/"
app.UseDefaultFiles();
app.UseStaticFiles();

app.MapGet("/api/products", (IProductService products, IInventoryService inventory) =>
    products.GetAvailableProducts()
        .Select(p => new { p.Code, p.Name, p.Price, p.Description, Stock = inventory.GetAvailable(p.Code) }));

// ----- Agents -----

// Waits for the answer.
app.MapPost("/api/agent/chat", async (
    ChatRequest request, RunService runs, IHostApplicationLifetime lifetime, CancellationToken ct) =>
{
    var (run, error) = runs.Submit(request.Prompt, request.Email, request.ConversationId);
    if (run is null) return Results.BadRequest(new { messages = new[] { error } });

    using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.ApplicationStopping);
    run = await runs.WaitAsync(run, stop.Token);
    return Results.Json(RunView.From(run), statusCode: run.Reply switch
    {
        { Kind: AgentReplyKind.Unavailable } => StatusCodes.Status503ServiceUnavailable,
        { Order: { } order } => StatusCodeFor(order),
        _ => StatusCodes.Status200OK,
    });
});

// Returns at once. Read /api/agent/runs/{id} to follow the agents while they work.
app.MapPost("/api/agent/runs", (ChatRequest request, RunService runs) =>
{
    var (run, error) = runs.Submit(request.Prompt, request.Email, request.ConversationId);
    return run is null
        ? Results.BadRequest(new { messages = new[] { error } })
        : Results.Accepted($"/api/agent/runs/{run.Id}", RunView.From(run));
});

app.MapGet("/api/agent/runs/{id}", (string id, IRunStore store) =>
    store.Get(id) is { } run ? Results.Ok(RunView.From(run)) : Results.NotFound());

app.MapGet("/api/agent/conversations/{id}", (string id, IRunStore store) =>
    store.GetConversation(id, 50).Select(RunView.From));

// ----- Proposals of the restock agent -----

app.MapGet("/api/restock", (RestockStore store) => store.GetPending());

app.MapPost("/api/restock/{id:long}/{decision:regex(^(approve|reject)$)}", (long id, string decision, RestockStore store) =>
    store.Decide(id, decision == "approve")
        ? Results.Ok()
        : Results.Conflict(new { messages = new[] { "This proposal was already decided." } }));

// ----- The fixed sequence without a model. Works when Ollama is not running. -----

app.MapPost("/api/orders/prompt", async (ChatRequest request, IOrderService orders, CancellationToken ct) =>
{
    var result = await orders.PlaceOrderAsync(request.Prompt, request.Email, ct);
    return Results.Json(result, statusCode: StatusCodeFor(result));
});

app.Run();

static int StatusCodeFor(OrderResult result) => result.Status switch
{
    OrderStatus.Created => StatusCodes.Status201Created,
    OrderStatus.InvalidRequest => StatusCodes.Status400BadRequest,
    OrderStatus.ProductUnavailable => StatusCodes.Status422UnprocessableEntity,
    OrderStatus.InsufficientStock => StatusCodes.Status409Conflict,
    _ => StatusCodes.Status500InternalServerError,
};

/// <param name="ConversationId">From the previous reply, so that the agents remember what was said.</param>
public sealed record ChatRequest(string? Prompt, string? Email, string? ConversationId = null);

public sealed record RunView(
    string RunId, string ConversationId, RunStatus Status, string Message, string? UnderstoodAs,
    AgentReplyKind? Kind, IReadOnlyList<string> Messages, string? ConfirmPrompt, OrderResult? Order,
    IReadOnlyCollection<string> Sources, IReadOnlyList<PlanStep> Plan, IReadOnlyList<AgentStep> Steps)
{
    public static RunView From(AgentRun run)
    {
        // Read the saved form: the run itself may be changing while the agents work on it.
        var r = System.Text.Json.JsonSerializer.Deserialize<AgentRun>(run.ToJson(), Shop.Storage.ShopDatabase.Json)!;
        var finished = r.Status is RunStatus.Completed or RunStatus.Failed;
        return new RunView(r.Id, r.ConversationId, r.Status, r.Message, r.Request == r.Message ? null : r.Request,
            finished ? r.Reply?.Kind : null, finished ? r.Reply?.Messages ?? [] : [],
            finished ? r.Reply?.ConfirmPrompt : null, finished ? r.Reply?.Order : null,
            r.Sources, r.Plan ?? [], r.Steps);
    }
}
