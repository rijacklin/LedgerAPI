using Amazon.RDS.Util;
using LedgerApi.Data;
using LedgerApi.Services;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

// Add services to the container.
builder.Services.AddControllers();

// When running in AWS Lambda, API Gateway HTTP API events are translated into ASP.NET Core
// requests. Outside Lambda (locally, in tests) this is a no-op and Kestrel serves as usual.
builder.Services.AddAWSLambdaHosting(LambdaEventSource.HttpApi);

// Learn more about configuring OpenAPI at https://aka.ms/aspnet/openapi
builder.Services.AddOpenApi();

// Retrieve connection string and register Db context.
var connectionString = builder.Configuration.GetConnectionString("Ledger")
    ?? throw new InvalidOperationException("Configure ConnectionStrings:Ledger for PostgreSQL.");
bool useIamAuthentication = builder.Configuration.GetValue<bool>("Database:UseIamAuthentication");
builder.Services.AddDbContext<LedgerDbContext>(ctx =>
    ctx.UseNpgsql(
        connectionString,
        npgsql =>
        {
            if (useIamAuthentication)
            {
                // RDS IAM authentication: the password is a short-lived token signed locally with
                // the function's IAM credentials, so no database password is stored or fetched.
                // Tokens are valid for 15 minutes and only checked when a connection is opened.
                npgsql.ConfigureDataSource(dataSource =>
                    dataSource.UsePeriodicPasswordProvider(
                        async (settings, _) =>
                            await RDSAuthTokenGenerator.GenerateAuthTokenAsync(
                                settings.Host,
                                settings.Port,
                                settings.Username
                            ),
                        successRefreshInterval: TimeSpan.FromMinutes(10),
                        failureRefreshInterval: TimeSpan.FromSeconds(5)
                    )
                );
            }
        }
    )
);

builder.Services.Configure<LedgerOptions>(builder.Configuration.GetSection(LedgerOptions.SectionName));
builder.Services.AddScoped<AccountService>();
builder.Services.AddScoped<LedgerService>();

var app = builder.Build();

// Applying migrations at startup is convenient locally and in tests, but in production several
// instances could start at once and the app would need DDL rights. There, run a migration bundle
// (`dotnet ef migrations bundle`) as a deployment step instead.
if (app.Configuration.GetValue<bool>("Database:MigrateOnStartup"))
{
    using var scope = app.Services.CreateScope();
    scope.ServiceProvider.GetRequiredService<LedgerDbContext>().Database.Migrate();
}

// Configure the HTTP request pipeline.
if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

app.UseHttpsRedirection();

app.UseFileServer();

app.UseAuthorization();

app.MapControllers();

app.Run();
