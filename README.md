# <b>LedgerAPI</b>
[![.NET requirement][dotnet-requirement]](https://dotnet.microsoft.com/download/dotnet/10.0)
[![ASP.NET Core][aspnet-core]](https://learn.microsoft.com/aspnet/core)

| Package     | LedgerAPI                                                       |
| ----------- | -----------                                                     |
| Build       | [![CI](https://github.com/rijacklin/LedgerAPI/actions/workflows/ci.yml/badge.svg)](https://github.com/rijacklin/LedgerAPI/actions/workflows/ci.yml) |
| AWS deploy  | [![AWS deploy check](https://github.com/rijacklin/LedgerAPI/actions/workflows/aws-deploy-check.yml/badge.svg)](https://github.com/rijacklin/LedgerAPI/actions/workflows/aws-deploy-check.yml) |
| Source      | https://github.com/rijacklin/LedgerAPI                          |
| Stack       | C#, ASP.NET Core, Entity Framework Core, PostgreSQL, xUnit, AWS CDK |
| AWS         | Lambda, API Gateway, RDS, VPC, IAM, CloudFormation, CloudWatch  |
| Keywords    | ledger, payments, idempotency, REST, API, accounting, serverless, infrastructure as code |

[dotnet-requirement]: https://img.shields.io/badge/.NET-10.0-512BD4
[aspnet-core]: https://img.shields.io/badge/ASP.NET%20Core-10.0-512BD4

LedgerAPI is a reference implementation of an append-only ledger for payments, built with C#, ASP.NET Core, and PostgreSQL, and deployed to AWS. Accounts receive charges, refunds, and payouts through an API modelled on [Stripe's idempotency keys](https://stripe.com/blog/idempotency): a client can safely retry any request, and two requests for the same account can never both spend the same money.

<br/>

___________

## Highlights

- **Safe retries:** Every transaction carries an idempotency key, so retrying a request never charges twice.
- **Correct under concurrency:** Requests for the same account are processed one at a time with PostgreSQL row locks, so business rules always see the latest balance.
- **Money done right:** Amounts are whole numbers of cents (or yen, etc.) in a value object that refuses to mix currencies or overflow silently.
- **Tested against a real database:** Integration tests run the whole app against throwaway PostgreSQL databases in Docker, including lock contention and concurrent retries.
- **Infrastructure as code on AWS:** AWS Lambda, API Gateway, Amazon RDS, and a private VPC, defined with the AWS CDK in C#. Every build checks the infrastructure against AWS security best practices with cdk-nag.
- **CI/CD with no stored keys:** GitHub Actions builds and tests every change. A deploy check workflow deploys the whole stack to AWS, tests it, and tears it down again, signing in through OIDC.

## Architecture

```mermaid
flowchart LR
    client([Client]) -- "IAM-signed HTTPS" --> apigw[API Gateway]
    subgraph vpc [Private VPC with no internet access]
        api[Lambda: ASP.NET Core API]
        migrator[Lambda: database migrations]
        db[(RDS PostgreSQL)]
    end
    apigw --> api
    api -- "IAM auth" --> db
    migrator --> db
    gha[GitHub Actions] -- OIDC --> cdk[AWS CDK and CloudFormation]
    cdk -. deploys .-> apigw
    cdk -. deploys .-> vpc
```

Locally, the same app runs against PostgreSQL in Docker and serves a small web dashboard.

## Documentation

| Doc | What's in it |
| --- | ------------ |
| [API](docs/api.md) | Endpoints, and how idempotent requests behave |
| [Design decisions](docs/design-decisions.md) | The problem, decision, and tradeoff behind each major choice, what's out of scope, and where to find it in the code |
| [Development](docs/development.md) | Running the app and its tests locally, and configuration |
| [AWS deployment](docs/aws-deployment.md) | The CDK stacks, the deploy check workflow, and one-time setup |

## Quick start

Install the .NET 10 SDK and start Docker, then run:

```bash
docker compose up -d --wait
dotnet run --project LedgerApi
```

Open the dashboard at [http://localhost:5052](http://localhost:5052). See [Development](docs/development.md) for running the tests.
