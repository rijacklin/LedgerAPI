using System.ComponentModel.DataAnnotations;
using LedgerApi.Contracts.Requests;
using LedgerApi.Contracts.Responses;
using LedgerApi.Domain;
using LedgerApi.Services;
using Microsoft.AspNetCore.Mvc;

namespace LedgerApi.Controllers
{
    /// <summary>
    /// HTTP endpoints for creating accounts, posting transactions, and reading balances and history.
    /// </summary>
    [Route("accounts")]
    [ApiController]
    public class AccountsController(AccountService accounts, LedgerService ledger) : ControllerBase
    {
        public const int MaxIdempotencyKeyLength = 255;

        /// <summary>
        /// Lists accounts ordered by name, one page at a time. Pass the previous page's
        /// <c>nextCursor</c> as <paramref name="cursor"/> to continue.
        /// </summary>
        [HttpGet]
        public async Task<ActionResult<PageResponse<AccountResponse>>> GetAccounts(
            [FromQuery] string? cursor,
            [FromQuery, Range(1, AccountService.MaxPageSize)] int limit = AccountService.DefaultPageSize,
            CancellationToken ct = default
        )
        {
            if (await accounts.ListAsync(cursor, limit, ct) is not { } page)
            {
                return Problem("The cursor is not valid.", statusCode: 400);
            }

            return new PageResponse<AccountResponse>(
                page.Accounts.Select(AccountResponse.From).ToList(),
                page.NextCursor
            );
        }

        /// <summary>
        /// Creates a new account in the given currency.
        /// </summary>
        [HttpPost]
        public async Task<ActionResult<AccountResponse>> Create(
            [FromBody] CreateAccountRequest accountDto,
            CancellationToken ct
        )
        {
            Account account = await accounts.CreateAsync(accountDto.Name, accountDto.Currency, ct);

            return CreatedAtAction(
                nameof(GetBalance),
                new { id = account.Id },
                AccountResponse.From(account)
            );
        }

        /// <summary>
        /// Returns the account's current balance.
        /// </summary>
        [HttpGet("{id:guid}/balance")]
        public async Task<ActionResult<BalanceResponse>> GetBalance(Guid id, CancellationToken ct)
        {
            if (await accounts.FindAsync(id, ct) is not { } account)
            {
                return NotFound();
            }

            return new BalanceResponse(account.Id, account.Currency, account.Balance);
        }

        /// <summary>
        /// Posts a charge, refund, or payout to an account. Requires an Idempotency-Key header.
        /// Returns 201 for a new transaction, 200 for a replay of an earlier request, 404 if the account
        /// does not exist, 422 if a business rule is violated or the key was reused with a different payload,
        /// and 503 if the account stayed locked by other posts past the lock timeout; retry with the same Idempotency-Key.
        /// </summary>
        [HttpPost("{id:guid}/transactions")]
        public async Task<IActionResult> PostTransaction(
            Guid id,
            [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
            PostTransactionRequest req,
            CancellationToken ct
        )
        {
            if (string.IsNullOrWhiteSpace(idempotencyKey))
            {
                return Problem("Idempotency-Key header is required.", statusCode: 400);
            }
            // Same limit as Stripe. Longer keys would bloat the unique index, and past ~2.7 KB
            // PostgreSQL can't index them at all.
            if (idempotencyKey.Length > MaxIdempotencyKeyLength)
            {
                return Problem(
                    $"Idempotency-Key must be at most {MaxIdempotencyKeyLength} characters.",
                    statusCode: 400
                );
            }

            PostResult result = await ledger.PostAsync(id, idempotencyKey, req, ct);

            return result switch
            {
                PostResult.Created c => CreatedAtAction(
                    nameof(GetTransactions),
                    new { id },
                    TransactionResponse.From(c.Transaction)
                ),
                PostResult.Busy => Problem(
                    detail: "The account is busy with other posts; retry with the same Idempotency-Key.",
                    statusCode: 503,
                    title: "Account busy"
                ),
                PostResult.Replayed r => Ok(TransactionResponse.From(r.Transaction)),
                PostResult.AccountNotFound => NotFound(),
                PostResult.Rejected re => Problem(
                    detail: re.Violation.Message,
                    statusCode: 422,
                    title: "Business rule violation",
                    extensions: new Dictionary<string, object?> { ["code"] = re.Violation.Code }
                ),
                PostResult.KeyReuseMismatch => Problem(
                    detail: "Idempotency-Key was already used with a different request.",
                    statusCode: 422,
                    title: "Idempotency key reuse",
                    extensions: new Dictionary<string, object?>
                    {
                        ["code"] = "idempotency_key_reuse",
                    }
                ),
                _ => throw new InvalidOperationException(
                    $"Unhandled PostResult: {result.GetType().Name}"
                ),
            };
        }

        /// <summary>
        /// Returns the account's transactions, oldest first.
        /// </summary>
        [HttpGet("{id:guid}/transactions")]
        public async Task<ActionResult<List<TransactionResponse>>> GetTransactions(
            Guid id,
            CancellationToken ct
        )
        {
            if (await ledger.GetTransactionsAsync(id, ct) is not { } transactions)
            {
                return NotFound();
            }

            return transactions.Select(TransactionResponse.From).ToList();
        }
    }
}
