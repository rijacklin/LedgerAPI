using System.Data;
using System.Security.Cryptography;
using System.Text;
using LedgerApi.Contracts.Requests;
using LedgerApi.Data;
using LedgerApi.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;

namespace LedgerApi.Services
{
    /// <summary>
    /// Outcome of posting a transaction. Closed set: callers should handle every case.
    /// </summary>
    public abstract record PostResult
    {
        private PostResult() { }

        public sealed record Created(LedgerTransaction Transaction) : PostResult;

        public sealed record Busy : PostResult;

        /// <summary>The idempotency key and payload matched an earlier request; returns the original.</summary>
        public sealed record Replayed(LedgerTransaction Transaction) : PostResult;

        public sealed record AccountNotFound : PostResult;

        public sealed record Rejected(RuleViolation Violation) : PostResult;

        /// <summary>The idempotency key was already used with a different payload.</summary>
        public sealed record KeyReuseMismatch : PostResult;
    }

    public class LedgerService(LedgerDbContext context, IOptions<LedgerOptions> options)
    {
        private const string IdempotencyIndex = "IX_Transactions_AccountId_IdempotencyKey";

        /// <summary>
        /// A validated post request, carried between the steps of <see cref="PostAsync"/>.
        /// </summary>
        private readonly record struct PostCommand(
            Guid AccountId,
            string IdempotencyKey,
            TransactionType Type,
            Money Amount,
            Guid? OriginalTransactionId,
            string RequestHash
        );

        /// <summary>
        /// Posts a charge, refund, or payout to an account. Idempotency is enforced using a key.
        /// Retrying a request with the same idempotency key and identical payload returns the original transaction.
        /// Reusing the key with a different payload is rejected.
        /// </summary>
        /// <remarks>
        /// Each post runs in its own database transaction and holds the account's row lock from the
        /// idempotency check through the insert, so concurrent posts to one account are serialized by
        /// PostgreSQL's lock queue. A post that cannot get the lock within
        /// <see cref="LedgerOptions.LockTimeout"/> returns <see cref="PostResult.Busy"/>.
        /// The transaction is started manually, so EF Core's retrying execution strategy
        /// (<c>EnableRetryOnFailure</c>) must stay off, or this must be wrapped in
        /// <c>Database.CreateExecutionStrategy().ExecuteAsync(...)</c>.
        /// </remarks>
        public async Task<PostResult> PostAsync(
            Guid accountId,
            string idempotencyKey,
            PostTransactionRequest req,
            CancellationToken ct
        )
        {
            if (req.Type is not { } type)
            {
                return new PostResult.Rejected(
                    new RuleViolation("type_required", "Transaction type is required.")
                );
            }

            Money requestedAmount = new(req.Amount, req.Currency);
            if (LedgerRules.CheckAmount(requestedAmount) is { } amountViolation)
            {
                return new PostResult.Rejected(amountViolation);
            }

            PostCommand command = new(
                accountId,
                idempotencyKey,
                type,
                requestedAmount,
                OriginalIdFor(type, req),
                // fingerprint of the payload, used to tell a true replay from key reuse
                Fingerprint(type, req)
            );

            try
            {
                return await PostLockedAsync(command, ct);
            }
            catch (Exception ex) when (IsLockTimeout(ex))
            {
                // lock_timeout expired while queued behind another post to this account
                context.ChangeTracker.Clear();
                return new PostResult.Busy();
            }
            catch (DbUpdateException ex)
                when (ex.InnerException is PostgresException
                    {
                        SqlState: PostgresErrorCodes.UniqueViolation,
                        ConstraintName: IdempotencyIndex,
                    })
            {
                // Defence in depth: the account lock should make this unreachable, but if another
                // writer inserted this key first, resolve against its row instead of failing.
                context.ChangeTracker.Clear();
                if (
                    await FindExistingTransactionAsync(
                        command.AccountId,
                        command.IdempotencyKey,
                        command.RequestHash,
                        ct
                    ) is
                    { } concurrentResult
                )
                {
                    return concurrentResult;
                }
                throw;
            }
        }

        /// <summary>
        /// Locks the account row, then replays, rejects, or records the transaction and updates the
        /// stored balance, all in one database transaction.
        /// </summary>
        private async Task<PostResult> PostLockedAsync(PostCommand command, CancellationToken ct)
        {
            await using var write = await context.Database.BeginTransactionAsync(
                IsolationLevel.ReadCommitted,
                ct
            );

            // Wait in PostgreSQL's lock queue for at most LockTimeout. set_config(..., true) is
            // transaction-scoped, like SET LOCAL, but accepts a bound parameter.
            string lockTimeout = $"{(long)options.Value.LockTimeout.TotalMilliseconds}ms";
            await context.Database.ExecuteSqlAsync(
                $"SELECT set_config('lock_timeout', {lockTimeout}, true)",
                ct
            );

            // Serialize writes to this account so rule checks see the latest committed state.
            // ToListAsync (not SingleOrDefaultAsync) keeps EF from wrapping the locking query in a subquery.
            var lockedAccounts = await context
                .Accounts.FromSql(
                    $"""SELECT * FROM "Accounts" WHERE "Id" = {command.AccountId} FOR UPDATE"""
                )
                .ToListAsync(ct);
            Account? account = lockedAccounts.SingleOrDefault();
            if (account is null)
            {
                return new PostResult.AccountNotFound();
            }

            // replay existing transaction for this key; after account lookup, before rule checks so retries skip them
            if (
                await FindExistingTransactionAsync(
                    command.AccountId,
                    command.IdempotencyKey,
                    command.RequestHash,
                    ct
                ) is
                { } existing
            )
            {
                return existing;
            }

            // request currency must match the account's currency
            if (LedgerRules.CheckCurrency(account.Currency, command.Amount) is { } currencyViolation)
            {
                return new PostResult.Rejected(currencyViolation);
            }

            // type-specific rules (refund limits, payout vs. balance)
            if (await CheckTypeRulesAsync(command, account, ct) is { } violation)
            {
                return new PostResult.Rejected(violation);
            }

            // build the new ledger entry, apply it to the stored balance, and persist both
            LedgerTransaction transaction = new()
            {
                Id = Guid.NewGuid(),
                AccountId = command.AccountId,
                Type = command.Type,
                Amount = command.Amount,
                OriginalTransactionId = command.OriginalTransactionId,
                IdempotencyKey = command.IdempotencyKey,
                RequestHash = command.RequestHash,
                CreatedAt = DateTimeOffset.UtcNow,
            };
            account.Apply(transaction);
            context.Transactions.Add(transaction);
            await context.SaveChangesAsync(ct);
            await write.CommitAsync(ct);
            return new PostResult.Created(transaction);
        }

        /// <summary>
        /// Returns the account's transactions, oldest first, or null if the account does not exist.
        /// </summary>
        public async Task<List<LedgerTransaction>?> GetTransactionsAsync(
            Guid accountId,
            CancellationToken ct
        )
        {
            if (!await context.Accounts.AnyAsync(a => a.Id == accountId, ct))
            {
                return null;
            }

            return await context
                .Transactions.Where(t => t.AccountId == accountId)
                .OrderBy(t => t.CreatedAt)
                .ThenBy(t => t.Id)
                .AsNoTracking()
                .ToListAsync(ct);
        }

        /// <summary>
        /// Returns the rule violation specific to the transaction type, if any.
        /// </summary>
        private async Task<RuleViolation?> CheckTypeRulesAsync(
            PostCommand command,
            Account account,
            CancellationToken ct
        ) =>
            command.Type switch
            {
                TransactionType.Charge => LedgerRules.CheckCharge(account.GetBalance(), command.Amount),
                TransactionType.Refund => await CheckRefundAsync(command, account, ct),
                TransactionType.Payout => LedgerRules.CheckPayout(account.GetBalance(), command.Amount),
                _ => throw new ArgumentOutOfRangeException(
                    nameof(command),
                    command.Type,
                    $"Transaction type, {command.Type}, not found."
                ),
            };

        /// <summary>
        /// Checks that the original charge exists on this account and that this refund plus earlier refunds don't exceed it.
        /// Returns a rule violation, if any.
        /// </summary>
        private async Task<RuleViolation?> CheckRefundAsync(
            PostCommand command,
            Account account,
            CancellationToken ct
        )
        {
            // refunds require a corresponding original transaction
            if (command.OriginalTransactionId is not { } originalId)
            {
                return new RuleViolation("original_required", "Original transaction required.");
            }

            LedgerTransaction? original = await context
                .Transactions.AsNoTracking()
                .FirstOrDefaultAsync(x => x.AccountId == account.Id && x.Id == originalId, ct);

            long refundedSoFar = await context
                .Transactions.Where(t =>
                    t.AccountId == account.Id
                    && t.Type == TransactionType.Refund
                    && t.OriginalTransactionId == originalId
                )
                .SumAsync(t => t.Amount.Amount, ct);

            return LedgerRules.CheckRefund(
                original,
                account.Id,
                new Money(refundedSoFar, account.Currency),
                command.Amount
            );
        }

        /// <summary>
        /// Resolves a previously posted transaction for this idempotency key, if any: a replay when the
        /// request matches, a mismatch when the key was reused with a different payload.
        /// </summary>
        private async Task<PostResult?> FindExistingTransactionAsync(
            Guid accountId,
            string idempotencyKey,
            string requestHash,
            CancellationToken ct
        )
        {
            LedgerTransaction? existing = await context
                .Transactions.AsNoTracking()
                .FirstOrDefaultAsync(
                    x => x.AccountId == accountId && x.IdempotencyKey == idempotencyKey,
                    ct
                );

            if (existing is null)
            {
                return null;
            }

            return existing.RequestHash == requestHash
                ? new PostResult.Replayed(existing)
                : new PostResult.KeyReuseMismatch();
        }

        /// <summary>
        /// True if the exception is PostgreSQL's lock_timeout (55P03). Npgsql classes 55P03 as transient,
        /// so EF Core's default (non-retrying) execution strategy wraps it in an
        /// <see cref="InvalidOperationException"/> suggesting EnableRetryOnFailure; this unwraps one level.
        /// </summary>
        private static bool IsLockTimeout(Exception ex) =>
            (ex as PostgresException ?? ex.InnerException as PostgresException) is
            {
                SqlState: PostgresErrorCodes.LockNotAvailable,
            };

        /// <summary>
        /// Only refunds reference an original transaction; it is ignored for other types.
        /// Shared by <see cref="PostCommand"/> and <see cref="Fingerprint"/> so the two cannot disagree.
        /// </summary>
        private static Guid? OriginalIdFor(TransactionType type, PostTransactionRequest req) =>
            type == TransactionType.Refund ? req.OriginalTransactionId : null;

        /// <summary>
        /// Generates a canonical hash to fingerprint the transaction.
        /// </summary>
        private static string Fingerprint(TransactionType type, PostTransactionRequest req)
        {
            Guid? original = OriginalIdFor(type, req);
            string canonical = $"{type}|{req.Amount}|{req.Currency}|{original}";
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
        }
    }
}
