using Amazon.CDK;
using Cdklabs.CdkNag;

namespace LedgerApi.Infrastructure
{
    /// <summary>Settings for <see cref="LedgerApp.Build"/>.</summary>
    public sealed record LedgerAppSettings(
        string ApiAssetPath,
        string MigratorAssetPath,
        string GitHubRepository,
        string GitHubRepositoryId,
        string GitHubOwnerId,
        string GitHubEnvironment,
        string? InvokerRoleName,
        double? ApiReservedConcurrency
    )
    {
        public const string DeployRoleName = "ledger-github-deploy";
    }

    /// <summary>
    /// Builds both stacks on an app, with the AWS Solutions cdk-nag checks attached. Shared by
    /// Program.cs and the infrastructure tests, so the tests check exactly what gets deployed.
    /// </summary>
    public static class LedgerApp
    {
        public static (LedgerStack Ledger, GitHubDeployStack GitHub) Build(App app, LedgerAppSettings settings)
        {
            // The stacks are environment-agnostic: they deploy to whichever account and region the
            // caller's credentials point at, and synthesizing them needs no AWS access.
            var ledger = new LedgerStack(app, "LedgerStack", new LedgerStackProps
            {
                Description = "LedgerAPI: ASP.NET Core on Lambda, API Gateway HTTP API, RDS PostgreSQL.",
                ApiAssetPath = settings.ApiAssetPath,
                MigratorAssetPath = settings.MigratorAssetPath,
                ApiReservedConcurrency = settings.ApiReservedConcurrency,
                InvokerRoleName = settings.InvokerRoleName,
            });

            var gitHub = new GitHubDeployStack(app, "LedgerGitHubDeployStack", new GitHubDeployStackProps
            {
                Description = "OIDC role that lets GitHub Actions deploy, test, and destroy LedgerStack.",
                Repository = settings.GitHubRepository,
                RepositoryId = settings.GitHubRepositoryId,
                RepositoryOwnerId = settings.GitHubOwnerId,
                Environment = settings.GitHubEnvironment,
                RoleName = LedgerAppSettings.DeployRoleName,
            });

            // Tags every resource, so they can be found and filtered by project.
            Tags.Of(app).Add("project", "ledger-api");

            // Synthesis fails on any AWS Solutions finding that isn't acknowledged with a reason.
            Validations.Of(app).AddPlugins(new AwsSolutionsChecks(app));
            LedgerStackAcknowledgments.Apply(ledger);

            return (ledger, gitHub);
        }
    }
}
