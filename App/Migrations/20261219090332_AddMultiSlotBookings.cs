using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace App.Migrations
{
    /// <inheritdoc />
    public partial class AddMultiSlotBookings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "BuyAttemptId",
                table: "Bookings",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "FenceResolvedAt",
                table: "Bookings",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<TimeOnly>(
                name: "LastSlotTime",
                table: "Bookings",
                type: "time without time zone",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "PartyId",
                table: "Bookings",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<byte[]>(
                name: "PassportKey",
                table: "Bookings",
                type: "bytea",
                nullable: true);

            migrationBuilder.AddColumn<byte[]>(
                name: "PassportKeyId",
                table: "Bookings",
                type: "bytea",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "PayStartedAt",
                table: "Bookings",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "PayToken",
                table: "Bookings",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<TimeOnly[]>(
                name: "SlotOptions",
                table: "Bookings",
                type: "time without time zone[]",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "BookingAttemptEvidence",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    BookingId = table.Column<Guid>(type: "uuid", nullable: false),
                    AttemptId = table.Column<Guid>(type: "uuid", nullable: false),
                    PayToken = table.Column<Guid>(type: "uuid", nullable: true),
                    Kind = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Train = table.Column<TimeOnly>(type: "time without time zone", nullable: false),
                    BookingNumber = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    TicketNumber = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Unreconciled = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_BookingAttemptEvidence", x => x.Id);
                    table.ForeignKey(
                        name: "FK_BookingAttemptEvidence_Bookings_BookingId",
                        column: x => x.BookingId,
                        principalTable: "Bookings",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "BookingParties",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    PinnedTime = table.Column<TimeOnly>(type: "time without time zone", nullable: true),
                    PinnedByBookingId = table.Column<Guid>(type: "uuid", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_BookingParties", x => x.Id);
                    table.ForeignKey(
                        name: "FK_BookingParties_Users_UserId",
                        column: x => x.UserId,
                        principalTable: "Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "KtmbTickets",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    BookingNumber = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    TicketNumber = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    BookingId = table.Column<Guid>(type: "uuid", nullable: false),
                    AttemptId = table.Column<Guid>(type: "uuid", nullable: true),
                    Ambiguous = table.Column<bool>(type: "boolean", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_KtmbTickets", x => x.Id);
                    table.ForeignKey(
                        name: "FK_KtmbTickets_Bookings_BookingId",
                        column: x => x.BookingId,
                        principalTable: "Bookings",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "MultiSlotSafety",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false),
                    PassportGuard = table.Column<bool>(type: "boolean", nullable: false),
                    PassportKeyId = table.Column<byte[]>(type: "bytea", nullable: true),
                    PassportBackfillAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    TicketBackfillAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedBy = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MultiSlotSafety", x => x.Id);
                    table.CheckConstraint("CK_MultiSlotSafety_Singleton", "\"Id\" = 1");
                });

            migrationBuilder.InsertData(
                table: "MultiSlotSafety",
                columns: ["Id", "PassportBackfillAt", "PassportGuard", "PassportKeyId", "TicketBackfillAt", "UpdatedAt", "UpdatedBy"],
                values: [1, null, false, null, null, new DateTime(2026, 12, 19, 0, 0, 0, 0, DateTimeKind.Utc), null]);

            migrationBuilder.CreateIndex(
                name: "IX_Bookings_Date_Direction_PassportKey",
                table: "Bookings",
                columns: ["Date", "Direction", "PassportKey"]);

            migrationBuilder.CreateIndex(
                name: "IX_Bookings_PartyId",
                table: "Bookings",
                column: "PartyId");

            migrationBuilder.CreateIndex(
                name: "IX_Bookings_SlotOptions",
                table: "Bookings",
                column: "SlotOptions")
                .Annotation("Npgsql:IndexMethod", "gin");

            migrationBuilder.CreateIndex(
                name: "IX_Bookings_UnresolvedFence",
                table: "Bookings",
                column: "PayStartedAt",
                filter: "\"PayStartedAt\" IS NOT NULL AND \"FenceResolvedAt\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_BookingAttemptEvidence_BookingId_AttemptId",
                table: "BookingAttemptEvidence",
                columns: ["BookingId", "AttemptId"]);

            migrationBuilder.CreateIndex(
                name: "IX_BookingAttemptEvidence_Unreconciled",
                table: "BookingAttemptEvidence",
                column: "BookingId",
                filter: "\"Unreconciled\"");

            migrationBuilder.CreateIndex(
                name: "IX_BookingParties_UserId",
                table: "BookingParties",
                column: "UserId");

            migrationBuilder.CreateIndex(
                name: "IX_KtmbTickets_BookingId",
                table: "KtmbTickets",
                column: "BookingId");

            migrationBuilder.CreateIndex(
                name: "IX_KtmbTickets_BookingNumber_TicketNumber_BookingId",
                table: "KtmbTickets",
                columns: ["BookingNumber", "TicketNumber", "BookingId"],
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "FK_Bookings_BookingParties_PartyId",
                table: "Bookings",
                column: "PartyId",
                principalTable: "BookingParties",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            // attempt evidence is append-only (multi-slot plan §4.4): no DELETE, no TRUNCATE, and the only UPDATE is the
            // fence sweep flipping Unreconciled from true to false (the evidence itself never changes)
            migrationBuilder.Sql(@"
                CREATE FUNCTION booking_attempt_evidence_guard() RETURNS trigger AS $$
                BEGIN
                  IF TG_OP = 'UPDATE'
                     AND OLD.""Unreconciled"" AND NOT NEW.""Unreconciled""
                     AND (NEW.""Id"", NEW.""BookingId"", NEW.""AttemptId"", NEW.""PayToken"", NEW.""Kind"", NEW.""Train"",
                          NEW.""BookingNumber"", NEW.""TicketNumber"", NEW.""CreatedAt"")
                         IS NOT DISTINCT FROM
                         (OLD.""Id"", OLD.""BookingId"", OLD.""AttemptId"", OLD.""PayToken"", OLD.""Kind"", OLD.""Train"",
                          OLD.""BookingNumber"", OLD.""TicketNumber"", OLD.""CreatedAt"") THEN
                    RETURN NEW;
                  END IF;
                  RAISE EXCEPTION 'BookingAttemptEvidence rows are append-only';
                END;
                $$ LANGUAGE plpgsql;");
            migrationBuilder.Sql(@"
                CREATE TRIGGER booking_attempt_evidence_no_change
                BEFORE UPDATE OR DELETE ON ""BookingAttemptEvidence""
                FOR EACH ROW EXECUTE FUNCTION booking_attempt_evidence_guard();");
            migrationBuilder.Sql(@"
                CREATE TRIGGER booking_attempt_evidence_no_truncate
                BEFORE TRUNCATE ON ""BookingAttemptEvidence""
                FOR EACH STATEMENT EXECUTE FUNCTION booking_attempt_evidence_guard();");

            // KTMB ticket ownership backfill from every identifier-bearing booking (Completed / Terminated and any
            // other status that carries both numbers); pre-existing duplicates are recorded as ambiguous, never claimed.
            // Rerunnable later through POST Booking/admin/multi-slot-backfill/tickets (same SQL).
            // (frozen copy of MultiSlotSafetyService.TicketBackfillSql / TicketAmbiguousSql at the time of this migration)
            // Frozen Unicode White_Space trim, identical to KtmbTicketIdentifier.Normalize.
            migrationBuilder.Sql(@"
                CREATE OR REPLACE FUNCTION booking_ticket_identifier(text) RETURNS text
                LANGUAGE sql IMMUTABLE PARALLEL SAFE AS $$
                  SELECT btrim(coalesce($1, ''), U&'\0009\000a\000b\000c\000d\0020\0085\00a0\1680\2000\2001\2002\2003\2004\2005\2006\2007\2008\2009\200a\2028\2029\202f\205f\3000');
                $$;");
            migrationBuilder.Sql(@"
                INSERT INTO ""KtmbTickets"" (""Id"", ""BookingNumber"", ""TicketNumber"", ""BookingId"", ""AttemptId"", ""Ambiguous"", ""CreatedAt"")
                SELECT gen_random_uuid(), booking_ticket_identifier(b.""BookingNo""), booking_ticket_identifier(b.""TicketNo""), b.""Id"", NULL, false, now()
                FROM ""Bookings"" b
                WHERE booking_ticket_identifier(b.""BookingNo"") <> '' AND booking_ticket_identifier(b.""TicketNo"") <> ''
                ON CONFLICT (""BookingNumber"", ""TicketNumber"", ""BookingId"") DO NOTHING;");
            migrationBuilder.Sql(@"
                UPDATE ""KtmbTickets"" t SET ""Ambiguous"" = true
                FROM (SELECT ""BookingNumber"", ""TicketNumber"" FROM ""KtmbTickets""
                      GROUP BY ""BookingNumber"", ""TicketNumber"" HAVING COUNT(*) > 1) d
                WHERE t.""BookingNumber"" = d.""BookingNumber"" AND t.""TicketNumber"" = d.""TicketNumber"" AND NOT t.""Ambiguous"";");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            throw new NotSupportedException(
                "AddMultiSlotBookings is forward-only (party rows anchor live bookings, evidence is append-only): roll forward with a new migration instead of reverting it.");
        }
    }
}
