using System.Globalization;
using System.Net.Mail;
using System.Text;
using Microsoft.Extensions.Logging;
using Shop.Inventory;
using Shop.Notifications;
using Shop.Products;

namespace Shop.Orders;

public interface IOrderService
{
    /// <summary>Reads the items out of the customer's text with the strict parser, then orders them.</summary>
    Task<OrderResult> PlaceOrderAsync(string? prompt, string? email, CancellationToken ct = default);

    /// <summary>Orders items that are already structured. All the same checks apply.</summary>
    /// <param name="orderId">Makes the call safe to repeat: if this order already exists, it is returned as it is.</param>
    Task<OrderResult> PlaceOrderAsync(IReadOnlyList<RequestedItem> items, string? email,
        CancellationToken ct = default, string? orderId = null);

    /// <summary>The result for an order that was placed earlier, or null if there is none.</summary>
    OrderResult? FindResult(string orderId);

    /// <summary>Sends the confirmation of a saved order. Returns false if that failed.</summary>
    Task<bool> SendConfirmationAsync(Order order);

    /// <summary>Runs every product and stock check without reserving or saving anything.</summary>
    OrderQuote Quote(IReadOnlyList<RequestedItem> items);
}

/// <summary>
/// The orchestrator: parse -> validate products -> check and reserve stock -> save -> email.
/// </summary>
public sealed class OrderService(
    IPromptParser parser,
    IProductService products,
    IInventoryService inventory,
    IOrderRepository orders,
    IEmailSender email,
    ILogger<OrderService> logger) : IOrderService
{
    public const int MaxQuantityPerProduct = 100;

    public async Task<OrderResult> PlaceOrderAsync(string? prompt, string? customerEmail, CancellationToken ct = default)
    {
        if (!TryReadEmail(customerEmail, out _))
            return InvalidEmail();

        var parsed = parser.Parse(prompt);
        return parsed.Errors.Count > 0
            ? new OrderResult(OrderStatus.InvalidRequest, parsed.Errors)
            : await PlaceOrderAsync(parsed.Items, customerEmail, ct);
    }

    public OrderQuote Quote(IReadOnlyList<RequestedItem> items)
    {
        var (rejection, requested) = Validate(items);
        return new OrderQuote(rejection, rejection is null ? ToLines(requested) : []);
    }

    private (OrderResult? Rejection, Dictionary<Product, long> Requested) Validate(IReadOnlyList<RequestedItem> items)
    {
        if (items.Count == 0)
            return (Reject(OrderStatus.InvalidRequest, "No products were requested."), []);

        // Step 2: resolve products. Collect every problem so the user can fix all at once.
        var errors = new List<string>();
        var requested = new Dictionary<Product, long>();
        var unavailable = false;

        foreach (var item in items)
        {
            var product = products.Find(item.ProductName);
            if (product is null || !product.IsActive)
            {
                unavailable = true;
                errors.Add(product is null
                    ? $"Product '{item.ProductName}' is not available."
                    : $"Product '{product.Name}' has been discontinued.");
            }
            else if (item.Quantity <= 0)
                errors.Add($"Quantity for '{product.Name}' must be at least 1.");
            else
                requested[product] = requested.GetValueOrDefault(product) + item.Quantity; // merge repeats
        }

        foreach (var (product, quantity) in requested)
            if (quantity > MaxQuantityPerProduct)
                errors.Add($"You can order at most {MaxQuantityPerProduct} of '{product.Name}' at a time.");

        var invalidQuantity = errors.Count > 0 && !unavailable;

        // Step 3: check stock, including for valid lines when other lines failed
        var shortStock = false;
        foreach (var (product, quantity) in requested)
        {
            var available = inventory.GetAvailable(product.Code);
            if (quantity <= MaxQuantityPerProduct && quantity > available)
            {
                shortStock = true;
                errors.Add(ShortageMessage(product.Name, quantity, available));
            }
        }

        if (errors.Count > 0)
        {
            if (unavailable)
                errors.Add("Products we sell: " +
                    string.Join(", ", products.GetAvailableProducts().Select(p => p.Name)) + ".");
            errors.Add("No order was placed.");

            var status = unavailable ? OrderStatus.ProductUnavailable
                : shortStock && !invalidQuantity ? OrderStatus.InsufficientStock
                : OrderStatus.InvalidRequest;
            return (new OrderResult(status, errors), requested);
        }

        return (null, requested);
    }

    public async Task<OrderResult> PlaceOrderAsync(
        IReadOnlyList<RequestedItem> items, string? customerEmail, CancellationToken ct = default, string? orderId = null)
    {
        if (orderId is not null && FindResult(orderId) is { } existing)
            return existing;

        // Step 1: validate the request
        if (!TryReadEmail(customerEmail, out var address))
            return InvalidEmail();

        var (rejection, requested) = Validate(items);
        if (rejection is not null)
            return rejection;

        ct.ThrowIfCancellationRequested();

        // Step 4: reserve. Stock may have changed since step 3, so this is checked again atomically.
        var reservation = requested.Select(r => new StockRequest(r.Key.Code, (int)r.Value)).ToList();
        var shortages = inventory.TryReserve(reservation);
        if (shortages.Count > 0)
        {
            var messages = shortages
                .Select(s => ShortageMessage(products.Find(s.ProductCode)!.Name, s.Requested, s.Available))
                .Append("No order was placed.")
                .ToList();
            return new OrderResult(OrderStatus.InsufficientStock, messages);
        }

        // Step 5: save the order; give the stock back if that fails
        var order = new Order(
            orderId ?? NewOrderId(Guid.NewGuid()),
            address,
            ToLines(requested),
            DateTimeOffset.UtcNow);
        try
        {
            orders.Add(order);
        }
        catch (Exception ex)
        {
            inventory.Release(reservation);
            logger.LogError(ex, "Could not save order {OrderId}", order.Id);
            return Reject(OrderStatus.Failed, "Something went wrong and no order was placed. Please try again.");
        }

        // Step 6: email. The order already exists, so a mail failure must not undo it,
        // and a disconnected caller (ct) must not stop the confirmation.
        return Created(order, await SendConfirmationAsync(order));
    }

    public static string NewOrderId(Guid id) => $"ORD-{id:N}"[..16].ToUpperInvariant();

    public OrderResult? FindResult(string orderId) =>
        orders.Find(orderId) is { } order ? Created(order, orders.WasEmailed(orderId)) : null;

    public async Task<bool> SendConfirmationAsync(Order order)
    {
        var sent = false;
        try
        {
            await email.SendAsync(order.CustomerEmail, $"Order {order.Id} confirmed", BuildBody(order), CancellationToken.None);
            sent = true;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Confirmation email failed for {OrderId}", order.Id);
        }
        orders.RecordEmailAttempt(order.Id, sent);
        return sent;
    }

    private static OrderResult Created(Order order, bool emailSent) => new(OrderStatus.Created,
        [
            $"Order {order.Id} has been successfully created. Total: INR {Money(order.Total)}.",
            emailSent
                ? $"A confirmation email has been sent to {order.CustomerEmail}."
                : "We couldn't send the confirmation email yet. Please keep your order number; do not reorder.",
        ], order, emailSent);

    private static bool TryReadEmail(string? value, out string address)
    {
        address = value?.Trim() ?? "";
        return MailAddress.TryCreate(address, out var parsed) && parsed.Address == address;
    }

    private static OrderResult InvalidEmail() =>
        Reject(OrderStatus.InvalidRequest, "Please provide a valid email address.");

    private static List<OrderLine> ToLines(Dictionary<Product, long> requested) =>
        requested.Select(r => new OrderLine(r.Key.Code, r.Key.Name, (int)r.Value, r.Key.Price)).ToList();

    private static OrderResult Reject(OrderStatus status, string message) => new(status, [message]);

    private static string ShortageMessage(string name, long requested, int available) => available == 0
        ? $"'{name}' is out of stock."
        : $"Not enough stock for '{name}': you asked for {requested}, only {available} available.";

    private static string Money(decimal value) => value.ToString("N2", CultureInfo.InvariantCulture);

    private static string BuildBody(Order order)
    {
        var body = new StringBuilder($"Your order {order.Id} has been successfully created.\n\n");
        foreach (var l in order.Lines)
            body.Append($"- {l.ProductName} x {l.Quantity} @ INR {Money(l.UnitPrice)} = INR {Money(l.Total)}\n");
        return body.Append($"\nTotal: INR {Money(order.Total)}\n\nThank you for your order.\n").ToString();
    }
}
