namespace Shop.Products;

public sealed record Product(string Code, string Name, decimal Price, bool IsActive = true, string Description = "");

public interface IProductRepository
{
    IReadOnlyList<Product> GetAll();
}

/// <summary>Temporary data access layer. Replace with EF Core or Dapper later.</summary>
public sealed class InMemoryProductRepository : IProductRepository
{
    private readonly List<Product> _products =
    [
        new("ABC", "abc", 100m, Description: "Pack of ten blue ballpoint pens for everyday writing."),
        new("XYZ", "xyz", 250m, Description: "A5 hardcover paper notebook with 200 ruled pages."),
        new("PQR", "pqr", 75m, Description: "Set of four pastel highlighters for marking text."), // out of stock
        new("LMN", "lmn", 40m, IsActive: false), // discontinued
        new("LAP", "laptop", 55000m, Description: "14-inch portable computer with 16 GB RAM for work and study."),
        new("MOU", "wireless mouse", 799m, Description: "Cordless 2.4 GHz optical computer mouse, an alternative to a touchpad."),
    ];

    public IReadOnlyList<Product> GetAll() => _products;
}

public interface IProductService
{
    /// <summary>Finds a product by code or name. Simple plurals are accepted.</summary>
    Product? Find(string codeOrName);
    IReadOnlyList<Product> GetAvailableProducts();
}

public sealed class ProductService(IProductRepository repository) : IProductService
{
    public Product? Find(string codeOrName)
    {
        var term = codeOrName.Trim();

        // Exact match first, so a name that really ends in "s" is not cut.
        return Match(term)
            ?? (term.EndsWith("es", StringComparison.OrdinalIgnoreCase) ? Match(term[..^2]) : null)
            ?? (term.EndsWith('s') || term.EndsWith('S') ? Match(term[..^1]) : null);
    }

    public IReadOnlyList<Product> GetAvailableProducts() =>
        repository.GetAll().Where(p => p.IsActive).ToList();

    private Product? Match(string term) => repository.GetAll().FirstOrDefault(p =>
        p.Code.Equals(term, StringComparison.OrdinalIgnoreCase) ||
        p.Name.Equals(term, StringComparison.OrdinalIgnoreCase));
}
