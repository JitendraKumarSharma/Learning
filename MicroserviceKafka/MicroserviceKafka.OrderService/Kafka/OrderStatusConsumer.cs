using Confluent.Kafka;
using MicroserviceKafka.Model;
using MicroserviceKafka.OrderService.Data;
using Microsoft.EntityFrameworkCore;
using System.Text.Json;

namespace MicroserviceKafka.OrderService.Kafka
{
    public static class OrderStatusUpdater
    {
        // Moves a Pending order to its final status. The status check is part of the single
        // UPDATE statement, so among concurrent/duplicate messages exactly one wins.
        // Returns true if this call changed the order.
        public static async Task<bool> ApplyAsync(OrderDbContext db, OrderStatusMessage message, CancellationToken ct = default)
        {
            if (message.Status == OrderStatus.Pending) return false;

            var updated = await db.Orders
                .Where(o => o.Id == message.OrderId && o.Status == OrderStatus.Pending)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(o => o.Status, message.Status)
                    .SetProperty(o => o.RejectionReason, message.Reason), ct);
            return updated == 1;
        }
    }

    // Applies the Product service's Confirmed/Rejected decision to the order.
    // Idempotent: only a Pending order is updated, so redeliveries are no-ops.
    public class OrderStatusConsumer(IServiceScopeFactory scopeFactory, IConfiguration configuration, ILogger<OrderStatusConsumer> logger) : BackgroundService
    {
        protected override Task ExecuteAsync(CancellationToken stoppingToken)
            => Task.Factory.StartNew(() => ConsumeAsync(stoppingToken), stoppingToken,
                TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();

        private async Task ConsumeAsync(CancellationToken stoppingToken)
        {
            var config = new ConsumerConfig
            {
                GroupId = "order-status-group",
                BootstrapServers = configuration["Kafka:BootstrapServers"],
                AutoOffsetReset = AutoOffsetReset.Earliest,
                AllowAutoCreateTopics = true,
                EnableAutoCommit = true,
                EnableAutoOffsetStore = false
            };
            using var consumer = new ConsumerBuilder<string, string>(config).Build();
            consumer.Subscribe(KafkaTopics.OrderStatus);

            while (!stoppingToken.IsCancellationRequested)
            {
                ConsumeResult<string, string>? result = null;
                try
                {
                    result = consumer.Consume(stoppingToken);

                    OrderStatusMessage? message = null;
                    try { message = JsonSerializer.Deserialize<OrderStatusMessage>(result.Message.Value); }
                    catch (JsonException ex)
                    {
                        logger.LogError(ex, "Skipping malformed message at {Offset}", result.TopicPartitionOffset);
                    }

                    if (message is not null)
                    {
                        using var scope = scopeFactory.CreateScope();
                        var db = scope.ServiceProvider.GetRequiredService<OrderDbContext>();
                        await OrderStatusUpdater.ApplyAsync(db, message, stoppingToken);
                    }

                    consumer.StoreOffset(result);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ConsumeException ex) when (ex.Error.Code == ErrorCode.UnknownTopicOrPart)
                {
                    // Expected until the Product service publishes its first status.
                    await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Error processing message from {Topic}; will retry", KafkaTopics.OrderStatus);
                    if (result is not null) consumer.Seek(result.TopicPartitionOffset);
                    await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
                }
            }
            consumer.Close();
        }
    }
}
