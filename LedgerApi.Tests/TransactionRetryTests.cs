using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using LedgerApi.Contracts.Requests;
using LedgerApi.Contracts.Responses;
using LedgerApi.Data;
using LedgerApi.Domain;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace LedgerApi.Tests;

public class TransactionRetryTests(LedgerApiFactory factory) : IClassFixture<LedgerApiFactory>
{
    [Fact]
    public async Task Post_retries_after_account_lock_collision_and_creates_one_transaction()
    {
        var collision = new ReleaseLockOnCollision();
        using var host = factory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            services.AddDbContext<LedgerDbContext>(options => options.AddInterceptors(collision))
        ));
        using var client = host.CreateClient();
        using var created = await client.PostAsJsonAsync(
            "/accounts/",
            new CreateAccountRequest("TestAccount", "CAD")
        );
        created.EnsureSuccessStatusCode();
        var account = await created.Content.ReadFromJsonAsync<AccountResponse>();
        Assert.NotNull(account);

        await using var blocker = new NpgsqlConnection(factory.ConnectionString);
        await blocker.OpenAsync();
        await using var write = await blocker.BeginTransactionAsync();
        await using var command = new NpgsqlCommand(
            """SELECT "Id" FROM "Accounts" WHERE "Id" = $1 FOR UPDATE""",
            blocker,
            write
        );
        command.Parameters.Add(new NpgsqlParameter { Value = account.Id });
        Assert.Equal(account.Id, await command.ExecuteScalarAsync());
        collision.Release = ct => write.RollbackAsync(ct);

        using var req = new HttpRequestMessage(HttpMethod.Post, $"/accounts/{account.Id}/transactions")
        {
            Content = JsonContent.Create(
                new PostTransactionRequest(TransactionType.Charge, 10_000, "CAD", null)
            ),
        };
        req.Headers.Add("Idempotency-Key", "retry-1");

        using var res = await client.SendAsync(req);
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        Assert.Equal(1, collision.Count);

        using var list = await client.GetAsync($"/accounts/{account.Id}/transactions");
        list.EnsureSuccessStatusCode();
        var transactions = await list.Content.ReadFromJsonAsync<List<TransactionResponse>>();
        Assert.NotNull(transactions);
        Assert.Single(transactions);
    }

    private sealed class ReleaseLockOnCollision : DbCommandInterceptor
    {
        public Func<CancellationToken, Task> Release { get; set; } = _ => Task.CompletedTask;
        public int Count { get; private set; }

        public override async Task CommandFailedAsync(
            DbCommand command,
            CommandErrorEventData eventData,
            CancellationToken cancellationToken = default
        )
        {
            if (eventData.Exception is PostgresException { SqlState: PostgresErrorCodes.LockNotAvailable })
            {
                Count++;
                await Release(cancellationToken);
            }
        }
    }
}
