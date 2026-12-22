using System.Collections.Concurrent;

namespace Payment.Api;

public enum SimulatorMode { Healthy, Failing, Slow }

public record PaymentRequest(string OrderId, decimal Amount);
public record PaymentResult(string TransactionId, string OrderId, decimal Amount);

/// <summary>In-memory state, so you can break and repair the service from Postman.</summary>
public class SimulatorState
{
    private int _requestsReceived;

    public SimulatorMode Mode { get; set; } = SimulatorMode.Healthy;
    public int RequestsReceived => _requestsReceived;
    public void CountRequest() => Interlocked.Increment(ref _requestsReceived);
    public void ResetCount() => Interlocked.Exchange(ref _requestsReceived, 0);

    // Idempotency-Key -> result, so a retried request is not charged twice
    public ConcurrentDictionary<string, PaymentResult> Processed { get; } = new();
}
