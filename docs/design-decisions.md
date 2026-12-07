# Design decisions

[← Back to the README](../README.md)

Each decision is written up as the problem, the decision, and its tradeoff.

## Modelling money

- **Problem:** Currencies have different minor units. CAD has cents, while JPY has no fractional unit. Floating-point types can't represent most decimal amounts exactly.
- **Decision:** Amounts are stored as whole numbers (`long`) of the currency's smallest unit, wrapped in a `Money` value object following *Patterns of Enterprise Application Architecture*. Arithmetic and comparisons between different currencies are rejected, and arithmetic is checked so an overflow throws an error.
- **Tradeoff:** The public field is named `amount` to match common payment APIs like [Stripe's](https://docs.stripe.com/currencies), and the contract documents that it's in minor units. In the code, this produces the slightly awkward `transaction.Amount.Amount`.

## Serializing writes per account

- **Problem:** Concurrent requests on the same account could both pass a refund or payout check before either records its transaction, or both try to record the same idempotency key.
- **Decision:** Each post takes a PostgreSQL row lock (`SELECT ... FOR UPDATE`) on the account and holds it through the idempotency check, the business rules, and the insert. A post that finds the account locked waits in PostgreSQL's lock queue, which serves waiters in arrival order, for at most `Ledger:LockTimeout`. If the unique index on account and idempotency key is ever violated anyway, the post resolves against the existing row as a replay or mismatch.
- **Tradeoff:** Writes to different accounts proceed concurrently, and writes to one account are processed one at a time. A post that waits longer than the lock timeout returns `503`, and the client can retry with the same idempotency key.

## Testing

- **Problem:** A ledger has to behave the same way on every retry and under contention, which is hard to confirm by hand and easy to fake with mocks.
- **Decision:** Unit tests cover `Money` and the ledger rules. Integration tests host the API in-process with `WebApplicationFactory`. Testcontainers starts one PostgreSQL container per test run, and each test fixture gets its own database in it, dropped when the fixture is disposed.
- **Tradeoff:** Running against a real server exercises migrations, the unique index, and row locking. The cost is slower tests and a dependency on Docker.

## Deploying to AWS

- **Problem:** The API needs a repeatable way to run on AWS that doesn't leave anything running or open to the public.
- **Decision:** The same app from the repo runs in AWS Lambda and talks to a live PostgreSQL database in Amazon RDS. Both are sandboxed from the open internet, and the API signs in to the database with its AWS IAM credentials, so this project doesn't need any kind of `.env` or stored password. API Gateway only accepts requests signed with IAM credentials, so the API isn't public either. DB migrations run in a separate Lambda function, which the AWS Cloud Development Kit (CDK) triggers on every deploy before the new API code goes live. The API's database user can only read and add records (and update account balances), so it can't change or delete past transactions. A GitHub Actions workflow deploys the whole stack, tests it, and tears it down again in one run.
- **Tradeoff:** Some AWS services a production setup would use are left out to keep things simple:
  - Without a NAT Gateway or VPC endpoints, the migration function can't reach AWS Secrets Manager. It gets the database admin password when it's deployed instead, so anyone who can view the function's settings in the AWS console can see it while the stack is up.
  - Without RDS Proxy, each running copy of the API opens its own database connections. API Gateway throttling keeps the total number down.
  - The first request after the API has been idle for a few minutes takes a second or two longer while Lambda starts it up.
  - RDS runs as a single instance (no Multi-AZ) with one day of backups, and `cdk destroy` deletes it without a final snapshot.

## Scope

The following are intentionally out of scope:

- **Authentication and authorization.** Locally, every endpoint, and the dashboard, is open. On AWS, API Gateway only accepts requests signed by IAM users and roles in the account, but there's no per-account access control.
- **Currency conversion.** Each account holds a single currency, and amounts in different currencies can't be combined or compared.
- **Database-enforced immutability.** Locally, append-only behaviour is only enforced by the API surface (there are no update or delete routes). On AWS, the API's database role can't update or delete transactions, but there are no triggers enforcing it for other roles. Accounts can't be closed or deleted.
- **Transaction history paging.** `GET /accounts/{id}/transactions` returns every transaction for the account; only the account list is paginated.

## Where to look in the code

| Topic | Code |
| ----- | ---- |
| Idempotent posting and row locking | [`LedgerService.PostAsync`](../LedgerApi/Services/LedgerService.cs), [`IdempotencyTests`](../LedgerApi.Tests/IdempotencyTests.cs) |
| Lock contention, lock timeouts, and concurrent posts with the same key | [`TransactionRetryTests`](../LedgerApi.Tests/TransactionRetryTests.cs) |
| Money as a value object | [`Money`](../LedgerApi/Domain/Money.cs), [`MoneyTests`](../LedgerApi.Tests/MoneyTests.cs) |
| Business rules and their error codes | [`LedgerRules`](../LedgerApi/Domain/LedgerRules.cs), [`LedgerRulesTests`](../LedgerApi.Tests/LedgerRulesTests.cs) |
| AWS infrastructure | [`LedgerStack`](../LedgerApi.Infrastructure/LedgerStack.cs), [`LedgerStackTests`](../LedgerApi.Infrastructure.Tests/LedgerStackTests.cs) |
| Migrations on deploy | [`MigrationFunction`](../LedgerApi.Migrator/MigrationFunction.cs) |
