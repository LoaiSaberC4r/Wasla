using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Wasla.Infrastructure.EntityFrameworkCore.SqlServer.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class WhatsAppFullNotificationIntegration : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "ReadinessDeferralCount",
                table: "WhatsAppOutboxMessages",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<Guid>(
                name: "RetryAuditId",
                table: "WhatsAppOutboxMessages",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "WhatsAppPresentation",
                table: "NotificationEvents",
                type: "nvarchar(3000)",
                maxLength: 3000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PhoneSearchValue",
                table: "Patients",
                type: "nvarchar(30)",
                maxLength: 30,
                nullable: true,
                computedColumnSql: "CAST(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE([PhoneNumber], ' ', ''), '.', ''), '-', ''), '(', ''), ')', '') AS nvarchar(30))",
                stored: true);

            migrationBuilder.AddColumn<string>(
                name: "PhoneSearchValue",
                table: "PatientContacts",
                type: "nvarchar(30)",
                maxLength: 30,
                nullable: true,
                computedColumnSql: "CAST(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE([PhoneNumber], ' ', ''), '.', ''), '-', ''), '(', ''), ')', '') AS nvarchar(30))",
                stored: true);

            migrationBuilder.CreateIndex(
                name: "IX_Patients_PhoneSearchValue",
                table: "Patients",
                column: "PhoneSearchValue");

            migrationBuilder.CreateIndex(
                name: "IX_PatientContacts_PhoneSearchValue",
                table: "PatientContacts",
                column: "PhoneSearchValue");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Patients_PhoneSearchValue",
                table: "Patients");

            migrationBuilder.DropIndex(
                name: "IX_PatientContacts_PhoneSearchValue",
                table: "PatientContacts");

            migrationBuilder.DropColumn(
                name: "PhoneSearchValue",
                table: "Patients");

            migrationBuilder.DropColumn(
                name: "PhoneSearchValue",
                table: "PatientContacts");

            migrationBuilder.DropColumn(
                name: "ReadinessDeferralCount",
                table: "WhatsAppOutboxMessages");

            migrationBuilder.DropColumn(
                name: "RetryAuditId",
                table: "WhatsAppOutboxMessages");

            migrationBuilder.DropColumn(
                name: "WhatsAppPresentation",
                table: "NotificationEvents");
        }
    }
}
