using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace App.Migrations
{
    /// <inheritdoc />
    public partial class AddPayNowOrders : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<decimal>(
                name: "PayNowShare",
                table: "Bookings",
                type: "numeric(16,8)",
                precision: 16,
                scale: 8,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "PayNowOrders",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    Amount = table.Column<decimal>(type: "numeric(16,8)", precision: 16, scale: 8, nullable: false),
                    Currency = table.Column<string>(type: "character varying(3)", maxLength: 3, nullable: false),
                    Status = table.Column<byte>(type: "smallint", nullable: false),
                    IntentId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    ClientSecret = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: true),
                    QrCode = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: true),
                    QrPageUrl = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: true),
                    ExpiresAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    PaidAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    PaidAmount = table.Column<decimal>(type: "numeric(16,8)", precision: 16, scale: 8, nullable: true),
                    PayeeLegalName = table.Column<string>(type: "character varying(140)", maxLength: 140, nullable: false),
                    PayeePhone = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    ReceiptEmailSentAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ReceiptClaimUntil = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    LastCheckedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    OrphanIntentId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PayNowOrders", x => x.Id);
                    table.ForeignKey(
                        name: "FK_PayNowOrders_BookingSubmissions_Id",
                        column: x => x.Id,
                        principalTable: "BookingSubmissions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "PayNowRefunds",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    BookingId = table.Column<Guid>(type: "uuid", nullable: false),
                    OrderId = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    Amount = table.Column<decimal>(type: "numeric(16,8)", precision: 16, scale: 8, nullable: false),
                    Reason = table.Column<byte>(type: "smallint", nullable: false),
                    Status = table.Column<byte>(type: "smallint", nullable: false),
                    PayeeLegalName = table.Column<string>(type: "character varying(140)", maxLength: 140, nullable: false),
                    PayeePhone = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Generation = table.Column<int>(type: "integer", nullable: false),
                    TransferId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    FailureReason = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    Attempts = table.Column<int>(type: "integer", nullable: false),
                    EmailSentAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PayNowRefunds", x => x.Id);
                    table.ForeignKey(
                        name: "FK_PayNowRefunds_Bookings_BookingId",
                        column: x => x.BookingId,
                        principalTable: "Bookings",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_PayNowRefunds_PayNowOrders_OrderId",
                        column: x => x.OrderId,
                        principalTable: "PayNowOrders",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_PayNowOrders_IntentId",
                table: "PayNowOrders",
                column: "IntentId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PayNowOrders_Status_ExpiresAt",
                table: "PayNowOrders",
                columns: ["Status", "ExpiresAt"]);

            migrationBuilder.CreateIndex(
                name: "IX_PayNowOrders_UserId_CreatedAt",
                table: "PayNowOrders",
                columns: ["UserId", "CreatedAt"]);

            migrationBuilder.CreateIndex(
                name: "IX_PayNowRefunds_BookingId",
                table: "PayNowRefunds",
                column: "BookingId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PayNowRefunds_OrderId",
                table: "PayNowRefunds",
                column: "OrderId");

            migrationBuilder.CreateIndex(
                name: "IX_PayNowRefunds_Status_UpdatedAt",
                table: "PayNowRefunds",
                columns: ["Status", "UpdatedAt"]);

            migrationBuilder.CreateIndex(
                name: "IX_PayNowRefunds_UserId",
                table: "PayNowRefunds",
                column: "UserId");

            // a PayNow booking was paid up front like a wallet one: it earned its ticket, and collected its whole-cent
            // share of the QR charge (ticket + boost, PayNowShare). An unpaid one never completes, so it never reaches
            // a revenue query.
            migrationBuilder.Sql(@"DROP VIEW IF EXISTS ""BookingRevenue"";");
            migrationBuilder.Sql(
                @"CREATE VIEW ""BookingRevenue"" AS
                SELECT b.""Id"" AS ""BookingId"",
                  CASE WHEN b.""PaymentMethod"" IN (0, 2) THEN t.""Amount""
                       ELSE COALESCE(cc.""CapturedAmount"", 0) END AS ""Revenue"",
                  CASE WHEN b.""PaymentMethod"" = 2 AND b.""PayNowShare"" IS NOT NULL THEN b.""PayNowShare""
                       WHEN b.""PaymentMethod"" IN (0, 2)
                         THEN t.""Amount"" + CASE WHEN b.""Priority"" AND COALESCE(b.""PriorityFee"", 0) > 0 THEN b.""PriorityFee"" ELSE 0 END
                       ELSE COALESCE(cc.""CapturedAmount"", 0) END AS ""Collected""
                FROM ""Bookings"" b
                JOIN ""Transactions"" t ON t.""Id"" = b.""TransactionId""
                LEFT JOIN ""CardCharges"" cc ON cc.""BookingId"" = b.""Id"" AND cc.""State"" IN (6, 8);"
            );

            // booking_stats: a PayNow booking counts only once its order was PAID (an unpaid / expired QR is not demand)
            migrationBuilder.Sql(App.Modules.Bookings.Data.BookingStatsView.DropSql());
            migrationBuilder.Sql(App.Modules.Bookings.Data.BookingStatsView.CreateSql(payNow: true));
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(App.Modules.Bookings.Data.BookingStatsView.DropSql());
            migrationBuilder.Sql(App.Modules.Bookings.Data.BookingStatsView.CreateSql(payNow: false));
            migrationBuilder.Sql(@"DROP VIEW IF EXISTS ""BookingRevenue"";");
            migrationBuilder.Sql(
                @"CREATE VIEW ""BookingRevenue"" AS
                SELECT b.""Id"" AS ""BookingId"",
                  CASE WHEN b.""PaymentMethod"" = 0 THEN t.""Amount""
                       ELSE COALESCE(cc.""CapturedAmount"", 0) END AS ""Revenue"",
                  CASE WHEN b.""PaymentMethod"" = 0
                         THEN t.""Amount"" + CASE WHEN b.""Priority"" AND COALESCE(b.""PriorityFee"", 0) > 0 THEN b.""PriorityFee"" ELSE 0 END
                       ELSE COALESCE(cc.""CapturedAmount"", 0) END AS ""Collected""
                FROM ""Bookings"" b
                JOIN ""Transactions"" t ON t.""Id"" = b.""TransactionId""
                LEFT JOIN ""CardCharges"" cc ON cc.""BookingId"" = b.""Id"" AND cc.""State"" IN (6, 8);"
            );


            migrationBuilder.DropTable(
                name: "PayNowRefunds");

            migrationBuilder.DropTable(
                name: "PayNowOrders");

            migrationBuilder.DropColumn(
                name: "PayNowShare",
                table: "Bookings");
        }
    }
}
