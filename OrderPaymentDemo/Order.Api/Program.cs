using System.Text.Json.Serialization;
using Order.Api.Services;
using Polly.CircuitBreaker;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddControllers()
    .AddJsonOptions(o => o.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter()));

// Lets an endpoint read the current circuit state
var circuitState = new CircuitBreakerStateProvider();
builder.Services.AddSingleton(circuitState);

builder.Services.AddPaymentClient(builder.Configuration, circuitState);

var app = builder.Build();
app.MapControllers();
app.Run();
