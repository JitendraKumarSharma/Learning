namespace Shop.Inventory;

public sealed record StockRequest(string ProductCode, int Quantity);
public sealed record StockShortage(string ProductCode, int Requested, int Available);

public interface IInventoryRepository
{
    int GetQuantity(string productCode);
    void SetQuantity(string productCode, int quantity);
}

/// <summary>Temporary data access layer. InventoryService does the locking.</summary>
public sealed class InMemoryInventoryRepository : IInventoryRepository
{
    private readonly Dictionary<string, int> _stock = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ABC"] = 10, ["XYZ"] = 5, ["PQR"] = 0, ["LMN"] = 20, ["LAP"] = 3, ["MOU"] = 50,
    };

    public int GetQuantity(string productCode) => _stock.GetValueOrDefault(productCode);
    public void SetQuantity(string productCode, int quantity) => _stock[productCode] = quantity;
}

public interface IInventoryService
{
    int GetAvailable(string productCode);

    /// <summary>
    /// All-or-nothing: reserves every item, or nothing. Returns the shortages (empty = success).
    /// Each product code must appear only once.
    /// </summary>
    IReadOnlyList<StockShortage> TryReserve(IReadOnlyList<StockRequest> items);

    void Release(IReadOnlyList<StockRequest> items);
}

/// <remarks>
/// Register as a singleton. The lock protects one process only; with a real database
/// use a transaction with a conditional update or row versioning instead.
/// </remarks>
public sealed class InventoryService(IInventoryRepository repository) : IInventoryService
{
    private readonly Lock _gate = new();

    public int GetAvailable(string productCode)
    {
        lock (_gate) return repository.GetQuantity(productCode);
    }

    public IReadOnlyList<StockShortage> TryReserve(IReadOnlyList<StockRequest> items)
    {
        lock (_gate)
        {
            var shortages = items
                .Select(i => new StockShortage(i.ProductCode, i.Quantity, repository.GetQuantity(i.ProductCode)))
                .Where(s => s.Requested > s.Available)
                .ToList();

            if (shortages.Count == 0)
                foreach (var i in items)
                    repository.SetQuantity(i.ProductCode, repository.GetQuantity(i.ProductCode) - i.Quantity);

            return shortages;
        }
    }

    public void Release(IReadOnlyList<StockRequest> items)
    {
        lock (_gate)
            foreach (var i in items)
                repository.SetQuantity(i.ProductCode, repository.GetQuantity(i.ProductCode) + i.Quantity);
    }
}
