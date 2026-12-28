using System.Text.RegularExpressions;
using Shop.Products;

namespace Shop.Agents;

/// <summary>A searchable piece of text. ProductCode is set when it describes a product.</summary>
public sealed record KnowledgeDocument(string Title, string Text, string? ProductCode = null);
public sealed record SearchHit(KnowledgeDocument Document, float Score);

public interface IKnowledgeBase
{
    Task<IReadOnlyList<SearchHit>> SearchAsync(string query, bool productsOnly = false, CancellationToken ct = default);
}

/// <summary>
/// The RAG store: products and policy documents, embedded once on first use and kept in memory.
/// Prices and stock are deliberately not indexed, because an index goes stale; tools read those live.
/// For a large catalogue, implement IKnowledgeBase on a vector database such as pgvector.
/// </summary>
public sealed class KnowledgeBase(IEmbedder embedder, IReadOnlyList<KnowledgeDocument> documents) : IKnowledgeBase
{
    private const int MaxHits = 3;

    // Measured with nomic-embed-text: right matches score about 0.7, unrelated ones at most about 0.52.
    private const float MinScore = 0.55f;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private IReadOnlyList<float[]>? _vectors;

    public async Task<IReadOnlyList<SearchHit>> SearchAsync(
        string query, bool productsOnly = false, CancellationToken ct = default)
    {
        var vectors = await GetVectorsAsync(ct);
        var target = Normalize((await embedder.EmbedAsync([$"search_query: {query}"], ct))[0]);

        return documents
            .Select((d, i) => new SearchHit(d, IsNamedIn(query, d) ? 1f : Dot(vectors[i], target)))
            .Where(h => h.Score >= MinScore && (!productsOnly || h.Document.ProductCode is not null))
            .OrderByDescending(h => h.Score)
            .Take(MaxHits)
            .ToList();
    }

    public static IReadOnlyList<KnowledgeDocument> LoadDocuments(
        IProductRepository products, 
        string folder)
    {
        var catalogue = products.GetAll().Where(p => p.IsActive)
            .Select(p => new KnowledgeDocument(p.Name, p.Description, p.Code));

        // One document per "## " section, so each vector covers one subject.
        var articles = Directory.GetFiles(folder, "*.md").Order()
            .SelectMany(file => Regex.Split(File.ReadAllText(file), @"^## ", RegexOptions.Multiline).Skip(1))
            .Select(section => section.Split('\n', 2))
            .Where(parts => parts.Length == 2)
            .Select(parts => new KnowledgeDocument(parts[0].Trim(), parts[1].Trim()));

        return catalogue.Concat(articles).ToList();
    }

    private async Task<IReadOnlyList<float[]>> GetVectorsAsync(CancellationToken ct)
    {
        if (_vectors is not null) return _vectors;
        await _gate.WaitAsync(ct);
        try
        {
            // The prefixes are how nomic-embed-text tells stored text from queries.
            return _vectors ??= (await embedder.EmbedAsync(
                documents.Select(d => $"search_document: {d.Title}: {d.Text}").ToList(), ct))
                .Select(Normalize).ToList();
        }
        finally { _gate.Release(); }
    }

    // Embeddings are weak on codes and made-up names such as "xyz", so an exact mention always matches.
    private static bool IsNamedIn(string query, KnowledgeDocument d) => d.ProductCode is not null &&
        Regex.IsMatch(query, $@"\b{Regex.Escape(d.Title)}(?:e?s)?\b", RegexOptions.IgnoreCase);

    private static float Dot(float[] a, float[] b) => a.Zip(b, (x, y) => x * y).Sum();

    private static float[] Normalize(float[] v)
    {
        var length = MathF.Sqrt(Dot(v, v));
        return length == 0 ? v : v.Select(x => x / length).ToArray();
    }
}
