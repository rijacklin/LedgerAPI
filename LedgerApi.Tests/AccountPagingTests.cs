using System.Net;
using System.Net.Http.Json;
using LedgerApi.Contracts.Requests;
using LedgerApi.Contracts.Responses;

namespace LedgerApi.Tests;

/// <summary>
/// Integration tests for keyset paging of <c>GET /accounts</c>. The fixture gives this class its
/// own database, so the only accounts present are the ones these tests create.
/// </summary>
public class AccountPagingTests(LedgerApiFactory factory) : IClassFixture<LedgerApiFactory>
{
    private readonly HttpClient _client = factory.CreateClient();

    /// <summary>
    /// Following <c>nextCursor</c> walks every account exactly once, in name order, and the last
    /// page has no cursor.
    /// </summary>
    [Fact]
    public async Task Pages_follow_cursor_in_name_order()
    {
        // two accounts share a name, so the id tie-break is exercised
        string[] names = ["Charlie", "Alpha", "Bravo", "Alpha", "Delta"];
        foreach (string name in names)
        {
            using HttpResponseMessage created = await _client.PostAsJsonAsync(
                "/accounts/",
                new CreateAccountRequest(name, "CAD")
            );
            created.EnsureSuccessStatusCode();
        }

        List<AccountResponse> seen = [];
        string? cursor = null;
        int pages = 0;
        do
        {
            string url = cursor is null
                ? "/accounts?limit=2"
                : $"/accounts?limit=2&cursor={Uri.EscapeDataString(cursor)}";
            PageResponse<AccountResponse>? page = await _client.GetFromJsonAsync<
                PageResponse<AccountResponse>
            >(url);
            Assert.NotNull(page);
            Assert.InRange(page.Items.Count, 1, 2);
            seen.AddRange(page.Items);
            cursor = page.NextCursor;
            pages++;
        } while (cursor is not null);

        Assert.Equal(3, pages);
        Assert.Equal(names.Order(), seen.Select(a => a.Name));
        Assert.Equal(seen.Count, seen.DistinctBy(a => a.Id).Count());
    }

    /// <summary>
    /// A cursor that was not issued by the API is rejected with 400.
    /// </summary>
    [Fact]
    public async Task Invalid_cursor_returns_400()
    {
        using HttpResponseMessage res = await _client.GetAsync("/accounts?cursor=not-a-cursor");
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
    }

    /// <summary>
    /// A limit outside 1..200 is rejected with 400.
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(201)]
    public async Task Out_of_range_limit_returns_400(int limit)
    {
        using HttpResponseMessage res = await _client.GetAsync($"/accounts?limit={limit}");
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
    }
}
