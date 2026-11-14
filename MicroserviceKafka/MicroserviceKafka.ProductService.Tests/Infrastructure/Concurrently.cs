namespace MicroserviceKafka.ProductService.Tests.Infrastructure
{
    public static class Concurrently
    {
        // Starts `count` operations on thread-pool threads and releases them at the same
        // instant, so they really overlap instead of trickling in one by one.
        public static Task<T[]> RunAsync<T>(int count, Func<int, Task<T>> operation)
        {
            var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var tasks = Enumerable.Range(0, count)
                .Select(i => Task.Run(async () =>
                {
                    await startGate.Task;
                    return await operation(i);
                }))
                .ToArray();
            startGate.SetResult();
            return Task.WhenAll(tasks);
        }
    }
}
