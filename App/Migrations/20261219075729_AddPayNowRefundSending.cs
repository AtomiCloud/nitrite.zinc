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
                name: "SettledAt",
                table: "PayNowRefunds",
                type: "timestamp with time zone",
                nullable: true);

            // refunds recorded before this column existed: payable at once, except a Terminated one (3), which waits
            // for KTMB's confirmation; a Settled (2) / ManuallyPaid (5) one gets its last update as settle time
            migrationBuilder.Sql(
                "UPDATE \"PayNowRefunds\" SET \"PayableAt\" = \"CreatedAt\" WHERE \"Reason\" <> 3;");
            migrationBuilder.Sql(
                "UPDATE \"PayNowRefunds\" SET \"SettledAt\" = \"UpdatedAt\" WHERE \"Status\" IN (2, 5);");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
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
                name: "SettledAt",
                table: "PayNowRefunds");
        }
    }
}
