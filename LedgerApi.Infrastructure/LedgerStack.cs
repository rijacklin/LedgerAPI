using Amazon.CDK;
using Amazon.CDK.AWS.Apigatewayv2;
using Amazon.CDK.AWS.EC2;
using Amazon.CDK.AWS.IAM;
using Amazon.CDK.AWS.Lambda;
using Amazon.CDK.AWS.Logs;
using Amazon.CDK.AWS.RDS;
using Amazon.CDK.AwsApigatewayv2Authorizers;
using Amazon.CDK.AwsApigatewayv2Integrations;
using Amazon.CDK.Triggers;
using Amazon.JSII.Runtime.Deputy;
using Constructs;
using AccessLogFormat = Amazon.CDK.AWS.APIGateway.AccessLogFormat;

namespace LedgerApi.Infrastructure
{
    public sealed class LedgerStackProps : StackProps
    {
        /// <summary>Directory holding the published API (<c>dotnet publish LedgerApi</c>).</summary>
        public required string ApiAssetPath { get; init; }

        /// <summary>Directory holding the published migration function.</summary>
        public required string MigratorAssetPath { get; init; }

        /// <summary>
        /// Optional cap on concurrent API executions, which also caps database connections. AWS
        /// only allows it when the account's concurrency limit leaves 100 unreserved, so new
        /// accounts (often limited to 10) leave it unset.
        /// </summary>
        public double? ApiReservedConcurrency { get; init; }

        /// <summary>
        /// Optional name of an existing IAM role (e.g., the GitHub deploy role) to allow to call
        /// the API, so a deployment can be tested. The grant is removed with the stack.
        /// </summary>
        public string? InvokerRoleName { get; init; }
    }

    /// <summary>
    /// LedgerAPI on AWS: the ASP.NET Core app in Lambda behind an API Gateway HTTP API, with
    /// PostgreSQL in RDS. Every route requires IAM-signed (SigV4) requests, so nothing is public.
    /// Everything sits in private subnets with no NAT gateway, and security groups only allow
    /// the functions to reach PostgreSQL.
    /// </summary>
    public sealed class LedgerStack : Stack
    {
        private const string DatabaseName = "ledger";
        private const string AdminUser = "ledger_admin";

        /// <summary>Must match <c>MigrationFunction.AppRole</c>, which creates the role.</summary>
        private const string AppUser = "ledger_app";

        private const int DatabasePort = 5432;

        public LedgerStack(Construct scope, string id, LedgerStackProps props)
            : base(scope, id, props)
        {
            // Two AZs are the minimum for an RDS subnet group. Isolated subnets have no route to
            // the internet, so there's no NAT gateway. The default security group is emptied so
            // nothing can fall back on its allow-all rules.
            var vpc = new Vpc(this, "Vpc", new VpcProps
            {
                MaxAzs = 2,
                NatGateways = 0,
                RestrictDefaultSecurityGroup = true,
                SubnetConfiguration =
                [
                    new SubnetConfiguration
                    {
                        Name = "Isolated",
                        SubnetType = SubnetType.PRIVATE_ISOLATED,
                        CidrMask = 24,
                    },
                ],
            });
            var isolatedSubnets = new SubnetSelection { SubnetType = SubnetType.PRIVATE_ISOLATED };

            // The only allowed traffic is function -> PostgreSQL on 5432. The database's group has
            // no egress at all, and each function's group allows egress to the database only.
            var databaseSecurityGroup = new SecurityGroup(this, "DatabaseSecurityGroup", new SecurityGroupProps
            {
                Vpc = vpc,
                Description = "LedgerAPI PostgreSQL",
                AllowAllOutbound = false,
            });
            SecurityGroup apiSecurityGroup = FunctionSecurityGroup("ApiSecurityGroup", "LedgerAPI API function", vpc, databaseSecurityGroup);
            SecurityGroup migratorSecurityGroup = FunctionSecurityGroup("MigratorSecurityGroup", "LedgerAPI migrator function", vpc, databaseSecurityGroup);

            // Smallest Graviton instance, single-AZ, 20 GB gp3. The master password is generated
            // into Secrets Manager and is only given to the migration function.
            var database = new DatabaseInstance(this, "Database", new DatabaseInstanceProps
            {
                Engine = DatabaseInstanceEngine.Postgres(new PostgresInstanceEngineProps
                {
                    Version = PostgresEngineVersion.Of("17", "17"),
                }),
                InstanceType = Amazon.CDK.AWS.EC2.InstanceType.Of(InstanceClass.BURSTABLE4_GRAVITON, InstanceSize.MICRO),
                Vpc = vpc,
                VpcSubnets = isolatedSubnets,
                SecurityGroups = [databaseSecurityGroup],
                Port = DatabasePort,
                DatabaseName = DatabaseName,
                Credentials = Credentials.FromGeneratedSecret(AdminUser),
                IamAuthentication = true,
                MultiAz = false,
                AllocatedStorage = 20,
                StorageType = StorageType.GP3,
                StorageEncrypted = true,
                PubliclyAccessible = false,
                AutoMinorVersionUpgrade = true,
                BackupRetention = Duration.Days(1),
                EnablePerformanceInsights = false,
                // The stack only lives for a deploy check, so `cdk destroy` removes the data
                // rather than leaving a final snapshot behind.
                RemovalPolicy = RemovalPolicy.DESTROY,
                DeleteAutomatedBackups = true,
                DeletionProtection = false,
            });

            Function api = new(this, "ApiFunction", new FunctionProps
            {
                Runtime = Runtime.DOTNET_10,
                Architecture = Architecture.ARM_64,
                // ASP.NET Core apps run as an executable assembly; the handler is its name.
                Handler = "LedgerApi",
                Code = Code.FromAsset(props.ApiAssetPath),
                MemorySize = 1024,
                Timeout = Duration.Seconds(15),
                Vpc = vpc,
                VpcSubnets = isolatedSubnets,
                SecurityGroups = [apiSecurityGroup],
                ReservedConcurrentExecutions = props.ApiReservedConcurrency,
                LogGroup = OneWeekLogGroup("ApiLogs"),
                Environment = new Dictionary<string, string>
                {
                    // No password: the app signs an IAM auth token for this user (see Program.cs).
                    // Each Lambda instance serves one request at a time, so a small pool suffices.
                    ["ConnectionStrings__Ledger"] =
                        $"Host={database.DbInstanceEndpointAddress};Port={DatabasePort};"
                        + $"Database={DatabaseName};Username={AppUser};SSL Mode=Require;Maximum Pool Size=2",
                    ["Database__UseIamAuthentication"] = "true",
                },
            });
            database.GrantConnect(api, AppUser);
            databaseSecurityGroup.AddIngressRule(apiSecurityGroup, Port.Tcp(DatabasePort), "API to PostgreSQL");

            Function migrator = new(this, "MigratorFunction", new FunctionProps
            {
                Runtime = Runtime.DOTNET_10,
                Architecture = Architecture.ARM_64,
                Handler = "LedgerApi.Migrator",
                Code = Code.FromAsset(props.MigratorAssetPath),
                MemorySize = 512,
                Timeout = Duration.Minutes(3),
                Vpc = vpc,
                VpcSubnets = isolatedSubnets,
                SecurityGroups = [migratorSecurityGroup],
                LogGroup = OneWeekLogGroup("MigratorLogs"),
                Environment = new Dictionary<string, string>
                {
                    ["LEDGER_DB_HOST"] = database.DbInstanceEndpointAddress,
                    ["LEDGER_DB_PORT"] = DatabasePort.ToString(),
                    ["LEDGER_DB_NAME"] = DatabaseName,
                    ["LEDGER_DB_ADMIN_USER"] = AdminUser,
                    // A CloudFormation dynamic reference, resolved at deploy time. The function
                    // can't call Secrets Manager itself without a NAT gateway or VPC endpoint.
                    ["LEDGER_DB_ADMIN_PASSWORD"] = database.Secret!
                        .SecretValueFromJson("password")
                        .UnsafeUnwrap(),
                },
            });
            databaseSecurityGroup.AddIngressRule(migratorSecurityGroup, Port.Tcp(DatabasePort), "Migrator to PostgreSQL");

            // Runs the migrator during `cdk deploy` whenever its code changes (i.e., whenever the
            // app or its migrations change), after the database exists and before the API function
            // is updated. A failed migration fails the deployment and rolls the stack back.
            _ = new Trigger(this, "MigrateOnDeploy", new TriggerProps
            {
                Handler = migrator,
                ExecuteAfter = [database],
                ExecuteBefore = [api],
                Timeout = Duration.Minutes(3),
            });

            // Every route requires a SigV4-signed request from an IAM principal allowed to call
            // execute-api:Invoke on this API, so the API isn't reachable anonymously.
            var httpApi = new HttpApi(this, "HttpApi", new HttpApiProps
            {
                ApiName = "ledger-api",
                DefaultIntegration = new HttpLambdaIntegration("ApiIntegration", api),
                DefaultAuthorizer = new HttpIamAuthorizer(),
                CreateDefaultStage = false,
            });
            HttpStage stage = httpApi.AddStage("DefaultStage", new HttpStageOptions
            {
                StageName = "$default",
                AutoDeploy = true,
                Throttle = new ThrottleSettings { RateLimit = 20, BurstLimit = 40 },
                // One JSON line per request, including the IAM caller, as an audit trail.
                AccessLogSettings = new StageAccessLogSettings(
                    new LogGroupLogDestination(OneWeekLogGroup("ApiAccessLogs")),
                    AccessLogFormat.Custom(
                        """{"requestId":"$context.requestId","time":"$context.requestTime","ip":"$context.identity.sourceIp","caller":"$context.identity.userArn","route":"$context.routeKey","path":"$context.path","status":"$context.status","latencyMs":"$context.responseLatency","integrationError":"$context.integrationErrorMessage"}"""
                    )
                ),
            });

            if (props.InvokerRoleName is { } invokerRoleName)
            {
                IRole invoker = Role.FromRoleName(this, "InvokerRole", invokerRoleName, new FromRoleNameOptions
                {
                    Mutable = true,
                });
                invoker.AddToPrincipalPolicy(new PolicyStatement(new PolicyStatementProps
                {
                    Actions = ["execute-api:Invoke"],
                    Resources = [httpApi.ArnForExecuteApi("*", "/*", "$default")],
                }));
            }

            _ = new CfnOutput(this, "ApiUrl", new CfnOutputProps
            {
                Value = stage.Url,
                Description = "LedgerAPI base URL. Requests must be signed with SigV4 (service execute-api).",
            });
        }

        /// <summary>
        /// A function's security group, allowing egress to PostgreSQL only. The rule is written
        /// into the group itself: CDK would otherwise add it as a separate resource and leave the
        /// group with no inline egress, and a group created that way keeps EC2's default
        /// allow-all egress rule.
        /// </summary>
        private SecurityGroup FunctionSecurityGroup(string id, string description, IVpc vpc, SecurityGroup database)
        {
            var group = new SecurityGroup(this, id, new SecurityGroupProps
            {
                Vpc = vpc,
                Description = description,
                AllowAllOutbound = false,
            });
            ((CfnSecurityGroup)group.Node.DefaultChild!).AddPropertyOverride(
                "SecurityGroupEgress",
                new[]
                {
                    new Dictionary<string, object>
                    {
                        ["IpProtocol"] = "tcp",
                        ["FromPort"] = DatabasePort,
                        ["ToPort"] = DatabasePort,
                        ["DestinationSecurityGroupId"] = database.SecurityGroupId,
                        ["Description"] = "PostgreSQL",
                    },
                }
            );
            return group;
        }

        private LogGroup OneWeekLogGroup(string id) =>
            new(this, id, new LogGroupProps
            {
                Retention = RetentionDays.ONE_WEEK,
                RemovalPolicy = RemovalPolicy.DESTROY,
            });
    }

    /// <summary>
    /// <see cref="IAccessLogSettings"/> is a jsii interface without a generated props class, so
    /// it's implemented here.
    /// </summary>
    internal sealed class StageAccessLogSettings(IAccessLogDestination destination, AccessLogFormat format)
        : DeputyBase, IAccessLogSettings
    {
        public IAccessLogDestination Destination => destination;

        public AccessLogFormat? Format => format;
    }
}
