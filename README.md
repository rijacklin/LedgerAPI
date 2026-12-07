# <b>LedgerAPI</b>
[![.NET requirement][dotnet-requirement]](https://dotnet.microsoft.com/download/dotnet/10.0)
[![ASP.NET Core][aspnet-core]](https://learn.microsoft.com/aspnet/core)

| Package     | LedgerAPI                                                       |
| ----------- | -----------                                                     |
| Build       | [![CI](https://github.com/rijacklin/LedgerAPI/actions/workflows/ci.yml/badge.svg)](https://github.com/rijacklin/LedgerAPI/actions/workflows/ci.yml) |
| Source      | https://github.com/rijacklin/LedgerAPI                          |
| Stack       | C#, ASP.NET Core, Entity Framework Core, PostgreSQL, xUnit      |
| Keywords    | ledger, payments, idempotency, REST, API, accounting            |

[dotnet-requirement]: https://img.shields.io/badge/.NET-10.0-512BD4
[aspnet-core]: https://img.shields.io/badge/ASP.NET%20Core-10.0-512BD4

LedgerAPI is a reference implementation of an append-only, transaction-processing ledger, built with ASP.NET Core and PostgreSQL. Accounts receive charges, refunds, and payouts through an idempotent `POST` endpoint modelled on [Stripe's idempotency keys](https://stripe.com/blog/idempotency): a client can retry any post safely, and concurrent posts to the same account are serialized so that business rules are always checked against committed state. A small web dashboard is served from the same app.

<br/>

___________

## Highlights

- **Idempotent posting:** Every `POST` to an account's transactions takes an `Idempotency-Key`, giving ["effectively-once" semantics](https://www.confluent.io/blog/exactly-once-semantics-are-possible-heres-how-apache-kafka-does-it/). See [`LedgerService.PostAsync`](LedgerApi/Services/LedgerService.cs) and [`IdempotencyTests`](LedgerApi.Tests/IdempotencyTests.cs).
- **Per-account serialization:** Posts lock the account row in PostgreSQL, so concurrent refunds and payouts can't both pass a check that only one of them should.
- **Money as a value object:** Amounts are integer minor units in a [`Money`](LedgerApi/Domain/Money.cs) [value object](https://martinfowler.com/eaaCatalog/money.html) that don't mix currencies and don't wrap integer overflow.
- **Rules as data:** Business rule violations are handled by returning fixed error codes (`422` problem details). See [`LedgerRules`](LedgerApi/Domain/LedgerRules.cs).
- **Full PostgreSQL integration testing:** Tests run through the entire app in a [Testcontainers](https://dotnet.testcontainers.org/) container against throwaway PostgreSQL databases, including lock contention, lock timeouts, and concurrent posts with the same key. See [`TransactionRetryTests`](LedgerApi.Tests/TransactionRetryTests.cs).
- **CI:** Every push to `main` and every pull request runs a Release build and the full test suite. See [`ci.yml`](.github/workflows/ci.yml).

## API

All amounts are integers in the minor units of the account's currency (e.g., cents for CAD).

| Method | Route | Description |
| ------ | ----- | ----------- |
| `GET`  | `/accounts?limit=&cursor=` | Lists accounts by name, one page at a time. Returns `{ items, nextCursor }`; pass `nextCursor` back as `cursor` for the next page. `limit` is 1–200 (default 50). |
| `POST` | `/accounts` | Creates an account in a given currency. |
| `GET`  | `/accounts/{id}/balance` | Returns the account's current balance. |
| `POST` | `/accounts/{id}/transactions` | Posts a charge, refund, or payout. Requires an `Idempotency-Key` header. |
| `GET`  | `/accounts/{id}/transactions` | Lists the account's transactions, oldest first. |

[`LedgerApi.http`](LedgerApi/LedgerApi.http) walks through each endpoint, including the replay and rule-violation cases.

## Idempotency

LedgerAPI follows the [Stripe model](https://docs.stripe.com/api/idempotent_requests) for idempotent requests: the client generates a key for each logical operation and sends it in the `Idempotency-Key` header, and every retry of that operation reuses the key.

`GET` routes don't change server state, so only `POST /accounts/{id}/transactions` needs idempotency handling:

| Request | Result |
| ------- | ------ |
| `POST` charge, key `k1` | `201 Created` |
| same request, key `k1` | `200 OK` with the original transaction; no duplicate is appended to the ledger. |
| different amount, key `k1` | `422`, `idempotency_key_reuse` |
| no `Idempotency-Key` header | `400 Bad Request` |
| account stays locked by other posts past the lock timeout | `503 Service Unavailable`; the client should retry with the same key. |

Replays make it safe to retry a request whose response was lost (e.g., when the network drops the `201 Created` after the charge was already recorded).

A unique index on account and idempotency key guarantees at most one ledger row per key. Each row also stores a SHA-256 fingerprint of the request it was posted with. When a key has already been used on the account, the API compares fingerprints: a match returns the original transaction with `200 OK`, and a mismatch is rejected with `422`, `idempotency_key_reuse`.

The replay check runs before the business rules. Otherwise, a retried refund of 60 against a charge of 100, whose first attempt already succeeded, would count its own earlier refund against itself, find only 40 remaining, and reject a retry that should have been replayed.

## Design decisions

### Modelling money

- **Problem:** Currencies have different minor units. CAD has cents, while JPY has no fractional unit. Floating-point types can't represent most decimal amounts exactly.
- **Decision:** Amounts are stored as whole numbers (`long`) of the currency's smallest unit, wrapped in a `Money` value object following *Patterns of Enterprise Application Architecture*. Arithmetic and comparisons between different currencies are rejected, and arithmetic is checked so an overflow throws an error.
- **Tradeoff:** The public field is named `amount` to match common payment APIs like [Stripe's](https://docs.stripe.com/currencies), and the contract documents that it's in minor units. In the code, this produces the slightly awkward `transaction.Amount.Amount`.

### Serializing writes per account

- **Problem:** Concurrent requests on the same account could both pass a refund or payout check before either records its transaction, or both try to record the same idempotency key.
- **Decision:** Each post takes a PostgreSQL row lock (`SELECT ... FOR UPDATE`) on the account and holds it through the idempotency check, the business rules, and the insert. A post that finds the account locked waits in PostgreSQL's lock queue, which serves waiters in arrival order, for at most `Ledger:LockTimeout`. If the unique index on account and idempotency key is ever violated anyway, the post resolves against the existing row as a replay or mismatch.
- **Tradeoff:** Writes to different accounts proceed concurrently, and writes to one account are processed one at a time. A post that waits longer than the lock timeout returns `503`, and the client can retry with the same idempotency key.

### Testing

- **Problem:** A ledger has to behave the same way on every retry and under contention, which is hard to confirm by hand and easy to fake with mocks.
- **Decision:** Unit tests cover `Money` and the ledger rules. Integration tests host the API in-process with `WebApplicationFactory`. Testcontainers starts one PostgreSQL container per test run, and each test fixture gets its own database in it, dropped when the fixture is disposed.
- **Tradeoff:** Running against a real server exercises migrations, the unique index, and row locking. The cost is slower tests and a dependency on Docker.

## Scope

The following are intentionally out of scope:

- **Authentication and authorization.** Every endpoint, and the dashboard, is open. A deployment would need an identity provider and per-account access control in front of it.
- **Currency conversion.** Each account holds a single currency, and amounts in different currencies can't be combined or compared.
- **Database-enforced immutability.** Append-only behaviour is only enforced by the API surface (there are no update or delete routes). The database has no permissions or triggers enforcing it. Accounts can't be closed or deleted.
- **Transaction history paging.** `GET /accounts/{id}/transactions` returns every transaction for the account; only the account list is paginated.

## Configuration

| Setting | Default | Description |
| ------- | ------- | ----------- |
| `ConnectionStrings:Ledger` | Compose database (Development only) | PostgreSQL connection string. Required; the app fails at startup without it. |
| `Ledger:LockTimeout` | `00:00:02` | How long a post waits for an account's row lock before returning `503`. |
| `Database:MigrateOnStartup` | `true` in Development, otherwise `false` | Applies EF Core migrations when the app starts. |

Settings can also be supplied as environment variables (e.g., `ConnectionStrings__Ledger`).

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

Start Docker, then run:

```bash
dotnet test
```

The integration tests start their own PostgreSQL container with Testcontainers; the Compose database isn't needed.
