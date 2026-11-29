using OrderFunctions.Models;
using OrderFunctions.Services;

namespace OrderFunctions.Tests;

[TestFixture]
public class OrderLogicTests
{
    private static PlaceOrderRequest ValidRequest() => new()
    {
        CustomerName = "Asha",
        CustomerEmail = "asha@example.com",
        Items = new List<OrderItem>
        {
            new() { Sku = "BOOK-1", Quantity = 2, UnitPrice = 10m }
        }
    };

    [Test]
    public void ValidRequest_IsAccepted()
    {
        var ok = OrderValidator.TryValidate(ValidRequest(), out var error);
        Assert.That(ok, Is.True);
        Assert.That(error, Is.Empty);
    }

    [Test]
    public void NullRequest_IsRejected()
    {
        var ok = OrderValidator.TryValidate(null, out var error);
        Assert.That(ok, Is.False);
        Assert.That(error, Is.Not.Empty);
    }

    [Test]
    public void MissingCustomerName_IsRejected()
    {
        var request = ValidRequest();
        request.CustomerName = " ";
        Assert.That(OrderValidator.TryValidate(request, out _), Is.False);
    }

    [TestCase("")]
    [TestCase("not-an-email")]
    public void BadEmail_IsRejected(string email)
    {
        var request = ValidRequest();
        request.CustomerEmail = email;
        Assert.That(OrderValidator.TryValidate(request, out _), Is.False);
    }

    [Test]
    public void NoItems_IsRejected()
    {
        var request = ValidRequest();
        request.Items = new List<OrderItem>();
        Assert.That(OrderValidator.TryValidate(request, out _), Is.False);
    }

    [TestCase(0)]
    [TestCase(-1)]
    public void NonPositiveQuantity_IsRejected(int quantity)
    {
        var request = ValidRequest();
        request.Items[0].Quantity = quantity;
        Assert.That(OrderValidator.TryValidate(request, out _), Is.False);
    }

    [Test]
    public void NegativePrice_IsRejected()
    {
        var request = ValidRequest();
        request.Items[0].UnitPrice = -5m;
        Assert.That(OrderValidator.TryValidate(request, out _), Is.False);
    }

    [Test]
    public void Total_MultipliesQuantityByPrice()
    {
        var items = new List<OrderItem>
        {
            new() { Sku = "A", Quantity = 2, UnitPrice = 10m },
            new() { Sku = "B", Quantity = 1, UnitPrice = 5.5m }
        };
        Assert.That(OrderCalculator.Total(items), Is.EqualTo(25.5m));
    }

    [Test]
    public void Total_OfNoItems_IsZero()
    {
        Assert.That(OrderCalculator.Total(new List<OrderItem>()), Is.EqualTo(0m));
    }
}