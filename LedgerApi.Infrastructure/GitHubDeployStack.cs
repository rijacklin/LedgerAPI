using Amazon.CDK;
using Amazon.CDK.AWS.IAM;
using Constructs;

namespace LedgerApi.Infrastructure
{
    public sealed class GitHubDeployStackProps : StackProps
    {
        /// <summary>The repository allowed to deploy, as <c>owner/name</c>. Used in descriptions.</summary>
        public required string Repository { get; init; }

        /// <summary>
        /// Numeric IDs of the repository and its owner. Unlike names, they can't be reused, so a
        /// renamed or deleted repository's name can't be re-registered to get this role.
        /// </summary>
        public required string RepositoryId { get; init; }

        public required string RepositoryOwnerId { get; init; }

        /// <summary>The GitHub environment whose jobs may assume the role.</summary>
        public required string Environment { get; init; }

        /// <summary>Name of the role, also passed to <see cref="LedgerStack"/> so it can test the deployed API.</summary>
        public required string RoleName { get; init; }
    }

    /// <summary>
    /// Lets GitHub Actions deploy, test, and destroy <see cref="LedgerStack"/> without stored AWS
    /// keys. A job in the given repository and environment exchanges its OIDC token for
    /// short-lived credentials for this role, which can do nothing except assume the CDK bootstrap
    /// roles that <c>cdk deploy</c> and <c>cdk destroy</c> use. Deployed once, from a developer
    /// machine.
    /// </summary>
    public sealed class GitHubDeployStack : Stack
    {
        private const string GitHubTokenHost = "token.actions.githubusercontent.com";

        public GitHubDeployStack(Construct scope, string id, GitHubDeployStackProps props)
            : base(scope, id, props)
        {
            // An account can have only one provider per URL; import it instead if one exists.
            var provider = new OidcProviderNative(this, "GitHubOidc", new OidcProviderNativeProps
            {
                Url = $"https://{GitHubTokenHost}",
                ClientIds = ["sts.amazonaws.com"],
            });

            // Matches the subject GitHub issues once the repository's OIDC subject template
            // includes the owner and repository IDs and the job context (see README).
            string subject =
                $"repository_owner_id:{props.RepositoryOwnerId}:repository_id:{props.RepositoryId}:environment:{props.Environment}";

            var role = new Role(this, "DeployRole", new RoleProps
            {
                RoleName = props.RoleName,
                Description = $"Assumed by GitHub Actions on {props.Repository} ({props.Environment}) to deploy, test, and destroy LedgerStack.",
                MaxSessionDuration = Duration.Hours(1),
                AssumedBy = new WebIdentityPrincipal(
                    provider.OidcProviderArn,
                    new Dictionary<string, object>
                    {
                        ["StringEquals"] = new Dictionary<string, string>
                        {
                            [$"{GitHubTokenHost}:aud"] = "sts.amazonaws.com",
                            [$"{GitHubTokenHost}:sub"] = subject,
                        },
                    }
                ),
            });

            // The bootstrap roles (deploy, file publishing, lookup) hold the real permissions and
            // trust principals in this account, so assuming them is all the workflow needs.
            role.AddToPolicy(new PolicyStatement(new PolicyStatementProps
            {
                Actions = ["sts:AssumeRole"],
                Resources = [$"arn:{Aws.PARTITION}:iam::{Account}:role/cdk-hnb659fds-*-{Account}-{Region}"],
            }));
            Validations.Of(role).Acknowledge(new Acknowledgment
            {
                Id = "AwsSolutions-IAM5",
                Reason = "Scoped to this account's and region's CDK bootstrap roles, whose names end in a role type.",
            });

            _ = new CfnOutput(this, "DeployRoleArn", new CfnOutputProps
            {
                Value = role.RoleArn,
                Description = "Set as the AWS_DEPLOY_ROLE_ARN variable of the GitHub environment.",
            });
        }
    }
}
