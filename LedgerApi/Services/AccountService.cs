using System.Buffers.Text;
using System.Text.Json;
using LedgerApi.Data;
using LedgerApi.Domain;
using Microsoft.EntityFrameworkCore;

namespace LedgerApi.Services
{
    /// <summary>
    /// One page of accounts and the cursor for the next page, if there is one.
    /// </summary>
    public sealed record AccountPage(IReadOnlyList<Account> Accounts, string? NextCursor);

    /// <summary>
    /// Creates, finds, and lists accounts.
    /// </summary>
    public class AccountService(LedgerDbContext context)
    {
        public const int DefaultPageSize = 50;
        public const int MaxPageSize = 200;

        /// <summary>
        /// Position of the last account on a page, in the (Name, Id) sort order.
        /// </summary>
        private sealed record Cursor(string Name, Guid Id);

        /// <summary>
        /// Creates and persists a new account with a zero balance.
        /// </summary>
        public async Task<Account> CreateAsync(string name, string currency, CancellationToken ct)
        {
            Account account = new()
            {
                Id = Guid.NewGuid(),
                Name = name,
                Currency = currency,
                CreatedAt = DateTimeOffset.UtcNow,
            };
            context.Accounts.Add(account);
            await context.SaveChangesAsync(ct);
            return account;
        }

        /// <summary>
        /// Returns the account, or null if it does not exist.
        /// </summary>
        public Task<Account?> FindAsync(Guid id, CancellationToken ct) =>
            context.Accounts.AsNoTracking().FirstOrDefaultAsync(a => a.Id == id, ct);

        /// <summary>
        /// Lists accounts ordered by name, then id, starting after <paramref name="cursor"/>.
        /// Keyset paging keeps each page an index seek on (Name, Id), however deep the page,
        /// and does not skip or repeat rows when accounts are created between requests.
        /// Returns null if the cursor is malformed.
        /// </summary>
        public async Task<AccountPage?> ListAsync(string? cursor, int limit, CancellationToken ct)
        {
            IQueryable<Account> query = context.Accounts.AsNoTracking();

            if (cursor is not null)
            {
                if (Decode(cursor) is not { } after)
                {
                    return null;
                }
                query = query.Where(a =>
                    string.Compare(a.Name, after.Name) > 0
                    || (a.Name == after.Name && a.Id.CompareTo(after.Id) > 0)
                );
            }

            // fetch one extra row to learn whether another page follows
            List<Account> rows = await query
                .OrderBy(a => a.Name)
                .ThenBy(a => a.Id)
                .Take(limit + 1)
                .ToListAsync(ct);

            if (rows.Count <= limit)
            {
                return new AccountPage(rows, null);
            }

            rows.RemoveAt(limit);
            Account last = rows[^1];
            return new AccountPage(rows, Encode(new Cursor(last.Name, last.Id)));
        }

        private static string Encode(Cursor cursor) =>
            Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(cursor));

        private static Cursor? Decode(string cursor)
        {
            try
            {
                Cursor? decoded = JsonSerializer.Deserialize<Cursor>(Base64Url.DecodeFromChars(cursor));
                // JSON can omit or null out the name even though the record declares it non-null
                return decoded is { Name: not null } ? decoded : null;
            }
            catch (Exception ex) when (ex is FormatException or JsonException)
            {
                return null;
            }
        }
    }
}
