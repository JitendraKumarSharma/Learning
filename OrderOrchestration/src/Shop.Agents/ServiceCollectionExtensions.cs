using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Shop.Inventory;
using Shop.Notifications;
using Shop.Orders;
using Shop.Products;
using Shop.Storage;

namespace Shop.Agents;

public static class ServiceCollectionExtensions
{
    /// <summary>Adds the whole shop. The API and the console both use this, so they cannot differ.</summary>
    public static IServiceCollection AddShop(this IServiceCollection services, IConfiguration configuration)
    {
        var ollama = configuration.GetSection("Ollama").Get<OllamaOptions>() ?? new OllamaOptions();
        var agents = configuration.GetSection("Agents").Get<AgentOptions>() ?? new AgentOptions();

        return services
            .AddSingleton(EmailOptions.Load())
            .AddSingleton(ollama)
            .AddSingleton(agents)
            .AddSingleton(_ => new ShopDatabase(agents.DataFolder))
            .AddSingleton<IProductRepository, InMemoryProductRepository>()
            .AddSingleton<IInventoryRepository, SqliteInventoryRepository>()
            .AddSingleton<IOrderRepository, SqliteOrderRepository>()
            .AddSingleton<IProductService, ProductService>()
            .AddSingleton<IInventoryService, InventoryService>()
            .AddSingleton<IPromptParser, RuleBasedPromptParser>()
            .AddSingleton<IEmailSender, SmtpEmailSender>()
            .AddSingleton<IOrderService, OrderService>()
            // OllamaClient applies its own timeout per call, so that the error can explain the cause.
            .AddSingleton(new OllamaClient(new HttpClient { Timeout = Timeout.InfiniteTimeSpan }, ollama))
            .AddSingleton<IChatModel>(p => p.GetRequiredService<OllamaClient>())
            .AddSingleton<IEmbedder>(p => p.GetRequiredService<OllamaClient>())
            .AddSingleton<IKnowledgeBase>(p => new KnowledgeBase(
                p.GetRequiredService<IEmbedder>(),
                KnowledgeBase.LoadDocuments(p.GetRequiredService<IProductRepository>(),
                    Path.Combine(AppContext.BaseDirectory, "knowledge"))))
            .AddSingleton<IRunStore, SqliteRunStore>()
            .AddSingleton<Specialists>()
            .AddSingleton<IShopAssistant, ShopAssistant>()
            .AddSingleton<RestockStore>()
            .AddSingleton<RestockAgent>()
            .AddSingleton<RunService>()
            .AddHostedService(p => p.GetRequiredService<RunService>())
            .AddHostedService<RestockWorker>()
            .AddHostedService<EmailRetryWorker>();
    }
}
