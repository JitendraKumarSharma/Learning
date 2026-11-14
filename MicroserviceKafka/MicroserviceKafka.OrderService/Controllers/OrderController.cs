using MicroserviceKafka.Model;
using MicroserviceKafka.OrderService.Data;
using MicroserviceKafka.OrderService.Kafka;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace MicroserviceKafka.OrderService.Controllers
{
    [Route("api/[controller]")]
    [ApiController]
    public class OrderController(OrderDbContext dbContext, OrderPublisher publisher, ILogger<OrderController> logger) : ControllerBase
    {
        [HttpGet]
        public async Task<List<OrderModel>> GetOrders()
        {
            return await dbContext.Orders.AsNoTracking().OrderByDescending(o => o.Id).ToListAsync();
        }

        [HttpGet("{id:int}")]
        public async Task<ActionResult<OrderModel>> GetOrder(int id)
        {
            var order = await dbContext.Orders.AsNoTracking().FirstOrDefaultAsync(o => o.Id == id);
            return order is null ? NotFound() : order;
        }

        // Returns 202 Accepted with Status = Pending. The Product service reserves stock
        // atomically and the order moves to Confirmed or Rejected; poll GET api/order/{id}.
        [HttpPost]
        public async Task<ActionResult<OrderModel>> PostOrder(OrderModel order, CancellationToken ct)
        {
            // Never trust server-owned fields from the client.
            order.Id = 0;
            order.OrderDate = DateTime.Now;
            order.Status = OrderStatus.Pending;
            order.RejectionReason = null;

            // A single INSERT with PublishedAt = NULL: the order is in the outbox atomically.
            dbContext.Orders.Add(order);
            await dbContext.SaveChangesAsync(ct);

            try
            {
                await publisher.PublishAsync(dbContext, order, ct);
            }
            catch (Exception ex)
            {
                // The order is safely stored; OutboxPublisherService will publish it later.
                logger.LogWarning(ex, "Immediate publish of order {OrderId} failed; left in outbox", order.Id);
            }

            return AcceptedAtAction(nameof(GetOrder), new { id = order.Id }, order);
        }
    }
}
