using System.Net.Http.Json;

namespace Order.Api.Services;

public record PaymentRequest(string OrderId, decimal Amount);
public record PaymentResult(string TransactionId, string OrderId, decimal Amount);

public class PaymentClient(HttpClient http)
{
    public async Task<PaymentResult> PayAsync(PaymentRequest payment, CancellationToken ct)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, "api/payments")
        {
            Content = JsonContent.Create(payment)
        };
        // Same key on every retry of this order
        message.Headers.Add("Idempotency-Key", payment.OrderId);

        using var response = await http.SendAsync(message, ct);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<PaymentResult>(ct))!;
    }
}
