using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace App.Migrations
{
    /// <inheritdoc />
    public partial class AddCardOnFile : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "CardConsents",
                columns: table => new
                {
                    ConsentId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    UserId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    CardId = table.Column<Guid>(type: "uuid", nullable: true),
                    Verdict = table.Column<byte>(type: "smallint", nullable: false),
                    ReadAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Terminal = table.Column<bool>(type: "boolean", nullable: false),
                    SeenAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CardConsents", x => x.ConsentId);
                });

            migrationBuilder.CreateTable(
                name: "ConsentDisableJobs",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ConsentId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    CardId = table.Column<Guid>(type: "uuid", nullable: true),
                    Attempts = table.Column<int>(type: "integer", nullable: false),
                    NextAttemptAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    LastError = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    DoneAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ConsentDisableJobs", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "PaymentCustomers",
                columns: table => new
                {
                    UserId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    AirwallexCustomerId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PaymentCustomers", x => x.UserId);
                    table.ForeignKey(
                        name: "FK_PaymentCustomers_Users_UserId",
                        column: x => x.UserId,
                        principalTable: "Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "SavedCards",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    Status = table.Column<byte>(type: "smallint", nullable: false),
                    ConsentId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    PaymentMethodId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    Brand = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    Last4 = table.Column<string>(type: "character varying(4)", maxLength: 4, nullable: true),
                    ExpMonth = table.Column<int>(type: "integer", nullable: true),
                    ExpYear = table.Column<int>(type: "integer", nullable: true),
                    ThreeDsResult = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    InvalidReason = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    InvalidAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    Reactivations = table.Column<int>(type: "integer", nullable: false),
                    SetupRef = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SavedCards", x => x.Id);
                    table.ForeignKey(
                        name: "FK_SavedCards_Users_UserId",
                        column: x => x.UserId,
                        principalTable: "Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_CardConsents_UserId",
                table: "CardConsents",
                column: "UserId");

            migrationBuilder.CreateIndex(
                name: "IX_ConsentDisableJobs_ConsentId",
                table: "ConsentDisableJobs",
                column: "ConsentId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ConsentDisableJobs_DoneAt",
                table: "ConsentDisableJobs",
                column: "DoneAt");

            migrationBuilder.CreateIndex(
                name: "IX_PaymentCustomers_AirwallexCustomerId",
                table: "PaymentCustomers",
                column: "AirwallexCustomerId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_SavedCards_ConsentId",
                table: "SavedCards",
                column: "ConsentId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_SavedCards_SetupRef",
                table: "SavedCards",
                column: "SetupRef",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_SavedCards_UserId_CreatedAt",
                table: "SavedCards",
                columns: new[] { "UserId", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_SavedCards_UserId_Current",
                table: "SavedCards",
                column: "UserId",
                unique: true,
                filter: "\"Status\" IN (1, 2)");

            migrationBuilder.CreateIndex(
                name: "IX_SavedCards_UserId_Pending",
                table: "SavedCards",
                columns: new[] { "UserId", "Status" },
                unique: true,
                filter: "\"Status\" = 0");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "CardConsents");

            migrationBuilder.DropTable(
                name: "ConsentDisableJobs");

            migrationBuilder.DropTable(
                name: "PaymentCustomers");

            migrationBuilder.DropTable(
                name: "SavedCards");
        }
    }
}
