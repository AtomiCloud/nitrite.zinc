using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace App.Migrations
{
    /// <inheritdoc />
    public partial class AddPiiRevealAudit : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "PiiRevealAudits",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ActorUserId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    ActorUsername = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    SubjectUserId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    Reason = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Outcome = table.Column<byte>(type: "smallint", nullable: false),
                    RequesterIp = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    Kind = table.Column<byte>(type: "smallint", nullable: false),
                    WithdrawalId = table.Column<Guid>(type: "uuid", nullable: true),
                    BookingId = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PiiRevealAudits", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_PiiRevealAudits_ActorUserId_CreatedAt",
                table: "PiiRevealAudits",
                columns: ["ActorUserId", "CreatedAt"]);

            migrationBuilder.CreateIndex(
                name: "IX_PiiRevealAudits_CreatedAt",
                table: "PiiRevealAudits",
                column: "CreatedAt");

            migrationBuilder.CreateIndex(
                name: "IX_PiiRevealAudits_SubjectUserId_CreatedAt",
                table: "PiiRevealAudits",
                columns: ["SubjectUserId", "CreatedAt"]);

            // append-only: the app (and staff) can add audit rows but never edit,
            // delete or truncate them. All three objects are dropped again in Down.
            migrationBuilder.Sql(@"
                CREATE FUNCTION pii_reveal_audit_immutable() RETURNS trigger AS $$
                BEGIN
                  RAISE EXCEPTION 'PiiRevealAudits rows are append-only';
                END;
                $$ LANGUAGE plpgsql;");
            migrationBuilder.Sql(@"
                CREATE TRIGGER pii_reveal_audit_no_change
                BEFORE UPDATE OR DELETE ON ""PiiRevealAudits""
                FOR EACH ROW EXECUTE FUNCTION pii_reveal_audit_immutable();");
            migrationBuilder.Sql(@"
                CREATE TRIGGER pii_reveal_audit_no_truncate
                BEFORE TRUNCATE ON ""PiiRevealAudits""
                FOR EACH STATEMENT EXECUTE FUNCTION pii_reveal_audit_immutable();");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"DROP TRIGGER IF EXISTS pii_reveal_audit_no_truncate ON ""PiiRevealAudits"";");
            migrationBuilder.Sql(@"DROP TRIGGER IF EXISTS pii_reveal_audit_no_change ON ""PiiRevealAudits"";");
            migrationBuilder.Sql(@"DROP FUNCTION IF EXISTS pii_reveal_audit_immutable();");
            migrationBuilder.DropTable(
                name: "PiiRevealAudits");
        }
    }
}
