using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Shop.Notifications;
using Shop.Orders;

namespace Shop.Agents;

/// <summary>
/// Sends confirmations that failed, or that were cut off by a restart, for up to a day. If the app stops
/// between sending a mail and noting it, that mail is sent twice; the alternative would be to lose it.
/// </summary>
public sealed class EmailRetryWorker(IOrderRepository orders, IOrderService service, EmailOptions email,
    ILogger<EmailRetryWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!email.IsComplete)
        {
            logger.LogWarning("Email:Password is not set, so confirmation emails cannot be sent");
            return;
        }
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        do
        {
            try { await RetryAsync(stoppingToken); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Could not retry confirmation emails");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private async Task RetryAsync(CancellationToken stoppingToken)
    {
        // Five minutes between attempts. That also leaves orders alone that are being confirmed right now.
        var now = DateTimeOffset.UtcNow;
        foreach (var order in orders.GetAwaitingEmail(now.AddDays(-1), now.AddMinutes(-5)))
        {
            stoppingToken.ThrowIfCancellationRequested();
            if (await service.SendConfirmationAsync(order))
                logger.LogInformation("Sent the delayed confirmation for {OrderId}", order.Id);
        }
    }
}
