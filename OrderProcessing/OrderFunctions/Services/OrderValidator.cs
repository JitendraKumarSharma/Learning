using System.Diagnostics.CodeAnalysis;
using OrderFunctions.Models;

namespace OrderFunctions.Services;

public static class OrderValidator
{
    public static bool TryValidate([NotNullWhen(true)] PlaceOrderRequest? request, out string error)
    {
        if (request is null) { error = "Request body is required."; return false; }
        if (string.IsNullOrWhiteSpace(request.CustomerName)) { error = "CustomerName is required."; return false; }
        if (string.IsNullOrWhiteSpace(request.CustomerEmail) || !request.CustomerEmail.Contains('@'))
        { error = "A valid CustomerEmail is required."; return false; }
        if (request.Items is null || request.Items.Count == 0) { error = "At least one item is required."; return false; }

        foreach (var item in request.Items)
        {
            if (string.IsNullOrWhiteSpace(item.Sku)) { error = "Each item needs a Sku."; return false; }
            if (item.Quantity <= 0) { error = "Quantity must be greater than zero."; return false; }
            if (item.UnitPrice < 0) { error = "UnitPrice cannot be negative."; return false; }
        }

        error = string.Empty;
        return true;
    }
}

public static class OrderCalculator
{
    public static decimal Total(IEnumerable<OrderItem> items) =>
        items.Sum(i => i.Quantity * i.UnitPrice);
}