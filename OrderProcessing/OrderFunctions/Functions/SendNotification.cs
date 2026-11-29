//using System;
//using System.Collections.Generic;
//using System.Text;

//namespace OrderFunctions.Functions
//{
//    internal class SendNotification
//    {
//    }
//}
using System.Globalization;
using System.Text.Encodings.Web;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Logging;
using OrderFunctions.Models;
using OrderFunctions.Services;

namespace OrderFunctions.Functions;

public class SendNotification
{
    private readonly IEmailSender _email;
    private readonly OrderRepository _orders;
    private readonly ILogger<SendNotification> _logger;

    public SendNotification(IEmailSender email, OrderRepository orders, ILogger<SendNotification> logger)
    {
        _email = email;
        _orders = orders;
        _logger = logger;
    }

    [Function("SendNotification")]
    public async Task Run(
        [ServiceBusTrigger("order-notifications", Connection = "ServiceBusConnection")] OrderNotification notification)
    {
        _logger.LogInformation("Sending confirmation for order {OrderId} to {Email}", notification.OrderId, notification.CustomerEmail);

        var name = HtmlEncoder.Default.Encode(notification.CustomerName);
        var total = notification.Total.ToString("N2", CultureInfo.InvariantCulture);

        var subject = $"Your order {notification.OrderId} is confirmed";
        var html = $"<h2>Thank you, {name}!</h2>" +
                   $"<p>Your order <b>{notification.OrderId}</b> has been confirmed.</p>" +
                   $"<p>Order total: <b>{total}</b></p>";

        await _email.SendAsync(notification.CustomerEmail, subject, html);

        // Record that the email went out
        var order = await _orders.GetAsync(notification.OrderId);
        if (order is not null)
        {
            order.Status = "NotificationSent";
            order.NotificationSentAtUtc = DateTime.UtcNow;
            await _orders.UpsertAsync(order);
        }

        _logger.LogInformation("Order {OrderId} marked NotificationSent", notification.OrderId);
    }
}
