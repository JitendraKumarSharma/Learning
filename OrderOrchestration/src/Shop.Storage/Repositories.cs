using System.Text.Json;
using Shop.Inventory;
using Shop.Orders;

namespace Shop.Storage;

/// <summary>Saves an order and its stock movements together, so the two can never disagree after a crash.</summary>
public sealed class SqliteOrderRepository(ShopDatabase db) : IOrderRepository
{
    public void Add(Order order) => db.InTransaction(() =>
    {
        db.Execute("INSERT INTO orders(id, created, json) VALUES($id, $created, $json)",
            ("$id", order.Id), ("$created", order.CreatedAt.ToUnixTimeSeconds()),
            ("$json", JsonSerializer.Serialize(order, ShopDatabase.Json)));
        foreach (var line in order.Lines)
            db.Execute("INSERT INTO stock_movements(product, quantity, reference) VALUES($p, $q, $r)",
                ("$p", line.ProductCode), ("$q", -line.Quantity), ("$r", order.Id));
        return true;
    });

    public Order? Find(string id) => Read("WHERE id = $id", ("$id", id)).FirstOrDefault();

    public IReadOnlyList<Order> GetAll() => Read("ORDER BY created");

    public IReadOnlyList<Order> GetAwaitingEmail(DateTimeOffset createdAfter, DateTimeOffset lastTriedBefore) =>
        Read("WHERE emailed = 0 AND created > $after AND created < $tried AND last_email_attempt < $tried ORDER BY created",
            ("$after", createdAfter.ToUnixTimeSeconds()), ("$tried", lastTriedBefore.ToUnixTimeSeconds()));

    public bool WasEmailed(string id) =>
        db.Query("SELECT emailed FROM orders WHERE id = $id", r => r.GetInt64(0) == 1, ("$id", id)).FirstOrDefault();

    public void RecordEmailAttempt(string id, bool sent) =>
        db.Execute("UPDATE orders SET emailed = $sent, last_email_attempt = $now WHERE id = $id",
            ("$sent", sent ? 1 : 0), ("$now", DateTimeOffset.UtcNow.ToUnixTimeSeconds()), ("$id", id));

    private List<Order> Read(string filter, params (string, object)[] parameters) =>
        db.Query($"SELECT json FROM orders {filter}",
            r => JsonSerializer.Deserialize<Order>(r.GetString(0), ShopDatabase.Json)!, parameters);
}

/// <summary>
/// Starts from the sample stock plus all saved movements, then works in memory. A reservation needs no saving:
/// it becomes a movement when its order is saved, and simply disappears if the app stops before that.
/// </summary>
public sealed class SqliteInventoryRepository : IInventoryRepository
{
    private readonly InMemoryInventoryRepository _stock = new();

    public SqliteInventoryRepository(ShopDatabase db)
    {
        foreach (var (product, quantity) in db.Query(
            "SELECT product, SUM(quantity) FROM stock_movements GROUP BY product",
            r => (r.GetString(0), r.GetInt32(1))))
            _stock.SetQuantity(product, _stock.GetQuantity(product) + quantity);
    }

    public int GetQuantity(string productCode) => _stock.GetQuantity(productCode);
    public void SetQuantity(string productCode, int quantity) => _stock.SetQuantity(productCode, quantity);
}
