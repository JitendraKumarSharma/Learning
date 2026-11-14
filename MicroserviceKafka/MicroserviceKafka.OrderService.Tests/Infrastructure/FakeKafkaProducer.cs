using Confluent.Kafka;
using MicroserviceKafka.OrderService.Kafka;
using System.Collections.Concurrent;

namespace MicroserviceKafka.OrderService.Tests.Infrastructure
{
    // Thread-safe stand-in for Kafka that records what was published and can simulate an outage.
    public sealed class FakeKafkaProducer : IKafkaProducer
    {
        private readonly ConcurrentQueue<(string Topic, Message<string, string> Message)> _sent = new();

        public volatile bool IsDown;

        public IReadOnlyList<(string Topic, Message<string, string> Message)> Sent => _sent.ToArray();

        public async Task ProduceAsync(string topic, Message<string, string> message, CancellationToken ct = default)
        {
            // Behave like real network I/O so concurrent requests interleave here.
            await Task.Yield();
            if (IsDown)
                throw new KafkaException(new Error(ErrorCode.Local_MsgTimedOut, "Kafka is down (simulated)"));
            _sent.Enqueue((topic, message));
        }
    }
}
