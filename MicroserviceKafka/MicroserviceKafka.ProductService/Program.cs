using MicroserviceKafka.ProductService.Data;
using MicroserviceKafka.ProductService.Kafka;
using MicroserviceKafka.ProductService.Services;
using Microsoft.EntityFrameworkCore;
using Scalar.AspNetCore;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddControllers();
builder.Services.AddOpenApi();

// Pooled contexts are cheaper per request under concurrent load.
builder.Services.AddDbContextPool<ProductDbContext>(options =>
    options.UseSqlServer(builder.Configuration.GetConnectionString("ProductDb"),
        sql => sql.EnableRetryOnFailure()));
builder.Services.AddScoped<StockReservationService>();
builder.Services.AddHostedService<KafkaConsumer>();
var app = builder.Build();

// Create/upgrade the schema once, before serving requests or consuming messages.
using (var scope = app.Services.CreateScope())
{
    await scope.ServiceProvider.GetRequiredService<ProductDbContext>().InitializeSchemaAsync();
}

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
    app.MapScalarApiReference("/swagger");
    // The API has no page at "/", so send the root URL to the API docs.
    app.MapGet("/", () => Results.Redirect("/swagger")).ExcludeFromDescription();
}

app.UseHttpsRedirection();
app.UseAuthorization();
app.MapControllers();

app.Run();
