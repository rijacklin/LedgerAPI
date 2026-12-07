using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Npgsql;
using Testcontainers.PostgreSql;

namespace LedgerApi.Tests
{
    /// <summary>
    /// Hosts the API in-process against its own PostgreSQL database. All fixtures share one
    /// PostgreSQL container, started on first use by Testcontainers and removed when the test
    /// run ends, so <c>dotnet test</c> needs only a running Docker engine.
    /// </summary>
    public sealed class LedgerApiFactory : WebApplicationFactory<Program>, IAsyncLifetime
    {
        private static readonly Lazy<Task<PostgreSqlContainer>> SharedServer = new(StartServerAsync);

        private readonly string _databaseName = $"ledger_test_{Guid.NewGuid():N}";
        private string? _serverConnection;
        private bool _databaseDropped;

        /// <summary>
        /// Connection string for this fixture's database. Tests can open independent connections to it.
        /// Available once xUnit has run <see cref="InitializeAsync"/>.
        /// </summary>
        public string ConnectionString =>
            new NpgsqlConnectionStringBuilder(
                _serverConnection
                    ?? throw new InvalidOperationException("The fixture has not been initialized.")
            )
            {
                Database = _databaseName,
            }.ConnectionString;

        /// <summary>
        /// Starts the shared container if this is the first fixture to need it.
        /// </summary>
        public async Task InitializeAsync()
        {
            PostgreSqlContainer server = await SharedServer.Value;
            _serverConnection = server.GetConnectionString();
        }

        /// <summary>
        /// Points the API at this fixture's database, which EF creates and migrates at startup.
        /// </summary>
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseSetting("ConnectionStrings:Ledger", ConnectionString);
            builder.UseSetting("Database:MigrateOnStartup", "true");
        }

        /// <summary>
        /// Stops the test host, then drops the fixture database. <c>WITH (FORCE)</c> closes any
        /// connections still held by Npgsql's pool, so pooling can stay on as it is in production.
        /// </summary>
        public override async ValueTask DisposeAsync()
        {
            await base.DisposeAsync();

            if (_serverConnection is null || _databaseDropped)
            {
                return;
            }
            _databaseDropped = true;

            try
            {
                await using var connection = new NpgsqlConnection(_serverConnection);
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                // the name is generated from a GUID above, so interpolating it is safe
                command.CommandText = $"DROP DATABASE IF EXISTS \"{_databaseName}\" WITH (FORCE)";
                await command.ExecuteNonQueryAsync();
            }
            catch (NpgsqlException ex)
            {
                // best-effort clean-up; the container is removed at the end of the run anyway
                Console.Error.WriteLine($"Could not drop test database '{_databaseName}': {ex.Message}");
            }
        }

        /// <summary>
        /// xUnit v2's <see cref="IAsyncLifetime"/> returns <see cref="Task"/>, which clashes with
        /// <see cref="IAsyncDisposable.DisposeAsync"/>, so it is implemented explicitly.
        /// </summary>
        Task IAsyncLifetime.DisposeAsync() => DisposeAsync().AsTask();

        private static async Task<PostgreSqlContainer> StartServerAsync()
        {
            PostgreSqlContainer container = new PostgreSqlBuilder("postgres:17-alpine").Build();
            await container.StartAsync();
            return container;
        }
    }
}
