namespace LedgerApi.Domain
{
    /// <summary>
    /// A ledger account holding transactions in a single currency.
    /// The balance is stored on the account and updated in the same database transaction that
    /// appends a ledger entry, while the account row is locked, so it always equals the sum of
    /// the account's signed transactions.
    /// </summary>
    public class Account
    {
        public Guid Id { get; set; }
        public required string Name { get; set; }
        public required string Currency { get; set; }
        public DateTimeOffset CreatedAt { get; set; }

        /// <summary>Current balance in minor units of <see cref="Currency"/>.</summary>
        public long Balance { get; private set; }

        /// <summary>
        /// Returns the current balance as <see cref="Money"/>.
        /// </summary>
        public Money GetBalance() => new(Balance, Currency);

        /// <summary>
        /// Applies a ledger entry's signed amount to the balance. Callers must hold the account's
        /// row lock and persist the entry in the same database transaction.
        /// </summary>
        public void Apply(LedgerTransaction transaction)
        {
            if (transaction.AccountId != Id)
            {
                throw new InvalidOperationException(
                    $"Transaction {transaction.Id} belongs to account {transaction.AccountId}, not {Id}."
                );
            }

            Balance = GetBalance().Add(LedgerRules.Signed(transaction.Type, transaction.Amount)).Amount;
        }
    }
}
