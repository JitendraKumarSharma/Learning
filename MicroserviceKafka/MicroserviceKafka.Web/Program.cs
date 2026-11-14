using MicroserviceKafka.Web.Components;
using Microsoft.Extensions.Http.Resilience;
using Polly;

var builder = WebApplication.CreateBuilder(args);

// Add services to the container.
builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();
// API base URLs come from configuration (appsettings.json locally, env vars in docker-compose.yml).
builder.Services.AddHttpClient("ProductApi", c => c.BaseAddress = new Uri(builder.Configuration["ApiUrls:ProductApi"]!))
    .AddResilienceHandler("api", ConfigureResilience);
builder.Services.AddHttpClient("OrderApi", c => c.BaseAddress = new Uri(builder.Configuration["ApiUrls:OrderApi"]!))
    .AddResilienceHandler("api", ConfigureResilience);

var app = builder.Build();

// Configure the HTTP request pipeline.
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    // The default HSTS value is 30 days. You may want to change this for production scenarios, see https://aka.ms/aspnetcore-hsts.
    app.UseHsts();
}
app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);
app.UseHttpsRedirection();

app.UseAntiforgery();

app.MapStaticAssets();
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

app.Run();

// The APIs may still be starting (container start, schema setup, VS debugger attach) when the
// web app makes its first call, which surfaces as "Connection refused". Retry transient failures
// with backoff (about 30s in total) instead of failing the page. POSTs are never retried, so a
// retry can't create a duplicate order.
static void ConfigureResilience(ResiliencePipelineBuilder<HttpResponseMessage> pipeline)
{
    pipeline.AddTimeout(TimeSpan.FromSeconds(45));
    var retry = new HttpRetryStrategyOptions
    {
        MaxRetryAttempts = 5,
        Delay = TimeSpan.FromSeconds(1),
        BackoffType = DelayBackoffType.Exponential,
        UseJitter = true
    };
    retry.DisableForUnsafeHttpMethods();
    pipeline.AddRetry(retry);
    pipeline.AddTimeout(TimeSpan.FromSeconds(10)); // per attempt
}
