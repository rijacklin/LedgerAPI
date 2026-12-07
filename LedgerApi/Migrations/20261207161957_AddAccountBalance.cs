using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LedgerApi.Migrations
{
    /// <inheritdoc />
    public partial class AddAccountBalance : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<long>(
                name: "Balance",
                table: "Accounts",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);

            // Backfill stored balances from existing ledger entries: charges add, refunds and payouts subtract.
            migrationBuilder.Sql("""
                UPDATE "Accounts" AS a
                SET "Balance" = t.balance
                FROM (
                    SELECT "AccountId",
                           SUM(CASE "Type" WHEN 'Charge' THEN "Amount_Amount" ELSE -"Amount_Amount" END)::bigint AS balance
                    FROM "Transactions"
                    GROUP BY "AccountId"
                ) AS t
                WHERE a."Id" = t."AccountId";
                """);

            migrationBuilder.CreateIndex(
                name: "IX_Accounts_Name_Id",
                table: "Accounts",
                columns: new[] { "Name", "Id" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Accounts_Name_Id",
                table: "Accounts");

            migrationBuilder.DropColumn(
                name: "Balance",
                table: "Accounts");
        }
    }
}
