using Microsoft.Extensions.Http.Resilience;
using Polly;
using Polly.CircuitBreaker;

namespace Order.Api.Services;

public static class PaymentClientRegistration
{
    public static IServiceCollection AddPaymentClient(
        this IServiceCollection services,
        IConfiguration config,
        CircuitBreakerStateProvider circuitState)
    {
        services.AddHttpClient<PaymentClient>(client =>
            {
                client.BaseAddress = new Uri(config["PaymentService:BaseUrl"]!);
            })
            .AddResilienceHandler("payment", (pipeline, context) =>
            {
                var logger = context.ServiceProvider
                    .GetRequiredService<ILoggerFactory>().CreateLogger("Resilience");

                // Order matters: the first strategy added is the outermost one

                // 1. Time limit for the whole operation, retries included
                pipeline.AddTimeout(TimeSpan.FromSeconds(8));

                // 2. Retry brief failures
                pipeline.AddRetry(new HttpRetryStrategyOptions
                {
                    MaxRetryAttempts = 2,
                    Delay = TimeSpan.FromMilliseconds(500),
                    BackoffType = DelayBackoffType.Exponential,
                    UseJitter = true,
                    OnRetry = args =>
                    {
                        logger.LogWarning("Retry {Attempt}", args.AttemptNumber + 1);
                        return default;
                    }
                });

                // 3. Stop calling a service that keeps failing
                pipeline.AddCircuitBreaker(new HttpCircuitBreakerStrategyOptions
                {
                    FailureRatio = 0.5,
                    MinimumThroughput = 4,
                    SamplingDuration = TimeSpan.FromSeconds(30),
                    BreakDuration = TimeSpan.FromSeconds(15),
                    StateProvider = circuitState,
                    OnOpened = args =>
                    {
                        logger.LogError("Circuit OPENED for {Seconds}s", args.BreakDuration.TotalSeconds);
                        return default;
                    },
                    OnHalfOpened = _ =>
                    {
                        logger.LogWarning("Circuit HALF-OPEN: sending a trial request");
                        return default;
                    },
                    OnClosed = _ =>
                    {
                        logger.LogInformation("Circuit CLOSED: service recovered");
                        return default;
                    }
                });

                // 4. Time limit for each single attempt
                pipeline.AddTimeout(TimeSpan.FromSeconds(2));
            });

        return services;
    }
}
