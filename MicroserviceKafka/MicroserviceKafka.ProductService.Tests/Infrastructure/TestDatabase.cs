using Microsoft.Data.SqlClient;

namespace MicroserviceKafka.ProductService.Tests.Infrastructure
{
    // Concurrency guarantees come from SQL Server row locking, so these tests need a real
    // SQL Server (an in-memory provider would not prove anything). Each test gets its own
    // throw-away database on the docker-compose SQL Server (start it: docker compose up -d sqlserver).
    public static class TestDatabase
    {
        private const string Credentials = "User Id=sa;Password=Dev_Passw0rd!2026;TrustServerCertificate=True";

        // TEST_SQLSERVER overrides the server. Otherwise use the compose port published on the
        // Windows host: "localhost" from the host itself, "host.docker.internal" from inside a
        // container (Visual Studio remote testing; Microsoft's .NET images set DOTNET_RUNNING_IN_CONTAINER).
        private static string Server =>
            Environment.GetEnvironmentVariable("TEST_SQLSERVER")
            ?? (Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER") == "true"
                ? $"Server=host.docker.internal,14333;{Credentials}"
                : $"Server=localhost,14333;{Credentials}");

        public static string NewConnectionString(string prefix)
            => new SqlConnectionStringBuilder(Server)
            {
                InitialCatalog = $"{prefix}_{Guid.NewGuid():N}",
                // Room for every simulated concurrent request to hold a connection at once.
                MaxPoolSize = 200
            }.ConnectionString;
    }
}
