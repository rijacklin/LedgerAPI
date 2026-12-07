using System.Text.Json;
using Amazon.CDK;
using Amazon.CDK.AWS.EC2;
using static LedgerApi.Infrastructure.Tests.SynthesizedApp;

namespace LedgerApi.Infrastructure.Tests
{
    public sealed class GitHubDeployStackTests(SynthesizedApp app) : IClassFixture<SynthesizedApp>
    {
        [Fact]
        public void DeployRole_TrustsOnlyTheRepositoryAndEnvironmentById()
        {
            JsonElement role = Properties(Assert.Single(Resources(app.GitHub, "AWS::IAM::Role")));
            JsonElement statement = Assert.Single(
                role.GetProperty("AssumeRolePolicyDocument").GetProperty("Statement").EnumerateArray()
            );
            JsonElement conditions = statement.GetProperty("Condition").GetProperty("StringEquals");

            Assert.Equal("sts:AssumeRoleWithWebIdentity", statement.GetProperty("Action").GetString());
            Assert.Equal("sts.amazonaws.com", conditions.GetProperty("token.actions.githubusercontent.com:aud").GetString());
            Assert.Equal(
                $"repository_owner_id:{OwnerId}:repository_id:{RepositoryId}:environment:{SynthesizedApp.Environment}",
                conditions.GetProperty("token.actions.githubusercontent.com:sub").GetString()
            );
        }

        [Fact]
        public void DeployRole_CanOnlyAssumeCdkBootstrapRoles()
        {
            JsonElement policy = Properties(Assert.Single(Resources(app.GitHub, "AWS::IAM::Policy")));
            JsonElement statement = Assert.Single(policy.GetProperty("PolicyDocument").GetProperty("Statement").EnumerateArray());

            Assert.Equal("sts:AssumeRole", statement.GetProperty("Action").GetString());
            Assert.Contains(":role/cdk-hnb659fds-*-", statement.GetProperty("Resource").ToString());
        }
    }

    public sealed class CdkNagTests
    {
        [Fact]
        public void Synthesis_FailsOnAnUnacknowledgedFinding()
        {
            string assets = Directory.CreateTempSubdirectory("ledger-cdk-nag-").FullName;
            try
            {
                var app = new App();
                (LedgerStack ledger, _) = LedgerApp.Build(app, SynthesizedApp.Settings(assets));

                // A security group open to the internet is an AwsSolutions-EC23 finding.
                var open = new SecurityGroup(ledger, "OpenToTheWorld", new SecurityGroupProps
                {
                    Vpc = (IVpc)ledger.Node.FindChild("Vpc"),
                });
                open.AddIngressRule(Peer.AnyIpv4(), Port.Tcp(22));

                Exception error = Assert.ThrowsAny<Exception>(() => app.Synth());
                Assert.Contains("Validation failed", error.Message);
            }
            finally
            {
                Directory.Delete(assets, recursive: true);
            }
        }
    }
}
