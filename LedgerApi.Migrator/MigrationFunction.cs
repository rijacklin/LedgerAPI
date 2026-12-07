using Amazon.Lambda.Core;
using Amazon.Lambda.RuntimeSupport;
using LedgerApi.Data;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace LedgerApi.Migrator
{
    /// <summary>
    /// Lambda function that applies EF Core migrations to the RDS database and grants the API's
    /// database role the privileges it needs. It runs during <c>cdk deploy</c>, before the API
    /// function's code is updated, so the API never runs against a schema older than it expects.
    /// </summary>
    public static class MigrationFunction
    {
        /// <summary>
        /// Role the API connects as. It must match the user name in the API's connection string and
        /// in its <c>rds-db:connect</c> IAM grant (see <c>LedgerStack</c>).
        /// </summary>
        private const string AppRole = "ledger_app";

        /// <summary>
        /// Creates the API's role if needed and grants it only what the API does: it can read,
        /// create, and update accounts (balances, and the row lock taken by <c>FOR UPDATE</c>), and
        /// read and append transactions. It can't change the schema or update or delete
        /// transactions, so the ledger is append-only at the database level for the API's role.
        /// Grants are per table, so a table added by a later migration stays inaccessible to the
        /// API until it's added here.
        /// </summary>
        private const string GrantSql = $"""
            DO $$
            BEGIN
                IF NOT EXISTS (SELECT FROM pg_roles WHERE rolname = '{AppRole}') THEN
                    CREATE ROLE {AppRole} LOGIN;
                END IF;
            END $$;
            GRANT rds_iam TO {AppRole};
            GRANT USAGE ON SCHEMA public TO {AppRole};
            GRANT SELECT, INSERT, UPDATE ON "Accounts" TO {AppRole};
            GRANT SELECT, INSERT ON "Transactions" TO {AppRole};
            """;

        public static async Task Main()
        {
            await LambdaBootstrapBuilder.Create(MigrateAsync).Build().RunAsync();
        }

        private static async Task MigrateAsync(ILambdaContext context)
        {
            // The admin user is RDS's master user, whose password CloudFormation resolves from
            // Secrets Manager at deploy time. Only this function has it; the API uses IAM auth.
            var connectionString = new NpgsqlConnectionStringBuilder
            {
                Host = RequiredEnvironmentVariable("LEDGER_DB_HOST"),
                Port = int.Parse(RequiredEnvironmentVariable("LEDGER_DB_PORT")),
                Database = RequiredEnvironmentVariable("LEDGER_DB_NAME"),
                Username = RequiredEnvironmentVariable("LEDGER_DB_ADMIN_USER"),
                Password = RequiredEnvironmentVariable("LEDGER_DB_ADMIN_PASSWORD"),
                SslMode = SslMode.Require,
            }.ConnectionString;

            DbContextOptions<LedgerDbContext> options = new DbContextOptionsBuilder<LedgerDbContext>()
                .UseNpgsql(connectionString)
                .Options;
            await using var db = new LedgerDbContext(options);

            List<string> pending = [.. await db.Database.GetPendingMigrationsAsync()];
            context.Logger.LogInformation(
                pending.Count == 0
                    ? "Schema is up to date."
                    : $"Applying {pending.Count} migration(s): {string.Join(", ", pending)}"
            );
            await db.Database.MigrateAsync();

            await db.Database.ExecuteSqlRawAsync(GrantSql);
            context.Logger.LogInformation($"Granted API privileges to role {AppRole}.");
        }

        private static string RequiredEnvironmentVariable(string name) =>
            Environment.GetEnvironmentVariable(name)
            ?? throw new InvalidOperationException($"Environment variable {name} is not set.");
    }
}
