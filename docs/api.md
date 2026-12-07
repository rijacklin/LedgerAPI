# API

[← Back to the README](../README.md)

All amounts are integers in the minor units of the account's currency (e.g., cents for CAD).

| Method | Route | Description |
| ------ | ----- | ----------- |
| `GET`  | `/accounts?limit=&cursor=` | Lists accounts by name, one page at a time. Returns `{ items, nextCursor }`; pass `nextCursor` back as `cursor` for the next page. `limit` is 1–200 (default 50). |
| `POST` | `/accounts` | Creates an account in a given currency. |
| `GET`  | `/accounts/{id}/balance` | Returns the account's current balance. |
| `POST` | `/accounts/{id}/transactions` | Posts a charge, refund, or payout. Requires an `Idempotency-Key` header. |
| `GET`  | `/accounts/{id}/transactions` | Lists the account's transactions, oldest first. |

[`LedgerApi.http`](../LedgerApi/LedgerApi.http) walks through each endpoint, including the replay and rule-violation cases.

## Idempotency

LedgerAPI follows the [Stripe model](https://docs.stripe.com/api/idempotent_requests) for idempotent requests: the client generates a key for each logical operation and sends it in the `Idempotency-Key` header, and every retry of that operation reuses the key.

`GET` routes don't change server state, so only `POST /accounts/{id}/transactions` needs idempotency handling:

| Request | Result |
| ------- | ------ |
| `POST` charge, key `k1` | `201 Created` |
| same request, key `k1` | `200 OK` with the original transaction; no duplicate is appended to the ledger. |
| different amount, key `k1` | `422`, `idempotency_key_reuse` |
| no `Idempotency-Key` header, or a key longer than 255 characters | `400 Bad Request` |
| account stays locked by other posts past the lock timeout | `503 Service Unavailable`; the client should retry with the same key. |

Replays make it safe to retry a request whose response was lost (e.g., when the network drops the `201 Created` after the charge was already recorded).

A unique index on account and idempotency key guarantees at most one ledger row per key. Each row also stores a SHA-256 fingerprint of the request it was posted with. When a key has already been used on the account, the API compares fingerprints: a match returns the original transaction with `200 OK`, and a mismatch is rejected with `422`, `idempotency_key_reuse`.

The replay check runs before the business rules. Otherwise, a retried refund of 60 against a charge of 100, whose first attempt already succeeded, would count its own earlier refund against itself, find only 40 remaining, and reject a retry that should have been replayed.
