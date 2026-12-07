# Development

[← Back to the README](../README.md)

## Run it

Install the .NET 10 SDK and start Docker. Run these commands from the repository root.

```bash
docker compose up -d --wait
dotnet run --project LedgerApi
```

Open the dashboard at [http://localhost:5052](http://localhost:5052). The Compose database listens on port 5432 on the local machine and persists in a named Docker volume, and the Development connection string matches its credentials.

Outside Development, migrations aren't applied at startup, so several instances can start at once and the app doesn't need rights to change the schema. Apply them as a deployment step instead (e.g., with a migration bundle):

```bash
dotnet ef migrations bundle --project LedgerApi --output efbundle
./efbundle --connection "<connection string>"
```

## Run the tests

Start Docker and install Node.js 22+ (the infrastructure tests run the AWS CDK), then run:

```bash
dotnet test
```

The integration tests start their own PostgreSQL container with Testcontainers; the Compose database isn't needed.

## Configuration

| Setting | Default | Description |
| ------- | ------- | ----------- |
| `ConnectionStrings:Ledger` | Compose database (Development only) | PostgreSQL connection string. Required; the app fails at startup without it. |
| `Ledger:LockTimeout` | `00:00:02` | How long a post waits for an account's row lock before returning `503`. |
| `Database:MigrateOnStartup` | `true` in Development, otherwise `false` | Applies EF Core migrations when the app starts. |
| `Database:UseIamAuthentication` | `false` | Signs in to RDS with an IAM auth token generated from the app's AWS credentials. The connection string then has no password and needs `SSL Mode=Require`. |

Settings can also be supplied as environment variables (e.g., `ConnectionStrings__Ledger`).
