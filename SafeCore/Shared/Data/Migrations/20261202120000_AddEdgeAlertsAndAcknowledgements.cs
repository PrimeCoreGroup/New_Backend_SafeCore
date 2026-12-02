using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SafeCore.Shared.Data.Migrations
{
    /// <summary>
    /// Alertas originadas en el Edge (idempotencia por evento, mediciones y zona),
    /// reconocimientos individuales de alertas, vínculo notificación-alerta y
    /// tokens push. Todos los cambios son aditivos y compatibles con los datos existentes.
    /// </summary>
    public partial class AddEdgeAlertsAndAcknowledgements : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Description",
                table: "RiskSituations",
                type: "varchar(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<double>(
                name: "PeakAcceleration",
                table: "RiskSituations",
                type: "double",
                nullable: true);

            migrationBuilder.AddColumn<double>(
                name: "RmsAcceleration",
                table: "RiskSituations",
                type: "double",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SourceEventId",
                table: "RiskSituations",
                type: "varchar(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "ZoneId",
                table: "RiskSituations",
                type: "char(36)",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "ReadAt",
                table: "Notifications",
                type: "datetime(6)",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "RiskSituationId",
                table: "Notifications",
                type: "char(36)",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "AlertAcknowledgements",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "char(36)", nullable: false),
                    RiskSituationId = table.Column<Guid>(type: "char(36)", nullable: false),
                    UserId = table.Column<Guid>(type: "char(36)", nullable: false),
                    AcknowledgedAt = table.Column<DateTime>(type: "datetime(6)", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "datetime(6)", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime(6)", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AlertAcknowledgements", x => x.Id);
                    table.ForeignKey(
                        name: "FK_AlertAcknowledgements_AspNetUsers_UserId",
                        column: x => x.UserId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_AlertAcknowledgements_RiskSituations_RiskSituationId",
                        column: x => x.RiskSituationId,
                        principalTable: "RiskSituations",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                })
                .Annotation("MySQL:Charset", "utf8mb4");

            migrationBuilder.CreateTable(
                name: "PushDeviceTokens",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "char(36)", nullable: false),
                    UserId = table.Column<Guid>(type: "char(36)", nullable: false),
                    Token = table.Column<string>(type: "varchar(512)", maxLength: 512, nullable: false),
                    Platform = table.Column<string>(type: "varchar(20)", maxLength: 20, nullable: false),
                    LastSeenAt = table.Column<DateTime>(type: "datetime(6)", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "datetime(6)", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime(6)", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PushDeviceTokens", x => x.Id);
                    table.ForeignKey(
                        name: "FK_PushDeviceTokens_AspNetUsers_UserId",
                        column: x => x.UserId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                })
                .Annotation("MySQL:Charset", "utf8mb4");

            migrationBuilder.CreateIndex(
                name: "IX_RiskSituations_DeviceId_SourceEventId",
                table: "RiskSituations",
                columns: new[] { "DeviceId", "SourceEventId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_RiskSituations_ZoneId",
                table: "RiskSituations",
                column: "ZoneId");

            migrationBuilder.CreateIndex(
                name: "IX_Notifications_RiskSituationId",
                table: "Notifications",
                column: "RiskSituationId");

            migrationBuilder.CreateIndex(
                name: "IX_AlertAcknowledgements_RiskSituationId_UserId",
                table: "AlertAcknowledgements",
                columns: new[] { "RiskSituationId", "UserId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_AlertAcknowledgements_UserId",
                table: "AlertAcknowledgements",
                column: "UserId");

            migrationBuilder.CreateIndex(
                name: "IX_PushDeviceTokens_Token",
                table: "PushDeviceTokens",
                column: "Token",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PushDeviceTokens_UserId",
                table: "PushDeviceTokens",
                column: "UserId");

            migrationBuilder.AddForeignKey(
                name: "FK_Notifications_RiskSituations_RiskSituationId",
                table: "Notifications",
                column: "RiskSituationId",
                principalTable: "RiskSituations",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_Notifications_RiskSituations_RiskSituationId",
                table: "Notifications");

            migrationBuilder.DropTable(
                name: "AlertAcknowledgements");

            migrationBuilder.DropTable(
                name: "PushDeviceTokens");

            migrationBuilder.DropIndex(
                name: "IX_RiskSituations_DeviceId_SourceEventId",
                table: "RiskSituations");

            migrationBuilder.DropIndex(
                name: "IX_RiskSituations_ZoneId",
                table: "RiskSituations");

            migrationBuilder.DropIndex(
                name: "IX_Notifications_RiskSituationId",
                table: "Notifications");

            migrationBuilder.DropColumn(
                name: "Description",
                table: "RiskSituations");

            migrationBuilder.DropColumn(
                name: "PeakAcceleration",
                table: "RiskSituations");

            migrationBuilder.DropColumn(
                name: "RmsAcceleration",
                table: "RiskSituations");

            migrationBuilder.DropColumn(
                name: "SourceEventId",
                table: "RiskSituations");

            migrationBuilder.DropColumn(
                name: "ZoneId",
                table: "RiskSituations");

            migrationBuilder.DropColumn(
                name: "ReadAt",
                table: "Notifications");

            migrationBuilder.DropColumn(
                name: "RiskSituationId",
                table: "Notifications");
        }
    }
}
