using MicroserviceKafka.OrderService.Data;
using MicroserviceKafka.OrderService.Kafka;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace MicroserviceKafka.OrderService.Tests.Infrastructure
{
    // Hosts the real Order API in memory: real controllers, EF Core and SQL Server,
    // with Kafka replaced by FakeKafkaProducer and the background loops switched off.
    public sealed class OrderApiFactory : WebApplicationFactory<Program>
    {
        public FakeKafkaProducer Kafka { get; } = new();
        public string ConnectionString { get; } = TestDatabase.NewConnectionString("OrderTests");

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            // The build-time manifest records the API's content root as a Windows path, which
            // doesn't exist when VS remote-tests in a Linux container. The API needs no files
            // from there, so use the test output folder (valid on every OS).
            builder.UseContentRoot(AppContext.BaseDirectory);
            builder.UseSetting("ConnectionStrings:OrderDb", ConnectionString);
            builder.UseSetting("Kafka:RunBackgroundServices", "false");
            // The outage tests trigger expected "publish failed" warnings; keep test output readable.
            builder.ConfigureLogging(logging => logging.ClearProviders());
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IKafkaProducer>();
                services.AddSingleton<IKafkaProducer>(Kafka);
            });
        }

        // A separate context, like a different service instance looking at the same database.
        public OrderDbContext CreateDbContext()
            => new(new DbContextOptionsBuilder<OrderDbContext>().UseSqlServer(ConnectionString).Options);

        public override async ValueTask DisposeAsync()
        {
            await base.DisposeAsync();
            await using var db = CreateDbContext();
            await db.Database.EnsureDeletedAsync();
        }
    }
}
