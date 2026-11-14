using MicroserviceKafka.Model;
using MicroserviceKafka.ProductService.Data;
using MicroserviceKafka.ProductService.Services;
using MicroserviceKafka.ProductService.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace MicroserviceKafka.ProductService.Tests
{
    // Simulates many order messages being processed at the same time (e.g. several
    // Product service instances consuming in parallel) against one real database.
    public sealed class StockReservationConcurrencyTests : IAsyncLifetime
    {
        private const int Shirt = 1, Pant = 2, Polo = 3;
        private readonly ServiceProvider _services;

        public StockReservationConcurrencyTests()
        {
            var connectionString = TestDatabase.NewConnectionString("ProductTests");
            _services = new ServiceCollection()
                .AddLogging()
                .AddDbContext<ProductDbContext>(o => o.UseSqlServer(connectionString, sql => sql.EnableRetryOnFailure()))
                .AddScoped<StockReservationService>()
                .BuildServiceProvider();
        }

        public async Task InitializeAsync()
        {
            await using var scope = _services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<ProductDbContext>().InitializeSchemaAsync();
        }

        public async Task DisposeAsync()
        {
            await using (var scope = _services.CreateAsyncScope())
            {
                await scope.ServiceProvider.GetRequiredService<ProductDbContext>().Database.EnsureDeletedAsync();
            }
            await _services.DisposeAsync();
        }

        [Fact]
        public async Task ConcurrentOrders_ForSameProduct_NeverOversell()
        {
            await SetStockAsync(Polo, 100);

            // 50 simultaneous orders for 10 units each = 500 units requested, only 100 available.
            var results = await Concurrently.RunAsync(50, i => ReserveAsync(orderId: i + 1, Polo, quantity: 10));

            Assert.Equal(10, results.Count(r => r.Status == OrderStatus.Confirmed));
            var rejected = results.Where(r => r.Status == OrderStatus.Rejected).ToList();
            Assert.Equal(40, rejected.Count);
            Assert.All(rejected, r => Assert.Equal("Insufficient stock.", r.Reason));
            Assert.Equal(0, await GetStockAsync(Polo));
            Assert.Equal(50, await CountReservationsAsync());
        }

        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        [InlineData(3)]
        public async Task ConcurrentOrders_WithRandomQuantities_KeepStockConsistent(int seed)
        {
            const int initialStock = 250;
            await SetStockAsync(Shirt, initialStock);
            var random = new Random(seed);
            var quantities = Enumerable.Range(0, 80).Select(_ => random.Next(1, 16)).ToArray();

            var results = await Concurrently.RunAsync(quantities.Length, i => ReserveAsync(i + 1, Shirt, quantities[i]));

            var finalStock = await GetStockAsync(Shirt);
            var confirmedUnits = results.Where(r => r.Status == OrderStatus.Confirmed).Sum(r => quantities[r.OrderId - 1]);

            Assert.True(finalStock >= 0, $"Stock went negative: {finalStock}");
            // No lost updates: every confirmed unit (and only those) was taken off the stock.
            Assert.Equal(initialStock - confirmedUnits, finalStock);
            // No wrong rejections: stock only goes down, so a rejected order must still not fit.
            Assert.All(results.Where(r => r.Status == OrderStatus.Rejected),
                r => Assert.True(quantities[r.OrderId - 1] > finalStock));
        }

        [Fact]
        public async Task DuplicateDeliveries_OfSameOrder_AtTheSameTime_ReserveStockOnlyOnce()
        {
            await SetStockAsync(Pant, 100);

            // Kafka is at-least-once: the same message can arrive several times, even concurrently.
            var results = await Concurrently.RunAsync(25, _ => ReserveAsync(orderId: 42, Pant, quantity: 10));

            Assert.All(results, r => Assert.Equal(OrderStatus.Confirmed, r.Status));
            Assert.Equal(90, await GetStockAsync(Pant));
            Assert.Equal(1, await CountReservationsAsync());
        }

        [Fact]
        public async Task Redelivery_ReplaysTheOriginalOutcome()
        {
            await SetStockAsync(Polo, 5);
            var first = await ReserveAsync(orderId: 7, Polo, quantity: 10);
            Assert.Equal(OrderStatus.Rejected, first.Status);

            // Stock arrives later, but a redelivered old message must not suddenly succeed.
            await SetStockAsync(Polo, 100);
            var redelivered = await ReserveAsync(orderId: 7, Polo, quantity: 10);

            Assert.Equal(OrderStatus.Rejected, redelivered.Status);
            Assert.Equal(first.Reason, redelivered.Reason);
            Assert.Equal(100, await GetStockAsync(Polo));
        }

        [Fact]
        public async Task ConcurrentOrders_AcrossProducts_DoNotAffectEachOther()
        {
            await SetStockAsync(Shirt, 30);
            await SetStockAsync(Pant, 20);
            await SetStockAsync(Polo, 10);
            int[] products = [Shirt, Pant, Polo];

            // 60 single-unit orders, 20 per product, all at once.
            var results = await Concurrently.RunAsync(60, i => ReserveAsync(i + 1, products[i % 3], quantity: 1));

            int Confirmed(int productId) => results.Count(r => r.Status == OrderStatus.Confirmed && products[(r.OrderId - 1) % 3] == productId);
            Assert.Equal(20, Confirmed(Shirt));
            Assert.Equal(20, Confirmed(Pant));
            Assert.Equal(10, Confirmed(Polo));
            Assert.Equal(10, await GetStockAsync(Shirt));
            Assert.Equal(0, await GetStockAsync(Pant));
            Assert.Equal(0, await GetStockAsync(Polo));
        }

        [Theory]
        [InlineData(999, 1, "Product not found.")]
        [InlineData(Polo, 0, "Quantity must be greater than zero.")]
        [InlineData(Polo, -5, "Quantity must be greater than zero.")]
        public async Task InvalidOrders_AreRejected_WithoutTouchingStock(int productId, int quantity, string reason)
        {
            await SetStockAsync(Polo, 100);

            var result = await ReserveAsync(orderId: 1, productId, quantity);

            Assert.Equal(OrderStatus.Rejected, result.Status);
            Assert.Equal(reason, result.Reason);
            Assert.Equal(100, await GetStockAsync(Polo));
        }

        // Each call uses its own scope and DbContext, exactly like the consumer does per message.
        private async Task<OrderStatusMessage> ReserveAsync(int orderId, int productId, int quantity)
        {
            await using var scope = _services.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<StockReservationService>()
                .ReserveAsync(new OrderMessage { OrderId = orderId, ProductId = productId, Quantity = quantity });
        }

        private async Task SetStockAsync(int productId, int quantity)
        {
            await using var scope = _services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<ProductDbContext>().Products
                .Where(p => p.Id == productId)
                .ExecuteUpdateAsync(s => s.SetProperty(p => p.Quantity, quantity));
        }

        private async Task<int> GetStockAsync(int productId)
        {
            await using var scope = _services.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<ProductDbContext>().Products
                .Where(p => p.Id == productId).Select(p => p.Quantity).SingleAsync();
        }

        private async Task<int> CountReservationsAsync()
        {
            await using var scope = _services.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<ProductDbContext>().StockReservations.CountAsync();
        }
    }
}
