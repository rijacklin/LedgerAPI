using System.Text.Json;
using Amazon.CDK;
using Amazon.CDK.Assertions;

namespace LedgerApi.Infrastructure.Tests
{
    /// <summary>
    /// Synthesizes both stacks once per test run, exactly as Program.cs builds them (including
    /// the cdk-nag checks), with placeholder Lambda packages. CDK runs on Node.js through jsii,
    /// so these tests need Node.js installed.
    /// </summary>
    public sealed class SynthesizedApp : IDisposable
    {
        public const string Repository = "owner/repo";
        public const string RepositoryId = "111";
        public const string OwnerId = "222";
        public const string Environment = "production";
        public const string InvokerRoleName = "api-test-role";

        private readonly string _assets = Directory.CreateTempSubdirectory("ledger-cdk-tests-").FullName;

        public SynthesizedApp()
        {
            App = new App();
            (LedgerStack ledger, GitHubDeployStack gitHub) = LedgerApp.Build(App, Settings(_assets));

            // Fails here, with the cdk-nag report, if any finding isn't acknowledged.
            App.Synth();

            Ledger = ToJson(Template.FromStack(ledger));
            GitHub = ToJson(Template.FromStack(gitHub));
        }

        public App App { get; }

        /// <summary>The synthesized LedgerStack CloudFormation template.</summary>
        public JsonElement Ledger { get; }

        /// <summary>The synthesized LedgerGitHubDeployStack CloudFormation template.</summary>
        public JsonElement GitHub { get; }

        public static LedgerAppSettings Settings(string assetDirectory)
        {
            string api = Directory.CreateDirectory(Path.Combine(assetDirectory, "api")).FullName;
            string migrator = Directory.CreateDirectory(Path.Combine(assetDirectory, "migrator")).FullName;
            File.WriteAllText(Path.Combine(api, "placeholder.txt"), "api");
            File.WriteAllText(Path.Combine(migrator, "placeholder.txt"), "migrator");

            return new LedgerAppSettings(
                ApiAssetPath: api,
                MigratorAssetPath: migrator,
                GitHubRepository: Repository,
                GitHubRepositoryId: RepositoryId,
                GitHubOwnerId: OwnerId,
                GitHubEnvironment: Environment,
                InvokerRoleName: InvokerRoleName,
                ApiReservedConcurrency: null
            );
        }

        /// <summary>Every resource of the given CloudFormation type in a template.</summary>
        public static IEnumerable<JsonElement> Resources(JsonElement template, string type) =>
            template
                .GetProperty("Resources")
                .EnumerateObject()
                .Select(resource => resource.Value)
                .Where(resource => resource.GetProperty("Type").GetString() == type);

        public static JsonElement Properties(JsonElement resource) =>
            resource.TryGetProperty("Properties", out JsonElement properties) ? properties : default;

        public void Dispose()
        {
            try
            {
                Directory.Delete(_assets, recursive: true);
            }
            catch (IOException)
            {
                // best-effort clean-up of a temp directory
            }
        }

        private static JsonElement ToJson(Template template) =>
            JsonSerializer.SerializeToElement(template.ToJSON());
    }
}
