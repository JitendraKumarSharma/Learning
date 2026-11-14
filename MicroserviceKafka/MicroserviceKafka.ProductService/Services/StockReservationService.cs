using MicroserviceKafka.Model;
using MicroserviceKafka.ProductService.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace MicroserviceKafka.ProductService.Services
{
    // Reserves stock for an order. Safe to call concurrently (from many threads or many
    // service instances) and idempotent per OrderId.
    public class StockReservationService(ProductDbContext db, ILogger<StockReservationService> logger)
    {
        public async Task<OrderStatusMessage> ReserveAsync(OrderMessage order, CancellationToken ct = default)
        {
            try
            {
                // Retry-on-failure is enabled, so a manual transaction must run inside the execution strategy.
                return await db.Database.CreateExecutionStrategy().ExecuteAsync(() => ReserveOnceAsync(order, ct));
            }
            catch (DbUpdateException ex) when (IsDuplicateKey(ex))
            {
                // The same order was processed concurrently and the other attempt committed first.
                // Our transaction (including its stock change) was rolled back; replay their outcome.
                db.ChangeTracker.Clear();
                return await FindExistingAsync(order.OrderId, ct)
                    ?? throw new InvalidOperationException($"Reservation for order {order.OrderId} vanished.", ex);
            }
        }

        private async Task<OrderStatusMessage> ReserveOnceAsync(OrderMessage order, CancellationToken ct)
        {
            db.ChangeTracker.Clear();

            // Already handled (redelivery or duplicate publish): replay the original outcome.
            var existing = await FindExistingAsync(order.OrderId, ct);
            if (existing is not null) return existing;

            await using var tx = await db.Database.BeginTransactionAsync(ct);

            string status;
            string? reason = null;
            if (order.Quantity <= 0)
            {
                status = OrderStatus.Rejected;
                reason = "Quantity must be greater than zero.";
            }
            else
            {
                // One atomic UPDATE ... WHERE Quantity >= @qty. SQL Server locks the row, so
                // concurrent orders can never oversell.
                var updated = await db.Products
                    .Where(p => p.Id == order.ProductId && p.Quantity >= order.Quantity)
                    .ExecuteUpdateAsync(s => s.SetProperty(p => p.Quantity, p => p.Quantity - order.Quantity), ct);

                if (updated == 1)
                {
                    status = OrderStatus.Confirmed;
                }
                else
                {
                    status = OrderStatus.Rejected;
                    reason = await db.Products.AnyAsync(p => p.Id == order.ProductId, ct)
                        ? "Insufficient stock."
                        : "Product not found.";
                }
            }

            // Same transaction as the stock change; the primary key rejects a concurrent duplicate,
            // which rolls this whole transaction back (see ReserveAsync).
            db.StockReservations.Add(new StockReservation
            {
                OrderId = order.OrderId,
                ProductId = order.ProductId,
                Quantity = order.Quantity,
                Status = status,
                Reason = reason,
                ProcessedAt = DateTime.UtcNow
            });
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);

            logger.LogInformation("Order {OrderId} {Status} {Reason}", order.OrderId, status, reason);
            return new OrderStatusMessage { OrderId = order.OrderId, Status = status, Reason = reason };
        }

        private async Task<OrderStatusMessage?> FindExistingAsync(int orderId, CancellationToken ct)
            => await db.StockReservations.AsNoTracking()
                .Where(r => r.OrderId == orderId)
                .Select(r => new OrderStatusMessage { OrderId = r.OrderId, Status = r.Status, Reason = r.Reason })
                .FirstOrDefaultAsync(ct);

        // 2627 = PRIMARY KEY violation, 2601 = unique index violation.
        private static bool IsDuplicateKey(DbUpdateException ex)
            => ex.InnerException is SqlException { Number: 2627 or 2601 };
    }
}
