# Order -> Payment circuit breaker demo (.NET 8)

Order.Api (port 5001) calls Payment.Api (port 5002) through Microsoft.Extensions.Http.Resilience.

## Run (two terminals, from this folder)
    dotnet run --project Payment.Api
    dotnet run --project Order.Api

Then import CircuitBreaker.postman_collection.json into Postman.

## Test the circuit
Start with a freshly started Order.Api, so earlier calls don't affect the failure ratio.

| Step | Postman request | Expected |
|---|---|---|
| 1 | 3. Set Failing | mode = Failing |
| 2 | 1. Create order | 503 after 3 attempts, circuit Closed |
| 3 | 1. Create order | 503, the 4th failure opens the circuit |
| 4 | 1. Create order | 503 immediately, circuit Open |
| 5 | 6. Request count | 4 (step 4 never reached Payment.Api) |
| 6 | 5. Set Healthy, wait 15 s | |
| 7 | 1. Create order | 200 Paid, circuit Closed |

"2. Circuit state" changes from Open only when the next order triggers a trial call.

To test timeouts, use "4. Set Slow": each attempt is cut off after 2 s.

## Demo limits
Processed payments are held in memory. The idempotency key covers retries of one request;
a second POST /api/orders creates a new order.
