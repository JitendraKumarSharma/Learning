using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using OrderFunctions.Models;

namespace OrderFunctions.Services;

public class OrderRepository
{
    private readonly string _connectionString;

    public OrderRepository(IConfiguration config)
    {
        _connectionString = config["SqlConnection"]!;
    }

    // Insert or update. Safe to run twice for the same order (queues can deliver a message twice).
    public async Task UpsertAsync(Order order)
    {
        await using var conn = new SqlConnection(_connectionString);
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();

        await conn.ExecuteAsync(@"
MERGE dbo.Orders AS t
USING (SELECT @Id AS Id) AS s ON t.Id = s.Id
WHEN MATCHED THEN UPDATE SET
    CustomerName = @CustomerName, CustomerEmail = @CustomerEmail, Total = @Total,
    Status = @Status, PlacedAtUtc = @PlacedAtUtc,
    ConfirmedAtUtc = @ConfirmedAtUtc, NotificationSentAtUtc = @NotificationSentAtUtc
WHEN NOT MATCHED THEN INSERT
    (Id, CustomerName, CustomerEmail, Total, Status, PlacedAtUtc, ConfirmedAtUtc, NotificationSentAtUtc)
    VALUES (@Id, @CustomerName, @CustomerEmail, @Total, @Status, @PlacedAtUtc, @ConfirmedAtUtc, @NotificationSentAtUtc);",
            order, tx);

        await conn.ExecuteAsync("DELETE FROM dbo.OrderItems WHERE OrderId = @Id", new { order.Id }, tx);

        await conn.ExecuteAsync(
            "INSERT INTO dbo.OrderItems (OrderId, Sku, Quantity, UnitPrice) VALUES (@OrderId, @Sku, @Quantity, @UnitPrice)",
            order.Items.Select(i => new { OrderId = order.Id, i.Sku, i.Quantity, i.UnitPrice }),
            tx);

        await tx.CommitAsync();
    }

    public async Task<Order?> GetAsync(string id)
    {
        await using var conn = new SqlConnection(_connectionString);
        await conn.OpenAsync();

        var order = await conn.QuerySingleOrDefaultAsync<Order>(
            @"SELECT Id, CustomerName, CustomerEmail, Total, Status, PlacedAtUtc, ConfirmedAtUtc, NotificationSentAtUtc
              FROM dbo.Orders WHERE Id = @id",
            new { id });

        if (order is null) return null;

        var items = await conn.QueryAsync<OrderItem>(
            "SELECT Sku, Quantity, UnitPrice FROM dbo.OrderItems WHERE OrderId = @id",
            new { id });

        order.Items = items.ToList();
        return order;
    }
}