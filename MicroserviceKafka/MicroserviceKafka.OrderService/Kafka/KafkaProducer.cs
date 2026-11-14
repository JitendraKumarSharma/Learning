using Confluent.Kafka;

namespace MicroserviceKafka.OrderService.Kafka
{
    public interface IKafkaProducer
    {
        Task ProduceAsync(string topic, Message<string, string> message, CancellationToken ct = default);
    }

    // Registered as a singleton: IProducer is thread-safe and batches concurrent requests.
    public class KafkaProducer : IKafkaProducer, IDisposable
    {
        private readonly IProducer<string, string> _producer;

        public KafkaProducer(IConfiguration configuration)
        {
            var config = new ProducerConfig
            {
                BootstrapServers = configuration["Kafka:BootstrapServers"],
                // Wait for the broker to persist the message, and avoid duplicates on internal retries.
                Acks = Acks.All,
                EnableIdempotence = true,
                // Fail fast so the HTTP request isn't held up when Kafka is down;
                // the outbox publisher retries later.
                MessageTimeoutMs = 5000
            };
            _producer = new ProducerBuilder<string, string>(config).Build();
        }

        public Task ProduceAsync(string topic, Message<string, string> message, CancellationToken ct = default)
            => _producer.ProduceAsync(topic, message, ct);

        public void Dispose()
        {
            _producer.Flush(TimeSpan.FromSeconds(5));
            _producer.Dispose();
        }
    }
}
