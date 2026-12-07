using Amazon.CDK;
using Constructs;

namespace LedgerApi.Infrastructure
{
    /// <summary>
    /// cdk-nag findings on <see cref="LedgerStack"/> that are accepted, each with its reason.
    /// Anything not listed here fails synthesis.
    /// </summary>
    internal static class LedgerStackAcknowledgments
    {
        private const string ShortLived =
            "The stack only exists for the length of a deploy check (deploy, test, destroy).";

        public static void Apply(LedgerStack stack)
        {
            Acknowledge(stack, "Database", "AwsSolutions-RDS3", $"Single-AZ is enough for a stack with no users. {ShortLived}");
            Acknowledge(stack, "Database", "AwsSolutions-RDS10", $"Deletion protection would block cdk destroy at the end of the check. {ShortLived}");
            Acknowledge(
                stack,
                "Database",
                "AwsSolutions-RDS11",
                "The database is in isolated subnets and its security group only admits the two functions; a non-default port would add obscurity, not access control."
            );
            Acknowledge(
                stack,
                "Database",
                "AwsSolutions-SMG4",
                $"Rotation needs a function that can reach both Secrets Manager and the isolated database. The secret is deleted with the stack. {ShortLived}"
            );
            Acknowledge(
                stack,
                "Vpc",
                "AwsSolutions-VPC7",
                $"Security groups deny all traffic except function to PostgreSQL, and the VPC has no internet route. {ShortLived}"
            );

            if (stack.Node.TryFindChild("InvokerRole") is { } invoker)
            {
                Validations.Of(invoker).Acknowledge(new Acknowledgment
                {
                    Id = "AwsSolutions-IAM5",
                    Reason = "Scoped to this API's $default stage; the wildcards are the HTTP method and path, so the deploy check can call any route.",
                });
            }

            foreach (string function in new[] { "ApiFunction", "MigratorFunction" })
            {
                Acknowledge(
                    stack,
                    function,
                    "AwsSolutions-IAM4",
                    "AWSLambdaBasicExecutionRole and AWSLambdaVPCAccessExecutionRole are the AWS-maintained minimum for writing logs and attaching to the VPC."
                );
            }
        }

        private static void Acknowledge(Stack stack, string constructId, string ruleId, string reason)
        {
            IConstruct construct = stack.Node.FindChild(constructId);
            Validations.Of(construct).Acknowledge(new Acknowledgment { Id = ruleId, Reason = reason });
        }
    }
}
