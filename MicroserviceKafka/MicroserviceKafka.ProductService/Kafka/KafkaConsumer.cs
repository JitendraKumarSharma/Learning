using Confluent.Kafka;
using MicroserviceKafka.Model;
using MicroserviceKafka.ProductService.Services;
using Newtonsoft.Json;

namespace MicroserviceKafka.ProductService.Kafka
{
    // Consumes new orders, reserves stock (StockReservationService) and replies Confirmed/Rejected.
    // Delivery is at-least-once: the offset is stored only after the reply is published,
    // and StockReservationService turns redeliveries into no-ops.
    public class KafkaConsumer(IServiceScopeFactory scopeFactory, IConfiguration configuration, ILogger<KafkaConsumer> logger) : BackgroundService
    {
        // Consume() blocks, so run the loop on its own thread.
        protected override Task ExecuteAsync(CancellationToken stoppingToken)
            => Task.Factory.StartNew(() => ConsumeAsync(stoppingToken), stoppingToken,
                TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();

        private async Task ConsumeAsync(CancellationToken stoppingToken)
        {
            var bootstrap = configuration["Kafka:BootstrapServers"];
            var consumerConfig = new ConsumerConfig
            {
                GroupId = "order-group",
                BootstrapServers = bootstrap,
                AutoOffsetReset = AutoOffsetReset.Earliest,
                // The topic doesn't exist until the first order is produced.
                AllowAutoCreateTopics = true,
                // Only offsets we explicitly store (after full processing) get committed.
                EnableAutoCommit = true,
                EnableAutoOffsetStore = false
            };
            var producerConfig = new ProducerConfig
            {
                BootstrapServers = bootstrap,
                Acks = Acks.All,
                EnableIdempotence = true
            };

            using var consumer = new ConsumerBuilder<string, string>(consumerConfig).Build();
            using var producer = new ProducerBuilder<string, string>(producerConfig).Build();
            consumer.Subscribe(KafkaTopics.Orders);

            while (!stoppingToken.IsCancellationRequested)
            {
                ConsumeResult<string, string>? result = null;
                try
                {
                    result = consumer.Consume(stoppingToken);

                    OrderMessage? order = null;
                    try { order = JsonConvert.DeserializeObject<OrderMessage>(result.Message.Value); }
                    catch (JsonException ex)
                    {
                        // A poison message would block the partition forever; log and skip it.
                        logger.LogError(ex, "Skipping malformed message at {Offset}", result.TopicPartitionOffset);
                    }

                    if (order is not null)
                    {
                        OrderStatusMessage outcome;
                        using (var scope = scopeFactory.CreateScope())
                        {
                            outcome = await scope.ServiceProvider.GetRequiredService<StockReservationService>()
                                .ReserveAsync(order, stoppingToken);
                        }

                        await producer.ProduceAsync(KafkaTopics.OrderStatus, new Message<string, string>
                        {
                            Key = order.OrderId.ToString(),
                            Value = JsonConvert.SerializeObject(outcome)
                        }, stoppingToken);
                    }

                    consumer.StoreOffset(result);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ConsumeException ex) when (ex.Error.Code == ErrorCode.UnknownTopicOrPart)
                {
                    // Expected until the first order creates the topic; just wait and retry.
                    await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Error processing message from {Topic}; will retry", KafkaTopics.Orders);
                    // Rewind so the same message is retried instead of silently skipped.
                    if (result is not null) consumer.Seek(result.TopicPartitionOffset);
                    await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
                }
            }
            consumer.Close();
        }
    }
}
