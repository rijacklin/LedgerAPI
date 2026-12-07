using System.Net;
using System.Net.Http.Json;
using LedgerApi.Contracts.Requests;
using LedgerApi.Contracts.Responses;
using LedgerApi.Domain;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Npgsql;

namespace LedgerApi.Tests;

/// <summary>
/// Integration tests for posts that contend for an account's row lock: they queue behind the
/// holder, give up with 503 after the lock timeout, and never record a key twice.
/// </summary>
public class TransactionRetryTests(LedgerApiFactory factory) : IClassFixture<LedgerApiFactory>
{
    /// <summary>
    /// A post that finds the account locked waits in PostgreSQL's lock queue and succeeds as soon as
    /// the lock is released, creating exactly one transaction.
    /// </summary>
    [Fact]
    public async Task Post_waits_for_account_lock_then_creates_one_transaction()
    {
        using HttpClient client = factory.CreateClient();
        Guid accountId = await CreateAccountAsync(client);

        await using var blocker = await LockAccountAsync(accountId);

        Task<HttpResponseMessage> posting = PostChargeAsync(client, accountId, "wait-1");

        // release only once the post is actually queued on the row lock
        await WaitForLockWaiterAsync(blocker.Pid);
        await blocker.Transaction.RollbackAsync();

        using HttpResponseMessage res = await posting;
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        Assert.Single(await GetTransactionsAsync(client, accountId));
    }

    /// <summary>
    /// A post that cannot get the lock within the lock timeout returns 503, records nothing, and
    /// succeeds when retried with the same key after the lock is released.
    /// </summary>
    [Fact]
    public async Task Post_returns_503_when_account_stays_locked_and_retry_succeeds()
    {
        using WebApplicationFactory<Program> host = factory.WithWebHostBuilder(builder =>
            builder.UseSetting("Ledger:LockTimeout", "00:00:00.200")
        );
        using HttpClient client = host.CreateClient();
        Guid accountId = await CreateAccountAsync(client);

        await using (var blocker = await LockAccountAsync(accountId))
        {
            using HttpResponseMessage busy = await PostChargeAsync(client, accountId, "busy-1");
            Assert.Equal(HttpStatusCode.ServiceUnavailable, busy.StatusCode);
            Assert.Empty(await GetTransactionsAsync(client, accountId));
        }

        using HttpResponseMessage retried = await PostChargeAsync(client, accountId, "busy-1");
        Assert.Equal(HttpStatusCode.Created, retried.StatusCode);
        Assert.Single(await GetTransactionsAsync(client, accountId));
    }

    /// <summary>
    /// Concurrent posts with the same key are serialized by the account lock: one creates the
    /// transaction and the rest replay it.
    /// </summary>
    [Fact]
    public async Task Concurrent_posts_with_same_key_create_one_transaction()
    {
        using HttpClient client = factory.CreateClient();
        Guid accountId = await CreateAccountAsync(client);

        HttpResponseMessage[] responses = await Task.WhenAll(
            Enumerable.Range(0, 8).Select(_ => PostChargeAsync(client, accountId, "same-key"))
        );
        try
        {
            Assert.Single(responses, r => r.StatusCode == HttpStatusCode.Created);
            Assert.All(
                responses,
                r => Assert.Contains(r.StatusCode, new[] { HttpStatusCode.Created, HttpStatusCode.OK })
            );
            Assert.Single(await GetTransactionsAsync(client, accountId));

            BalanceResponse? balance = await client.GetFromJsonAsync<BalanceResponse>(
                $"/accounts/{accountId}/balance"
            );
            Assert.Equal(10_000, balance?.Balance);
        }
        finally
        {
            foreach (HttpResponseMessage response in responses)
            {
                response.Dispose();
            }
        }
    }

    /// <summary>
    /// An open connection holding <c>FOR UPDATE</c> on one account row until rolled back or disposed.
    /// </summary>
    private sealed record AccountLock(NpgsqlConnection Connection, NpgsqlTransaction Transaction)
        : IAsyncDisposable
    {
        public int Pid => Connection.ProcessID;

        public async ValueTask DisposeAsync()
        {
            await Transaction.DisposeAsync();
            await Connection.DisposeAsync();
        }
    }

    private async Task<AccountLock> LockAccountAsync(Guid accountId)
    {
        var connection = new NpgsqlConnection(factory.ConnectionString);
        await connection.OpenAsync();
        NpgsqlTransaction transaction = await connection.BeginTransactionAsync();
        await using var command = new NpgsqlCommand(
            """SELECT "Id" FROM "Accounts" WHERE "Id" = $1 FOR UPDATE""",
            connection,
            transaction
        );
        command.Parameters.Add(new NpgsqlParameter { Value = accountId });
        Assert.Equal(accountId, await command.ExecuteScalarAsync());
        return new AccountLock(connection, transaction);
    }

    /// <summary>
    /// Polls until some backend in this database is waiting on a lock held by <paramref name="blockerPid"/>.
    /// </summary>
    private async Task WaitForLockWaiterAsync(int blockerPid)
    {
        await using var connection = new NpgsqlConnection(factory.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND $1 = ANY(pg_blocking_pids(pid))",
            connection
        );
        command.Parameters.Add(new NpgsqlParameter { Value = blockerPid });

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while ((long)(await command.ExecuteScalarAsync(timeout.Token))! == 0)
        {
            await Task.Delay(20, timeout.Token);
        }
    }

    private static async Task<Guid> CreateAccountAsync(HttpClient client)
    {
        using HttpResponseMessage created = await client.PostAsJsonAsync(
            "/accounts/",
            new CreateAccountRequest("TestAccount", "CAD")
        );
        created.EnsureSuccessStatusCode();
        AccountResponse? account = await created.Content.ReadFromJsonAsync<AccountResponse>();
        Assert.NotNull(account);
        return account.Id;
    }

    private static Task<HttpResponseMessage> PostChargeAsync(
        HttpClient client,
        Guid accountId,
        string idempotencyKey
    )
    {
        var req = new HttpRequestMessage(HttpMethod.Post, $"/accounts/{accountId}/transactions")
        {
            Content = JsonContent.Create(
                new PostTransactionRequest(TransactionType.Charge, 10_000, "CAD", null)
            ),
        };
        req.Headers.Add("Idempotency-Key", idempotencyKey);
        return client.SendAsync(req);
    }

    private static async Task<List<TransactionResponse>> GetTransactionsAsync(
        HttpClient client,
        Guid accountId
    )
    {
        List<TransactionResponse>? transactions = await client.GetFromJsonAsync<
            List<TransactionResponse>
        >($"/accounts/{accountId}/transactions");
        Assert.NotNull(transactions);
        return transactions;
    }
}
