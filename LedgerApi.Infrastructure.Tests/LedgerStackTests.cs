using System.Text.Json;
using static LedgerApi.Infrastructure.Tests.SynthesizedApp;

namespace LedgerApi.Infrastructure.Tests
{
    /// <summary>
    /// Guards the security properties of LedgerStack, so a later change can't quietly make
    /// something public, unencrypted, or reachable from the internet.
    /// </summary>
    public sealed class LedgerStackTests(SynthesizedApp app) : IClassFixture<SynthesizedApp>
    {
        private readonly JsonElement _template = app.Ledger;

        [Fact]
        public void Database_IsPrivateEncryptedAndUsesIamAuthentication()
        {
            JsonElement database = Assert.Single(Resources(_template, "AWS::RDS::DBInstance"));
            JsonElement properties = Properties(database);

            Assert.False(properties.GetProperty("PubliclyAccessible").GetBoolean());
            Assert.True(properties.GetProperty("StorageEncrypted").GetBoolean());
            Assert.True(properties.GetProperty("EnableIAMDatabaseAuthentication").GetBoolean());
        }

        [Fact]
        public void Network_HasNoRouteToOrFromTheInternet()
        {
            Assert.Empty(Resources(_template, "AWS::EC2::InternetGateway"));
            Assert.Empty(Resources(_template, "AWS::EC2::NatGateway"));
            Assert.Empty(Resources(_template, "AWS::EC2::EIP"));
            Assert.Empty(Resources(_template, "AWS::EC2::VPCEndpoint"));
        }

        [Fact]
        public void SecurityGroups_OnlyAllowPostgresBetweenFunctionsAndDatabase()
        {
            List<JsonElement> groups = [.. Resources(_template, "AWS::EC2::SecurityGroup")];
            Assert.Equal(3, groups.Count);

            foreach (JsonElement group in groups)
            {
                // An omitted egress property means EC2's default allow-all egress rule stays.
                JsonElement egress = Properties(group).GetProperty("SecurityGroupEgress");
                foreach (JsonElement rule in egress.EnumerateArray())
                {
                    bool isNoTrafficPlaceholder =
                        rule.TryGetProperty("CidrIp", out JsonElement cidr) && cidr.GetString() == "255.255.255.255/32";
                    bool isPostgresToGroup =
                        rule.GetProperty("FromPort").GetInt32() == 5432
                        && rule.GetProperty("ToPort").GetInt32() == 5432
                        && rule.TryGetProperty("DestinationSecurityGroupId", out _);
                    Assert.True(isNoTrafficPlaceholder || isPostgresToGroup, $"Unexpected egress rule: {rule}");
                }
            }

            List<JsonElement> ingress = [.. Resources(_template, "AWS::EC2::SecurityGroupIngress")];
            Assert.Equal(2, ingress.Count);
            Assert.All(ingress, rule =>
            {
                JsonElement properties = Properties(rule);
                Assert.Equal(5432, properties.GetProperty("FromPort").GetInt32());
                Assert.Equal(5432, properties.GetProperty("ToPort").GetInt32());
                Assert.True(properties.TryGetProperty("SourceSecurityGroupId", out _));
                Assert.False(properties.TryGetProperty("CidrIp", out _));
            });
        }

        [Fact]
        public void Api_RequiresIamAuthorizationOnEveryRoute()
        {
            List<JsonElement> routes = [.. Resources(_template, "AWS::ApiGatewayV2::Route")];

            Assert.NotEmpty(routes);
            Assert.All(routes, route =>
                Assert.Equal("AWS_IAM", Properties(route).GetProperty("AuthorizationType").GetString())
            );
        }

        [Fact]
        public void Api_HasAccessLogsAndThrottling()
        {
            JsonElement stage = Properties(Assert.Single(Resources(_template, "AWS::ApiGatewayV2::Stage")));

            Assert.True(stage.TryGetProperty("AccessLogSettings", out _));
            Assert.True(stage.GetProperty("DefaultRouteSettings").GetProperty("ThrottlingRateLimit").GetDouble() > 0);
        }

        [Fact]
        public void Functions_HaveNoPublicUrlsAndOnlyApiGatewayMayInvokeTheApi()
        {
            Assert.Empty(Resources(_template, "AWS::Lambda::Url"));

            JsonElement permission = Properties(Assert.Single(Resources(_template, "AWS::Lambda::Permission")));
            Assert.Equal("apigateway.amazonaws.com", permission.GetProperty("Principal").GetString());
            Assert.True(permission.TryGetProperty("SourceArn", out _));
        }

        [Fact]
        public void InvokerRole_CanOnlyCallThisApi()
        {
            JsonElement policy = Assert.Single(
                Resources(_template, "AWS::IAM::Policy"),
                p => Properties(p)
                    .GetProperty("Roles")
                    .EnumerateArray()
                    .Any(r => r.ValueKind == JsonValueKind.String && r.GetString() == InvokerRoleName)
            );
            JsonElement statement = Assert.Single(
                Properties(policy).GetProperty("PolicyDocument").GetProperty("Statement").EnumerateArray()
            );

            Assert.Equal("execute-api:Invoke", statement.GetProperty("Action").GetString());
            Assert.Contains("/$default/*/*", statement.GetProperty("Resource").ToString());
        }
    }
}
