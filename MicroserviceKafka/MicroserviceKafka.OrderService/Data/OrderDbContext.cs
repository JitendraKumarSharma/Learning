using MicroserviceKafka.Model;
using Microsoft.EntityFrameworkCore;

namespace MicroserviceKafka.OrderService.Data
{
    public class OrderDbContext(DbContextOptions<OrderDbContext> options) : DbContext(options)
    {
        // Shadow column (not part of the shared API model) that makes the Orders table its own
        // transactional outbox: NULL means "saved but not yet published to Kafka".
        public const string PublishedAt = "PublishedAt";

        public DbSet<OrderModel> Orders { get; set; }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<OrderModel>(e =>
            {
                e.Property(o => o.Status).HasMaxLength(20);
                e.Property<DateTime?>(PublishedAt);
            });
            base.OnModelCreating(modelBuilder);
        }

        // Runs once at startup (not per request, as the old constructor did). EnsureCreated
        // never alters a database that already exists, so add later columns idempotently.
        public async Task InitializeSchemaAsync()
        {
            await Database.EnsureCreatedAsync();
            // Orders created before this change already updated stock: mark them Confirmed
            // and published so they are not sent again.
            await Database.ExecuteSqlRawAsync("""
                IF COL_LENGTH(N'Orders', N'Status') IS NULL
                    ALTER TABLE [Orders] ADD [Status] nvarchar(20) NOT NULL
                        CONSTRAINT [DF_Orders_Status] DEFAULT N'Confirmed';
                IF COL_LENGTH(N'Orders', N'RejectionReason') IS NULL
                    ALTER TABLE [Orders] ADD [RejectionReason] nvarchar(max) NULL;
                IF COL_LENGTH(N'Orders', N'PublishedAt') IS NULL
                BEGIN
                    ALTER TABLE [Orders] ADD [PublishedAt] datetime2 NULL;
                    EXEC(N'UPDATE [Orders] SET [PublishedAt] = [OrderDate]');
                END
                """);
        }
    }
}
