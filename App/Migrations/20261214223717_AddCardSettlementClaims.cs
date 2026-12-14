using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace App.Migrations
{
    /// <inheritdoc />
    public partial class AddCardSettlementClaims : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_CardCharges_BookingId_Live",
                table: "CardCharges");

            migrationBuilder.AddColumn<bool>(
                name: "ReleasePending",
                table: "CardCharges",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateIndex(
                name: "IX_CardCharges_BookingId_Live",
                table: "CardCharges",
                column: "BookingId",
                unique: true,
                filter: "\"State\" IN (0, 1, 3, 5, 6, 9)");

            // ONE shared revenue rule for every booking and P&L total: a wallet booking earned its price; a card
            // booking earned what was actually CAPTURED (a refused capture earned nothing, a captured boost earned
            // the boost). Collected adds the priority fee for wallet bookings; a card charge already includes it.
            migrationBuilder.Sql(
                @"CREATE VIEW ""BookingRevenue"" AS
                SELECT b.""Id"" AS ""BookingId"",
                  CASE WHEN b.""PaymentMethod"" = 0 THEN t.""Amount""
                       ELSE GREATEST(COALESCE(cc.""CapturedAmount"", 0)
                         - CASE WHEN b.""Priority"" AND COALESCE(b.""PriorityFee"", 0) > 0 THEN b.""PriorityFee"" ELSE 0 END, 0) END AS ""Revenue"",
                  CASE WHEN b.""PaymentMethod"" = 0
                         THEN t.""Amount"" + CASE WHEN b.""Priority"" AND COALESCE(b.""PriorityFee"", 0) > 0 THEN b.""PriorityFee"" ELSE 0 END
                       ELSE COALESCE(cc.""CapturedAmount"", 0) END AS ""Collected""
                FROM ""Bookings"" b
                JOIN ""Transactions"" t ON t.""Id"" = b.""TransactionId""
                LEFT JOIN ""CardCharges"" cc ON cc.""BookingId"" = b.""Id"" AND cc.""State"" IN (6, 8);"
            );
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"DROP VIEW IF EXISTS ""BookingRevenue"";");

            migrationBuilder.DropIndex(
                name: "IX_CardCharges_BookingId_Live",
                table: "CardCharges");

            migrationBuilder.DropColumn(
                name: "ReleasePending",
                table: "CardCharges");

            migrationBuilder.CreateIndex(
                name: "IX_CardCharges_BookingId_Live",
                table: "CardCharges",
                column: "BookingId",
                unique: true,
                filter: "\"State\" IN (0, 1, 3, 5, 6)");
        }
    }
}
