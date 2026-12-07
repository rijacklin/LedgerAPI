using Amazon.CDK;
using LedgerApi.Infrastructure;

var app = new App();

// The Lambda packages are published by the `app` command in cdk.json before this runs.
string artifacts = Path.GetFullPath(Path.Combine("..", "artifacts", "lambda"));

LedgerApp.Build(app, new LedgerAppSettings(
    ApiAssetPath: Path.Combine(artifacts, "api"),
    MigratorAssetPath: Path.Combine(artifacts, "migrator"),
    GitHubRepository: Context("githubRepository") ?? "rijacklin/LedgerAPI",
    GitHubRepositoryId: Context("githubRepositoryId") ?? "1410631904",
    GitHubOwnerId: Context("githubOwnerId") ?? "149611594",
    GitHubEnvironment: Context("githubEnvironment") ?? "production",
    // Set by the deploy check workflow, so its role can call the API it just deployed.
    InvokerRoleName: Context("invokerRoleName"),
    ApiReservedConcurrency: Context("apiReservedConcurrency") is { } limit ? double.Parse(limit) : null
));

app.Synth();

string? Context(string key) => app.Node.TryGetContext(key)?.ToString();
