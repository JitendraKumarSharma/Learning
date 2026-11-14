using Microsoft.Data.SqlClient;

namespace MicroserviceKafka.ProductService.Tests.Infrastructure
{
    // Concurrency guarantees come from SQL Server row locking, so these tests need a real
    // SQL Server (an in-memory provider would not prove anything). Each test gets its own
    // throw-away database on the server named by TEST_SQLSERVER, which defaults to the
    // docker-compose instance exposed on the host.
    public static class TestDatabase
    {
        private const string DefaultServer =
            "Server=localhost,14333;User Id=sa;Password=Dev_Passw0rd!2026;TrustServerCertificate=True";

        public static string NewConnectionString(string prefix)
        {
            var server = Environment.GetEnvironmentVariable("TEST_SQLSERVER") ?? DefaultServer;
            return new SqlConnectionStringBuilder(server)
            {
                InitialCatalog = $"{prefix}_{Guid.NewGuid():N}",
                // Room for every simulated concurrent request to hold a connection at once.
                MaxPoolSize = 200
            }.ConnectionString;
        }
    }
}
