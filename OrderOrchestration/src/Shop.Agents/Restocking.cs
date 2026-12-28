using System.Text.Json.Nodes;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Shop.Inventory;
using Shop.Orders;
using Shop.Products;
using Shop.Storage;

namespace Shop.Agents;

public enum ProposalStatus { Pending, Approved, Rejected }

/// <param name="Stock">The stock when it was proposed.</param>
public sealed record RestockProposal(
    long Id, DateTimeOffset CreatedAt, string ProductCode, int Quantity, string Reason, int Stock, ProposalStatus Status);

public sealed class RestockStore(ShopDatabase db, IInventoryService inventory)
{
    private const string Columns = "SELECT id, created, product, quantity, reason, stock, status FROM restock_proposals";

    public IReadOnlyList<RestockProposal> GetPending() => Read("WHERE status = 'Pending' ORDER BY id");

    public RestockProposal? GetLatest(string productCode) =>
        Read("WHERE product = $p ORDER BY id DESC LIMIT 1", ("$p", productCode)).FirstOrDefault();

    public void Add(string productCode, int quantity, string reason, int stock) => db.Execute(
        "INSERT INTO restock_proposals(created, product, quantity, reason, stock, status) VALUES($t, $p, $q, $r, $s, 'Pending')",
        ("$t", DateTimeOffset.UtcNow.ToUnixTimeSeconds()), ("$p", productCode), ("$q", quantity),
        ("$r", reason), ("$s", stock));

    /// <summary>Returns false if the proposal does not exist or was already decided.</summary>
    public bool Decide(long id, bool approve)
    {
        var proposal = db.InTransaction(() =>
        {
            // The status check makes a double click harmless.
            if (db.Execute("UPDATE restock_proposals SET status = $s WHERE id = $id AND status = 'Pending'",
                ("$s", (approve ? ProposalStatus.Approved : ProposalStatus.Rejected).ToString()), ("$id", id)) == 0)
                return null;
            var decided = Read("WHERE id = $id", ("$id", id)).Single();
            if (approve)
                db.Execute("INSERT INTO stock_movements(product, quantity, reference) VALUES($p, $q, $r)",
                    ("$p", decided.ProductCode), ("$q", decided.Quantity), ("$r", $"restock {id}"));
            return decided;
        });
        if (proposal is not null && approve)
            inventory.Release([new StockRequest(proposal.ProductCode, proposal.Quantity)]);
        return proposal is not null;
    }

    private List<RestockProposal> Read(string filter, params (string, object)[] parameters) =>
        db.Query($"{Columns} {filter}", r => new RestockProposal(r.GetInt64(0),
            DateTimeOffset.FromUnixTimeSeconds(r.GetInt64(1)), r.GetString(2), r.GetInt32(3), r.GetString(4),
            r.GetInt32(5), Enum.Parse<ProposalStatus>(r.GetString(6))), parameters);
}

/// <summary>
/// An agent that works without being asked: it notices low stock, looks at the sales and proposes how much
/// to buy. It cannot change the stock; a person approves or rejects each proposal.
/// </summary>
public sealed class RestockAgent(IChatModel model, IProductService products, IInventoryService inventory,
    IOrderRepository orders, RestockStore proposals, IRunStore runs, AgentOptions options)
{
    private const int MaxQuantity = 200;

    // Products the model could not decide on, with the stock at that time, so it is not asked again every minute.
    private readonly HashSet<(string, int)> _undecided = [];

    /// <summary>The next product that needs a proposal and does not have one for its current stock.</summary>
    public Product? FindLowStock() => products.GetAvailableProducts().FirstOrDefault(p =>
    {
        var stock = inventory.GetAvailable(p.Code);
        return stock <= options.LowStockThreshold && !_undecided.Contains((p.Code, stock)) &&
            proposals.GetLatest(p.Code) is var latest &&
            (latest is null || (latest.Status != ProposalStatus.Pending && latest.Stock != stock));
    });

    public async Task<bool> ProposeAsync(Product product, CancellationToken ct)
    {
        var stock = inventory.GetAvailable(product.Code);
        var proposed = false;

        var agent = new Agent("Restock agent",
            $"""
            You keep a shop in stock. Call get_sales first, then call propose_restock once.
            Propose more for products that sell well. For a product without sales, propose about 10 units.
            The quantity must be from 1 to {MaxQuantity}. Give a short reason based on the figures.
            """,
            [
                new AgentTool("get_sales", "Returns the stock and the units sold of the product.", Specialists.Schema(),
                    (_, _, _) => Task.FromResult(
                        $"{product.Name}: {stock} in stock, {UnitsSold(product.Code)} units sold in the last 30 days.")),
                new AgentTool("propose_restock", "Sends a proposal to the shop owner for approval.",
                    Specialists.Schema(("quantity", new JsonObject { ["type"] = "integer" }),
                        ("reason", Specialists.Text("One short sentence"))),
                    (args, _, _) =>
                    {
                        if (!int.TryParse(Specialists.Read(args, "quantity"), out var quantity) || quantity is < 1 or > MaxQuantity)
                            return Task.FromResult($"Error: the quantity must be a whole number from 1 to {MaxQuantity}.");
                        if (proposed) return Task.FromResult("Error: you have already made a proposal.");
                        proposals.Add(product.Code, quantity, Specialists.Read(args, "reason") ?? "Low stock.", stock);
                        proposed = true;
                        return Task.FromResult("Sent to the shop owner.");
                    }, IsAnswer: true),
            ], model);

        var run = new AgentRun { Message = $"Stock of {product.Name} is low.", ConversationId = "background", Save = null };
        await agent.RunAsync(run.Message, run, ct);

        if (!proposed) _undecided.Add((product.Code, stock));
        run.Status = proposed ? RunStatus.Completed : RunStatus.Failed;
        run.Reply = new AgentReply(AgentReplyKind.Answer, [proposed ? "Restock proposed." : "No proposal was made."]);
        runs.Save(run);
        return proposed;
    }

    private int UnitsSold(string code) => orders.GetAll()
        .Where(o => o.CreatedAt > DateTimeOffset.UtcNow.AddDays(-30))
        .SelectMany(o => o.Lines).Where(l => l.ProductCode == code).Sum(l => l.Quantity);
}

public sealed class RestockWorker(RestockAgent agent, RunService customers, AgentOptions options, ILogger<RestockWorker> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (options.RestockCheckSeconds <= 0) return;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(options.RestockCheckSeconds));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            if (customers.IsBusy || agent.FindLowStock() is not { } product) continue;
            try
            {
                if (await agent.ProposeAsync(product, stoppingToken))
                    logger.LogInformation("The restock agent made a proposal for {Product}", product.Name);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning("The restock agent could not work: {Reason}", ex.Message);
            }
        }
    }
}
