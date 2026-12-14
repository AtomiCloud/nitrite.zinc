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
                columns: new[] { "UserId", "IdempotencyKey" },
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
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_Bookings_BookingSubmissions_SubmissionId",
                table: "Bookings");

            migrationBuilder.DropTable(
                name: "BookingSubmissions");
        }
    }
}
