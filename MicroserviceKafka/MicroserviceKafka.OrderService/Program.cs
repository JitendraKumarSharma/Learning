using MicroserviceKafka.OrderService.Data;
using MicroserviceKafka.OrderService.Kafka;
using Microsoft.EntityFrameworkCore;
using Scalar.AspNetCore;
var builder = WebApplication.CreateBuilder(args);

// Add services to the container.

builder.Services.AddControllers();
// Learn more about configuring OpenAPI at https://aka.ms/aspnet/openapi
builder.Services.AddOpenApi();

// Pooled contexts are cheaper per request under concurrent load.
builder.Services.AddDbContextPool<OrderDbContext>(options =>
    options.UseSqlServer(builder.Configuration.GetConnectionString("OrderDb"),
        sql => sql.EnableRetryOnFailure()));
builder.Services.AddSingleton<IKafkaProducer, KafkaProducer>();
builder.Services.AddSingleton<OrderPublisher>();
builder.Services.AddSingleton<OutboxPublisherService>();
// Background Kafka loops; integration tests switch them off and drive the logic directly.
if (builder.Configuration.GetValue("Kafka:RunBackgroundServices", true))
{
    builder.Services.AddHostedService(sp => sp.GetRequiredService<OutboxPublisherService>());
    builder.Services.AddHostedService<OrderStatusConsumer>();
}

var app = builder.Build();

// Create/upgrade the schema once, before serving requests.
using (var scope = app.Services.CreateScope())
{
    await scope.ServiceProvider.GetRequiredService<OrderDbContext>().InitializeSchemaAsync();
}

// Configure the HTTP request pipeline.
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

// Lets the test project host this API in-memory (WebApplicationFactory<Program>).
public partial class Program;
