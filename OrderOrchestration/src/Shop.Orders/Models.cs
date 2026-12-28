namespace Shop.Orders;

public sealed record RequestedItem(string ProductName, int Quantity);

public sealed record OrderLine(string ProductCode, string ProductName, int Quantity, decimal UnitPrice)
{
    public decimal Total => Quantity * UnitPrice;
}

public sealed record Order(string Id, string CustomerEmail, IReadOnlyList<OrderLine> Lines, DateTimeOffset CreatedAt)
{
    public decimal Total => Lines.Sum(l => l.Total);
}

public enum OrderStatus { Created, InvalidRequest, ProductUnavailable, InsufficientStock, Failed }

public sealed record OrderResult(
    OrderStatus Status,
    IReadOnlyList<string> Messages,
    Order? Order = null,
    bool EmailSent = false);

/// <summary>The outcome of checking an order without placing it. Rejection is null when it could be placed.</summary>
public sealed record OrderQuote(OrderResult? Rejection, IReadOnlyList<OrderLine> Lines);

public interface IOrderRepository
{
    void Add(Order order);
    IReadOnlyList<Order> GetAll();
    Order? Find(string id);

    bool WasEmailed(string id);
    void RecordEmailAttempt(string id, bool sent);
    IReadOnlyList<Order> GetAwaitingEmail(DateTimeOffset createdAfter, DateTimeOffset lastTriedBefore);
}

public sealed class InMemoryOrderRepository : IOrderRepository
{
    private readonly System.Collections.Concurrent.ConcurrentQueue<Order> _orders = new();
    public void Add(Order order) => _orders.Enqueue(order);
    public IReadOnlyList<Order> GetAll() => _orders.ToArray();
    public Order? Find(string id) => _orders.FirstOrDefault(o => o.Id == id);

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> _emailed = new();
    public bool WasEmailed(string id) => _emailed.GetValueOrDefault(id);
    public void RecordEmailAttempt(string id, bool sent) => _emailed[id] = sent;
    public IReadOnlyList<Order> GetAwaitingEmail(DateTimeOffset createdAfter, DateTimeOffset lastTriedBefore) =>
        _orders.Where(o => !WasEmailed(o.Id) && o.CreatedAt > createdAfter && o.CreatedAt < lastTriedBefore).ToList();
}
