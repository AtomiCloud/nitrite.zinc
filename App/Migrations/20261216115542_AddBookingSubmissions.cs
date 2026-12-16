using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace App.Migrations
{
    /// <inheritdoc />
    public partial class AddBookingSubmissions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "BookingSubmissions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    IdempotencyKey = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    LineCount = table.Column<int>(type: "integer", nullable: false),
                    QuotedTotal = table.Column<decimal>(type: "numeric(16,8)", precision: 16, scale: 8, nullable: false),
                    SavedCardId = table.Column<Guid>(type: "uuid", nullable: false),
                    Response = table.Column<string>(type: "jsonb", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_BookingSubmissions", x => x.Id);
                    table.ForeignKey(
                        name: "FK_BookingSubmissions_SavedCards_SavedCardId",
                        column: x => x.SavedCardId,
                        principalTable: "SavedCards",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_BookingSubmissions_Users_UserId",
                        column: x => x.UserId,
                        principalTable: "Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_BookingSubmissions_SavedCardId",
                table: "BookingSubmissions",
                column: "SavedCardId");

            migrationBuilder.CreateIndex(
                name: "IX_BookingSubmissions_UserId_IdempotencyKey",
                table: "BookingSubmissions",
                columns: ["UserId", "IdempotencyKey"],
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "FK_Bookings_BookingSubmissions_SubmissionId",
                table: "Bookings",
                column: "SubmissionId",
                principalTable: "BookingSubmissions",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        // Forward-only, on purpose. Bookings.SubmissionId points at a replay record that holds the idempotent response of a
        // submission, and card bookings created through it are charged and ticketed later: dropping the table would
        // orphan live bookings and lose the replay evidence a retrying client relies on. Roll forward with a new
        // migration instead (the table is additive: nothing before this migration reads it).
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            throw new NotSupportedException(
                "AddBookingSubmissions is forward-only: roll forward with a new migration instead of reverting it.");
        }
    }
}
