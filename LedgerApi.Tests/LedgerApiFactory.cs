using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Npgsql;

namespace LedgerApi.Tests
{
    /// <summary>
    /// Hosts the API in-process with a dedicated PostgreSQL database per test fixture.
    /// </summary>
    public class LedgerApiFactory : WebApplicationFactory<Program>
    {
        private const string ComposeConnection =
            "Host=127.0.0.1;Port=5432;Database=postgres;Username=ledger;Password=ledger";
        private readonly string _databaseName = $"ledger_test_{Guid.NewGuid():N}";
        private readonly string _adminConnection =
            Environment.GetEnvironmentVariable("LEDGER_TEST_POSTGRES") ?? ComposeConnection;
        private bool _hostConfigured;

        /// <summary>
        /// Connection string for the fixture database. Tests can open independent connections to it.
        /// </summary>
        public string ConnectionString =>
            new NpgsqlConnectionStringBuilder(_adminConnection)
            {
                Database = _databaseName,
                Pooling = false,
            }.ConnectionString;

        /// <summary>
        /// Points the API at a fresh database that EF creates and migrates at startup.
        /// </summary>
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            _hostConfigured = true;
            builder.UseSetting("ConnectionStrings:Ledger", ConnectionString);
        }

        /// <summary>
        /// Drops the generated fixture database after closing the test host.
        /// </summary>
        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);

            if (!disposing || !_hostConfigured)
            {
                return;
            }

            try
            {
                using var connection = new NpgsqlConnection(_adminConnection);
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = $"DROP DATABASE IF EXISTS \"{_databaseName}\"";
                command.ExecuteNonQuery();
            }
            catch (NpgsqlException ex)
            {
                Console.Error.WriteLine($"Could not drop test database '{_databaseName}': {ex.Message}");
            }
        }
    }
}
