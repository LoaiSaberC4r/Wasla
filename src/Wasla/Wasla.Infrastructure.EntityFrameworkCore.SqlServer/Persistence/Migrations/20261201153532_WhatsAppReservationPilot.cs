using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Wasla.Infrastructure.EntityFrameworkCore.SqlServer.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class WhatsAppReservationPilot : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "PhoneRevision",
                table: "ApplicationUsers",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "WhatsAppOutboxMessages",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    NotificationDeliveryId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    LogicalDeliveryKey = table.Column<string>(type: "nvarchar(450)", maxLength: 450, nullable: false),
                    PhoneNumber = table.Column<string>(type: "varchar(16)", unicode: false, maxLength: 16, nullable: true),
                    PhoneRevision = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    MessageText = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
                    TemplateCode = table.Column<string>(type: "nvarchar(80)", maxLength: 80, nullable: false),
                    TemplateVersion = table.Column<int>(type: "int", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    Status = table.Column<int>(type: "int", nullable: false),
                    AttemptCount = table.Column<int>(type: "int", nullable: false),
                    LastAttemptAtUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    NextAttemptAtUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    ProcessingToken = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    LeaseUntilUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    SubmissionStartedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    ProviderMessageId = table.Column<string>(type: "varchar(128)", unicode: false, maxLength: 128, nullable: true),
                    FailureCode = table.Column<string>(type: "nvarchar(80)", maxLength: 80, nullable: true),
                    CompletedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_WhatsAppOutboxMessages", x => x.Id);
                    table.ForeignKey(
                        name: "FK_WhatsAppOutboxMessages_NotificationDeliveries_NotificationDeliveryId",
                        column: x => x.NotificationDeliveryId,
                        principalTable: "NotificationDeliveries",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_WhatsAppOutboxMessages_LogicalDeliveryKey",
                table: "WhatsAppOutboxMessages",
                column: "LogicalDeliveryKey",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_WhatsAppOutboxMessages_NotificationDeliveryId",
                table: "WhatsAppOutboxMessages",
                column: "NotificationDeliveryId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_WhatsAppOutboxMessages_Status_LeaseUntilUtc",
                table: "WhatsAppOutboxMessages",
                columns: ["Status", "LeaseUntilUtc"]);

            migrationBuilder.CreateIndex(
                name: "IX_WhatsAppOutboxMessages_Status_NextAttemptAtUtc",
                table: "WhatsAppOutboxMessages",
                columns: ["Status", "NextAttemptAtUtc"]);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "WhatsAppOutboxMessages");

            migrationBuilder.DropColumn(
                name: "PhoneRevision",
                table: "ApplicationUsers");
        }
    }
}
