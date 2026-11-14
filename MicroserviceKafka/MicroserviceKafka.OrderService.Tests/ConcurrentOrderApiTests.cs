using MicroserviceKafka.Model;
using MicroserviceKafka.OrderService.Data;
using MicroserviceKafka.OrderService.Kafka;
using MicroserviceKafka.OrderService.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace MicroserviceKafka.OrderService.Tests
{
    // Fires many simultaneous HTTP requests at the Order API and checks that no order is
    // lost, duplicated or left unpublished, including while Kafka is unavailable.
    public sealed class ConcurrentOrderApiTests : IAsyncLifetime
    {
        private readonly OrderApiFactory _factory = new();
        private HttpClient _client = null!;

        public Task InitializeAsync()
        {
            _client = _factory.CreateClient(); // starts the app (creates the schema)
            return Task.CompletedTask;
        }

        public async Task DisposeAsync()
        {
            _client.Dispose();
            await _factory.DisposeAsync();
        }

        [Fact]
        public async Task ConcurrentPosts_AreAllStored_WithUniqueIds_AndEachPublishedOnce()
        {
            const int requests = 100;

            var orders = await Concurrently.RunAsync(requests, i => PostOrderAsync($"customer-{i}", productId: i % 3 + 1, quantity: 1));

            Assert.All(orders, o => Assert.Equal(OrderStatus.Pending, o.Status));
            var ids = orders.Select(o => o.Id).ToHashSet();
            Assert.Equal(requests, ids.Count);

            await using var db = _factory.CreateDbContext();
            Assert.Equal(requests, await db.Orders.CountAsync());
            Assert.Equal(0, await CountUnpublishedAsync(db));

            var sent = _factory.Kafka.Sent;
            Assert.Equal(requests, sent.Count);
            Assert.All(sent, s => Assert.Equal(KafkaTopics.Orders, s.Topic));
            var messages = sent.Select(s => (Key: s.Message.Key, Body: JsonSerializer.Deserialize<OrderMessage>(s.Message.Value)!)).ToList();
            Assert.Equal(ids, messages.Select(m => m.Body.OrderId).ToHashSet());
            // Keyed by product so all orders for one product land on one partition, in order.
            Assert.All(messages, m => Assert.Equal(m.Body.ProductId.ToString(), m.Key));
        }

        [Fact]
        public async Task ConcurrentPosts_WhileKafkaIsDown_AreAccepted_ThenPublishedByOutbox()
        {
            const int requests = 40;
            _factory.Kafka.IsDown = true;

            var orders = await Concurrently.RunAsync(requests, i => PostOrderAsync($"customer-{i}", productId: 1, quantity: 2));

            // Nothing is lost: every order is stored and waiting in the outbox.
            Assert.Equal(requests, orders.Select(o => o.Id).Distinct().Count());
            Assert.Empty(_factory.Kafka.Sent);
            await using (var db = _factory.CreateDbContext())
            {
                Assert.Equal(requests, await CountUnpublishedAsync(db));
            }

            // Kafka recovers; the outbox job catches up.
            _factory.Kafka.IsDown = false;
            var outbox = _factory.Services.GetRequiredService<OutboxPublisherService>();
            Assert.Equal(requests, await outbox.PublishPendingAsync(TimeSpan.Zero));
            Assert.Equal(0, await outbox.PublishPendingAsync(TimeSpan.Zero));

            var publishedIds = _factory.Kafka.Sent.Select(s => JsonSerializer.Deserialize<OrderMessage>(s.Message.Value)!.OrderId).ToList();
            Assert.Equal(orders.Select(o => o.Id).Order(), publishedIds.Order());
            await using (var db = _factory.CreateDbContext())
            {
                Assert.Equal(0, await CountUnpublishedAsync(db));
            }
        }

        [Fact]
        public async Task ConcurrentOutboxRuns_PublishEveryOrder_AtLeastOnce()
        {
            // Two instances of the Order service may run the outbox job at the same time.
            _factory.Kafka.IsDown = true;
            var orders = await Concurrently.RunAsync(30, i => PostOrderAsync($"customer-{i}", productId: 2, quantity: 1));
            _factory.Kafka.IsDown = false;

            var outbox = _factory.Services.GetRequiredService<OutboxPublisherService>();
            await Concurrently.RunAsync(4, _ => outbox.PublishPendingAsync(TimeSpan.Zero));

            // Duplicates are allowed (the Product service ignores already-processed orders);
            // a missing order is not.
            var publishedIds = _factory.Kafka.Sent.Select(s => JsonSerializer.Deserialize<OrderMessage>(s.Message.Value)!.OrderId).ToHashSet();
            Assert.Superset(orders.Select(o => o.Id).ToHashSet(), publishedIds);
            await using var db = _factory.CreateDbContext();
            Assert.Equal(0, await CountUnpublishedAsync(db));
        }

        [Fact]
        public async Task ConcurrentStatusMessages_ForSameOrder_OnlyOneIsApplied()
        {
            var order = await PostOrderAsync("customer", productId: 3, quantity: 1);

            // Redelivered / conflicting replies racing each other, each on its own DbContext.
            var applied = await Concurrently.RunAsync(20, async i =>
            {
                var message = new OrderStatusMessage
                {
                    OrderId = order.Id,
                    Status = i % 2 == 0 ? OrderStatus.Confirmed : OrderStatus.Rejected,
                    Reason = i % 2 == 0 ? null : "Insufficient stock."
                };
                await using var db = _factory.CreateDbContext();
                return (message, changed: await OrderStatusUpdater.ApplyAsync(db, message));
            });

            var winner = Assert.Single(applied, a => a.changed).message;
            var stored = await _client.GetFromJsonAsync<OrderModel>($"api/order/{order.Id}");
            Assert.Equal(winner.Status, stored!.Status);
            Assert.Equal(winner.Reason, stored.RejectionReason);
        }

        [Fact]
        public async Task ConcurrentPosts_CannotSetServerOwnedFields()
        {
            var responses = await Concurrently.RunAsync(10, i => _client.PostAsJsonAsync("api/order", new
            {
                id = 12345,
                customerName = $"sneaky-{i}",
                productId = 1,
                quantity = 1,
                status = OrderStatus.Confirmed,
                rejectionReason = "client supplied"
            }));

            foreach (var response in responses)
            {
                Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
                var order = (await response.Content.ReadFromJsonAsync<OrderModel>())!;
                Assert.NotEqual(12345, order.Id);
                Assert.Equal(OrderStatus.Pending, order.Status);
                Assert.Null(order.RejectionReason);
            }
        }

        [Theory]
        [InlineData("customer", 1, 0)]
        [InlineData("customer", 1, -3)]
        [InlineData("customer", 0, 1)]
        [InlineData("", 1, 1)]
        public async Task InvalidOrders_AreRejected_AndNothingIsStoredOrPublished(string customerName, int productId, int quantity)
        {
            var responses = await Concurrently.RunAsync(10, _ => _client.PostAsJsonAsync("api/order",
                new OrderModel { CustomerName = customerName, ProductId = productId, Quantity = quantity }));

            Assert.All(responses, r => Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode));
            await using var db = _factory.CreateDbContext();
            Assert.Equal(0, await db.Orders.CountAsync());
            Assert.Empty(_factory.Kafka.Sent);
        }

        private async Task<OrderModel> PostOrderAsync(string customerName, int productId, int quantity)
        {
            var response = await _client.PostAsJsonAsync("api/order",
                new OrderModel { CustomerName = customerName, ProductId = productId, Quantity = quantity });
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            return (await response.Content.ReadFromJsonAsync<OrderModel>())!;
        }

        private static Task<int> CountUnpublishedAsync(OrderDbContext db)
            => db.Orders.CountAsync(o => EF.Property<DateTime?>(o, OrderDbContext.PublishedAt) == null);
    }
}
