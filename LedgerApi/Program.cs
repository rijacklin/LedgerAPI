using LedgerApi.Data;
using LedgerApi.Services;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

// Add services to the container.
builder.Services.AddControllers();

// Learn more about configuring OpenAPI at https://aka.ms/aspnet/openapi
builder.Services.AddOpenApi();

// Retrieve connection string and register Db context.
var connectionString = builder.Configuration.GetConnectionString("Ledger")
    ?? throw new InvalidOperationException("Configure ConnectionStrings:Ledger for PostgreSQL.");
builder.Services.AddDbContext<LedgerDbContext>(ctx => ctx.UseNpgsql(connectionString));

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
