namespace LedgerApi.Contracts.Responses
{
    /// <summary>
    /// One page of a keyset-paginated list. Pass <see cref="NextCursor"/> back as the <c>cursor</c>
    /// query parameter to fetch the next page; it is null on the last page.
    /// </summary>
    public record PageResponse<T>(IReadOnlyList<T> Items, string? NextCursor);
}
