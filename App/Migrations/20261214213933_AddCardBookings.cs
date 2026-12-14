using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace App.Migrations
{
    /// <inheritdoc />
    public partial class AddCardBookings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<byte>(
                name: "PaymentMethod",
                table: "Bookings",
                type: "smallint",
                nullable: false,
                defaultValue: (byte)0);

            migrationBuilder.AddColumn<Guid>(
                name: "SubmissionId",
                table: "Bookings",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "CardCharges",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    BookingId = table.Column<Guid>(type: "uuid", nullable: false),
                    SavedCardId = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    Amount = table.Column<decimal>(type: "numeric(16,8)", precision: 16, scale: 8, nullable: false),
                    IntentId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    State = table.Column<byte>(type: "smallint", nullable: false),
                    DeclineCode = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    DeclineMessage = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    CapturedAmount = table.Column<decimal>(type: "numeric(16,8)", precision: 16, scale: 8, nullable: false),
                    DeclineEmailSentAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    NextAttemptAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ReconcileAttempts = table.Column<int>(type: "integer", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CardCharges", x => x.Id);
                    table.ForeignKey(
                        name: "FK_CardCharges_Bookings_BookingId",
                        column: x => x.BookingId,
                        principalTable: "Bookings",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_CardCharges_SavedCards_SavedCardId",
                        column: x => x.SavedCardId,
                        principalTable: "SavedCards",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "TicketDeletionJobs",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ObjectKey = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    Attempts = table.Column<int>(type: "integer", nullable: false),
                    LastError = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    NextAttemptAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    DoneAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    Generation = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TicketDeletionJobs", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Bookings_SubmissionId",
                table: "Bookings",
                column: "SubmissionId");

            migrationBuilder.CreateIndex(
                name: "IX_CardCharges_BookingId_Live",
                table: "CardCharges",
                column: "BookingId",
                unique: true,
                filter: "\"State\" IN (0, 1, 3, 5, 6)");

            migrationBuilder.CreateIndex(
                name: "IX_CardCharges_IntentId",
                table: "CardCharges",
                column: "IntentId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_CardCharges_SavedCardId",
                table: "CardCharges",
                column: "SavedCardId");

            migrationBuilder.CreateIndex(
                name: "IX_CardCharges_State_NextAttemptAt",
                table: "CardCharges",
                columns: new[] { "State", "NextAttemptAt" });

            migrationBuilder.CreateIndex(
                name: "IX_CardCharges_UserId_DeclineEmailSentAt",
                table: "CardCharges",
                columns: new[] { "UserId", "DeclineEmailSentAt" });

            migrationBuilder.CreateIndex(
                name: "IX_TicketDeletionJobs_DoneAt",
                table: "TicketDeletionJobs",
                column: "DoneAt");

            migrationBuilder.CreateIndex(
                name: "IX_TicketDeletionJobs_ObjectKey",
                table: "TicketDeletionJobs",
                column: "ObjectKey",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "CardCharges");

            migrationBuilder.DropTable(
                name: "TicketDeletionJobs");

            migrationBuilder.DropIndex(
                name: "IX_Bookings_SubmissionId",
                table: "Bookings");

            migrationBuilder.DropColumn(
                name: "PaymentMethod",
                table: "Bookings");

            migrationBuilder.DropColumn(
                name: "SubmissionId",
                table: "Bookings");
        }
    }
}
