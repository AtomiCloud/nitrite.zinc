using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace App.Migrations
{
    /// <inheritdoc />
    public partial class AddCardRefunds : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "BookingCancellations",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ConfirmedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    LastPublishedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    Publishes = table.Column<int>(type: "integer", nullable: false),
                    NextPublishAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_BookingCancellations", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "CardRefunds",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    CardChargeId = table.Column<Guid>(type: "uuid", nullable: false),
                    BookingId = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    Amount = table.Column<decimal>(type: "numeric(16,8)", precision: 16, scale: 8, nullable: false),
                    Status = table.Column<byte>(type: "smallint", nullable: false),
                    AirwallexRefundId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    Arn = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    FailureReason = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    EmailSentAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    NextAttemptAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    Attempts = table.Column<int>(type: "integer", nullable: false),
                    RequestedAmount = table.Column<decimal>(type: "numeric(16,8)", precision: 16, scale: 8, nullable: true),
                    KtmbAttemptId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    KtmbConfirmedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    Generation = table.Column<int>(type: "integer", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CardRefunds", x => x.Id);
                    table.ForeignKey(
                        name: "FK_CardRefunds_Bookings_BookingId",
                        column: x => x.BookingId,
                        principalTable: "Bookings",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_CardRefunds_CardCharges_CardChargeId",
                        column: x => x.CardChargeId,
                        principalTable: "CardCharges",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_BookingCancellations_ConfirmedAt_CreatedAt",
                table: "BookingCancellations",
                columns: ["ConfirmedAt", "CreatedAt"]);

            migrationBuilder.CreateIndex(
                name: "IX_CardRefunds_AirwallexRefundId",
                table: "CardRefunds",
                column: "AirwallexRefundId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_CardRefunds_BookingId",
                table: "CardRefunds",
                column: "BookingId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_CardRefunds_CardChargeId",
                table: "CardRefunds",
                column: "CardChargeId");

            migrationBuilder.CreateIndex(
                name: "IX_CardRefunds_Status_UpdatedAt",
                table: "CardRefunds",
                columns: ["Status", "UpdatedAt"]);

            migrationBuilder.CreateIndex(
                name: "IX_CardRefunds_UserId",
                table: "CardRefunds",
                column: "UserId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "BookingCancellations");

            migrationBuilder.DropTable(
                name: "CardRefunds");
        }
    }
}
