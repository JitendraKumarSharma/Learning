using Confluent.Kafka;
using MicroserviceKafka.Model;
using MicroserviceKafka.OrderService.Data;
using Microsoft.EntityFrameworkCore;
using System.Text.Json;

namespace MicroserviceKafka.OrderService.Kafka
{
    // Publishes a saved order to Kafka and marks it as published.
    public class OrderPublisher(IKafkaProducer producer)
    {
        public async Task PublishAsync(OrderDbContext db, OrderModel order, CancellationToken ct = default)
        {
            var message = new OrderMessage
            {
                OrderId = order.Id,
                ProductId = order.ProductId,
                Quantity = order.Quantity
            };

            await producer.ProduceAsync(KafkaTopics.Orders, new Message<string, string>
            {
                // Same product -> same partition, so each product's orders are processed in order.
                Key = order.ProductId.ToString(),
                Value = JsonSerializer.Serialize(message)
            }, ct);

            await db.Orders
                .Where(o => o.Id == order.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(o => EF.Property<DateTime?>(o, OrderDbContext.PublishedAt), DateTime.UtcNow), ct);
        }
    }

    // Safety net for the outbox: re-publishes orders whose immediate publish failed
    // (Kafka down, process crashed between the DB insert and the publish, ...).
    // A duplicate publish is harmless: the Product service ignores already-processed orders.
    public class OutboxPublisherService(IServiceScopeFactory scopeFactory, OrderPublisher publisher, ILogger<OutboxPublisherService> logger) : BackgroundService
    {
        private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);
        // Leave in-flight requests time to publish their own order first.
        private static readonly TimeSpan GracePeriod = TimeSpan.FromSeconds(10);

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            using var timer = new PeriodicTimer(PollInterval);
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    await PublishPendingAsync(GracePeriod, stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Outbox publish failed; will retry");
                }
            }
        }

        // Publishes up to one batch of unpublished orders older than gracePeriod; returns how many.
        public async Task<int> PublishPendingAsync(TimeSpan gracePeriod, CancellationToken ct = default)
        {
            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<OrderDbContext>();

            var cutoff = DateTime.Now - gracePeriod;
            var pending = await db.Orders.AsNoTracking()
                .Where(o => EF.Property<DateTime?>(o, OrderDbContext.PublishedAt) == null && o.OrderDate <= cutoff)
                .OrderBy(o => o.Id)
                .Take(100)
                .ToListAsync(ct);

            foreach (var order in pending)
            {
                await publisher.PublishAsync(db, order, ct);
                logger.LogInformation("Outbox re-published order {OrderId}", order.Id);
            }
            return pending.Count;
        }
    }
}
