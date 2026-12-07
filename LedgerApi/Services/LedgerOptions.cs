namespace LedgerApi.Services
{
    /// <summary>
    /// Tunables for posting to the ledger, bound from the <c>Ledger</c> configuration section.
    /// </summary>
    public sealed class LedgerOptions
    {
        public const string SectionName = "Ledger";

        /// <summary>
        /// How long a post waits in PostgreSQL's lock queue for the account row before giving up
        /// with <see cref="PostResult.Busy"/> (HTTP 503).
        /// </summary>
        public TimeSpan LockTimeout { get; set; } = TimeSpan.FromSeconds(2);
    }
}
