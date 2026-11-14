using MicroserviceKafka.Model;
using Microsoft.EntityFrameworkCore;

namespace MicroserviceKafka.ProductService.Data
{
    public class ProductDbContext(DbContextOptions<ProductDbContext> options) : DbContext(options)
    {
        public DbSet<ProductModel> Products { get; set; }
        public DbSet<StockReservation> StockReservations { get; set; }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<ProductModel>().HasData(
                new ProductModel { Id = 1, Name = "Shirt", Quantity = 100, Price = 20 },
                new ProductModel { Id = 2, Name = "Pant", Quantity = 100, Price = 50 },
                new ProductModel { Id = 3, Name = "Polo", Quantity = 100, Price = 100 });

            modelBuilder.Entity<StockReservation>(e =>
            {
                e.HasKey(r => r.OrderId);
                e.Property(r => r.OrderId).ValueGeneratedNever();
                e.Property(r => r.Status).HasMaxLength(20);
            });

            base.OnModelCreating(modelBuilder);
        }

        // Runs once at startup (not per request, as the old constructor did). EnsureCreated
        // never alters a database that already exists, so add later tables idempotently.
        public async Task InitializeSchemaAsync()
        {
            await Database.EnsureCreatedAsync();
            await Database.ExecuteSqlRawAsync("""
                IF OBJECT_ID(N'[StockReservations]') IS NULL
                CREATE TABLE [StockReservations] (
                    [OrderId] int NOT NULL CONSTRAINT [PK_StockReservations] PRIMARY KEY,
                    [ProductId] int NOT NULL,
                    [Quantity] int NOT NULL,
                    [Status] nvarchar(20) NOT NULL,
                    [Reason] nvarchar(max) NULL,
                    [ProcessedAt] datetime2 NOT NULL
                );
                """);
        }
    }
}
