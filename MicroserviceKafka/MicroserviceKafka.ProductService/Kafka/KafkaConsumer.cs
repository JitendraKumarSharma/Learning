using Confluent.Kafka;
using MicroserviceKafka.Model;
using MicroserviceKafka.ProductService.Data;
using Newtonsoft.Json;

namespace MicroserviceKafka.ProductService.Kafka
{
    public class KafkaConsumer(IServiceScopeFactory scopeFactory, IConfiguration configuration, ILogger<KafkaConsumer> logger) : BackgroundService
    {
        private const string Topic = "order-topic";

        // Consume() blocks, so run the loop on its own thread.
        protected override Task ExecuteAsync(CancellationToken stoppingToken)
            => Task.Factory.StartNew(() => ConsumeAsync(stoppingToken), stoppingToken,
                TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();

        private async Task ConsumeAsync(CancellationToken stoppingToken)
        {
            var config = new ConsumerConfig
            {
                GroupId = "order-group",
                BootstrapServers = configuration["Kafka:BootstrapServers"],
                AutoOffsetReset = AutoOffsetReset.Earliest,
                // The topic doesn't exist until the first order is produced.
                AllowAutoCreateTopics = true
            };
            using var consumer = new ConsumerBuilder<string, string>(config).Build();
            consumer.Subscribe(Topic);

            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    var consumeResult = consumer.Consume(stoppingToken);
                    var order = JsonConvert.DeserializeObject<OrderMessage>(consumeResult.Message.Value);
                    if (order is null) continue;

                    using var scope = scopeFactory.CreateScope();
                    var dbContext = scope.ServiceProvider.GetRequiredService<ProductDbContext>();

                    var product = await dbContext.Products.FindAsync([order.ProductId], stoppingToken);
                    if (product != null)
                    {
                        product.Quantity -= order.Quantity;
                        await dbContext.SaveChangesAsync(stoppingToken);
                    }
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
                    // Log and keep consuming instead of silently killing the background loop.
                    logger.LogError(ex, "Error processing message from {Topic}", Topic);
                    await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
                }
            }
            consumer.Close();
        }
    }
}
