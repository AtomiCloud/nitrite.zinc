using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace App.Migrations
{
    /// <inheritdoc />
    public partial class AddBookingPaymentChecks : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "BookingPaymentChecks",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    BookingId = table.Column<Guid>(type: "uuid", nullable: false),
                    AttemptId = table.Column<Guid>(type: "uuid", nullable: false),
                    CheckedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Outcome = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Reason = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Detail = table.Column<string>(type: "jsonb", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_BookingPaymentChecks", x => x.Id);
                    table.ForeignKey(
                        name: "FK_BookingPaymentChecks_Bookings_BookingId",
                        column: x => x.BookingId,
                        principalTable: "Bookings",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_BookingPaymentChecks_BookingId_AttemptId_CheckedAt",
                table: "BookingPaymentChecks",
                columns: ["BookingId", "AttemptId", "CheckedAt"]);

            // the payment-check audit trail is append-only: no UPDATE, no DELETE, no TRUNCATE
            migrationBuilder.Sql(@"
                CREATE FUNCTION booking_payment_checks_guard() RETURNS trigger AS $$
                BEGIN
                  RAISE EXCEPTION 'BookingPaymentChecks rows are append-only';
                END;
                $$ LANGUAGE plpgsql;");
            migrationBuilder.Sql(@"
                CREATE TRIGGER booking_payment_checks_no_change
                BEFORE UPDATE OR DELETE ON ""BookingPaymentChecks""
                FOR EACH ROW EXECUTE FUNCTION booking_payment_checks_guard();");
            migrationBuilder.Sql(@"
                CREATE TRIGGER booking_payment_checks_no_truncate
                BEFORE TRUNCATE ON ""BookingPaymentChecks""
                FOR EACH STATEMENT EXECUTE FUNCTION booking_payment_checks_guard();");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            throw new NotSupportedException("AddBookingPaymentChecks is forward-only: the payment-check audit trail is append-only and must not be dropped.");
        }
    }
}
