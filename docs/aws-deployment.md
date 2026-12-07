# AWS deployment

[← Back to the README](../README.md)

The CDK app in [`LedgerApi.Infrastructure`](../LedgerApi.Infrastructure) defines two stacks:

| Stack | Contents |
| ----- | -------- |
| `LedgerStack` | VPC with two private subnets, RDS PostgreSQL, the API and migrator Lambda functions, and the HTTP API. |
| `LedgerGitHubDeployStack` | GitHub OIDC provider and the `ledger-github-deploy` role. Only jobs in this repository's `production` environment can assume the role, and it can only assume the CDK bootstrap roles. |

Every resource is tagged `project=ledger-api`. Synthesizing runs [cdk-nag](https://github.com/cdklabs/cdk-nag)'s AWS Solutions checks, so any finding fails the build unless it's acknowledged with a reason in [`LedgerStackAcknowledgments`](../LedgerApi.Infrastructure/LedgerStackAcknowledgments.cs). The tests in [`LedgerApi.Infrastructure.Tests`](../LedgerApi.Infrastructure.Tests) cover the rest (e.g., the database isn't public, every API route needs IAM auth, and security groups only allow PostgreSQL).

## Deploy check

The [AWS deploy check](../.github/workflows/aws-deploy-check.yml) workflow is started by hand from the Actions tab, and runs once it's approved for the `production` environment. It:

1. Deploys `LedgerStack`. Migrations run as part of the deploy.
2. Runs [`verify-deployment.sh`](../LedgerApi.Infrastructure/verify-deployment.sh), which checks that unsigned requests are refused, then creates an account, posts a charge, replays it, and checks the balance with signed requests.
3. Destroys the stack, even if an earlier step failed.

A run takes about 25 minutes, mostly creating and deleting the database.

## One-time setup

Install Node.js 22+ and the AWS CLI, and sign in to the target account (e.g., `aws configure sso`). Then, from `LedgerApi.Infrastructure`:

```bash
npm ci
npx cdk bootstrap
npx cdk deploy LedgerGitHubDeployStack
```

The last command prints `DeployRoleArn`. Then, in GitHub:

1. Set the repository's OIDC subject to use the owner and repository IDs. The deploy role trusts the IDs, which can't be reused if the repository is ever renamed or deleted:

   ```bash
   gh api --method PUT repos/rijacklin/LedgerAPI/actions/oidc/customization/sub \
     -F use_default=false -f "include_claim_keys[]=repository_owner_id" \
     -f "include_claim_keys[]=repository_id" -f "include_claim_keys[]=context"
   ```

2. Create a `production` environment (**Settings → Environments**) that only allows the `main` branch and needs your approval.
3. Add two variables to the environment: `AWS_DEPLOY_ROLE_ARN` (the `DeployRoleArn` output) and `AWS_REGION` (the region you bootstrapped, e.g., `ca-central-1`).

A fork deploys with its own IDs: pass `-c githubRepository=owner/name -c githubRepositoryId=<id> -c githubOwnerId=<id>` to the last `cdk` command.

## Deploying from a developer machine

```bash
npx cdk deploy LedgerStack
npx cdk destroy LedgerStack
```

The `app` command in [`cdk.json`](../LedgerApi.Infrastructure/cdk.json) publishes both Lambda packages for `linux-arm64` before synthesizing, so these are the only steps. Requests to the API have to be signed with SigV4 for the `execute-api` service (e.g., `curl --aws-sigv4`); `verify-deployment.sh` shows how. To cap API concurrency (and with it, database connections) on an account whose Lambda limit allows reserved concurrency, add `-c apiReservedConcurrency=5`.

`cdk destroy` deletes the database and its data. The GitHub stack and the CDK bootstrap stack can be destroyed the same way.
