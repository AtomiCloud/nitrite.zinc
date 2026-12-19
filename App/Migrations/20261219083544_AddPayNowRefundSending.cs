using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace App.Migrations
{
    /// <inheritdoc />
    public partial class AddPayNowRefundSending : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "EmailClaimUntil",
                table: "PayNowRefunds",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ManualReference",
                table: "PayNowRefunds",
                type: "character varying(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "NextAttemptAt",
                table: "PayNowRefunds",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "PayableAt",
                table: "PayNowRefunds",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "SendingSince",
                table: "PayNowRefunds",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "SendingUntil",
                table: "PayNowRefunds",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "SettledAt",
                table: "PayNowRefunds",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "Version",
                table: "PayNowRefunds",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            // refunds recorded before this column existed: payable at once, except a Terminated one (3), which waits
            // for KTMB's confirmation; a Settled (2) / ManuallyPaid (5) one gets its last update as settle time
            migrationBuilder.Sql(
                "UPDATE \"PayNowRefunds\" SET \"PayableAt\" = \"CreatedAt\" WHERE \"Reason\" <> 3;");
            // a Terminated one whose KTMB cancellation was already confirmed (the outbox no longer republishes it)
            migrationBuilder.Sql(
                "UPDATE \"PayNowRefunds\" r SET \"PayableAt\" = c.\"ConfirmedAt\" FROM \"BookingCancellations\" c " +
                "WHERE r.\"Reason\" = 3 AND r.\"PayableAt\" IS NULL AND c.\"Id\" = r.\"BookingId\" AND c.\"ConfirmedAt\" IS NOT NULL;");
            migrationBuilder.Sql(
                "UPDATE \"PayNowRefunds\" SET \"SettledAt\" = \"UpdatedAt\" WHERE \"Status\" IN (2, 5);");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "EmailClaimUntil",
                table: "PayNowRefunds");

            migrationBuilder.DropColumn(
                name: "ManualReference",
                table: "PayNowRefunds");

            migrationBuilder.DropColumn(
                name: "NextAttemptAt",
                table: "PayNowRefunds");

            migrationBuilder.DropColumn(
                name: "PayableAt",
                table: "PayNowRefunds");

            migrationBuilder.DropColumn(
                name: "SendingSince",
                table: "PayNowRefunds");

            migrationBuilder.DropColumn(
                name: "SendingUntil",
                table: "PayNowRefunds");

            migrationBuilder.DropColumn(
                name: "SettledAt",
                table: "PayNowRefunds");

            migrationBuilder.DropColumn(
                name: "Version",
                table: "PayNowRefunds");
        }
    }
}
