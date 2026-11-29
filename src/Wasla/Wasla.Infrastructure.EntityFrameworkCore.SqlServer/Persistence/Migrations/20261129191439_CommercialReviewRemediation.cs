using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Wasla.Infrastructure.EntityFrameworkCore.SqlServer.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class CommercialReviewRemediation : Migration
    {
        private static readonly string[] StatusCreatedColumns = ["Status", "CreatedOnUtc"];
        private static readonly string[] ConfirmedCreatedColumns = ["ConfirmedOnUtc", "CreatedOnUtc"];

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_PracticeAddOnTransfers_ConfirmedOnUtc_CreatedOnUtc",
                table: "PracticeAddOnTransfers");

            migrationBuilder.DropIndex(
                name: "IX_PracticeAddOnTransfers_PracticeId",
                table: "PracticeAddOnTransfers");

            migrationBuilder.AddColumn<string>(
                name: "AcceptedUpgradeQuoteJson",
                table: "SubscriptionChangeRequests",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "AcceptedUpgradeQuoteVersion",
                table: "SubscriptionChangeRequests",
                type: "nvarchar(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "ClosedBy",
                table: "PracticeAddOnTransfers",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "ClosedOnUtc",
                table: "PracticeAddOnTransfers",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "QuoteExpiresAtUtc",
                table: "PracticeAddOnTransfers",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "Status",
                table: "PracticeAddOnTransfers",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.Sql("""
                EXEC(N'
                    UPDATE [PracticeAddOnTransfers] SET [Status] = CASE WHEN [ConfirmedOnUtc] IS NULL THEN 1 ELSE 2 END;

                    WITH [Pending] AS (
                        SELECT [Id], ROW_NUMBER() OVER (PARTITION BY [PracticeId] ORDER BY [CreatedOnUtc] DESC, [Id]) AS [Position]
                        FROM [PracticeAddOnTransfers] WHERE [Status] = 1
                    )
                    UPDATE t SET [Status] = 4, [ClosedOnUtc] = SYSUTCDATETIME()
                    FROM [PracticeAddOnTransfers] t JOIN [Pending] p ON p.[Id] = t.[Id]
                    WHERE p.[Position] > 1;
                ');
                """);

            migrationBuilder.CreateIndex(
                name: "IX_PracticeAddOnTransfers_ClosedBy",
                table: "PracticeAddOnTransfers",
                column: "ClosedBy");

            migrationBuilder.CreateIndex(
                name: "IX_PracticeAddOnTransfers_Status_CreatedOnUtc",
                table: "PracticeAddOnTransfers",
                columns: StatusCreatedColumns);

            migrationBuilder.CreateIndex(
                name: "UX_OnePendingAddOnTransferPerPractice",
                table: "PracticeAddOnTransfers",
                column: "PracticeId",
                unique: true,
                filter: "[Status] = 1");

            migrationBuilder.AddForeignKey(
                name: "FK_PracticeAddOnTransfers_ApplicationUsers_ClosedBy",
                table: "PracticeAddOnTransfers",
                column: "ClosedBy",
                principalTable: "ApplicationUsers",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_PracticeAddOnTransfers_ApplicationUsers_ClosedBy",
                table: "PracticeAddOnTransfers");

            migrationBuilder.DropIndex(
                name: "IX_PracticeAddOnTransfers_ClosedBy",
                table: "PracticeAddOnTransfers");

            migrationBuilder.DropIndex(
                name: "IX_PracticeAddOnTransfers_Status_CreatedOnUtc",
                table: "PracticeAddOnTransfers");

            migrationBuilder.DropIndex(
                name: "UX_OnePendingAddOnTransferPerPractice",
                table: "PracticeAddOnTransfers");

            migrationBuilder.DropColumn(
                name: "AcceptedUpgradeQuoteJson",
                table: "SubscriptionChangeRequests");

            migrationBuilder.DropColumn(
                name: "AcceptedUpgradeQuoteVersion",
                table: "SubscriptionChangeRequests");

            migrationBuilder.DropColumn(
                name: "ClosedBy",
                table: "PracticeAddOnTransfers");

            migrationBuilder.DropColumn(
                name: "ClosedOnUtc",
                table: "PracticeAddOnTransfers");

            migrationBuilder.DropColumn(
                name: "QuoteExpiresAtUtc",
                table: "PracticeAddOnTransfers");

            migrationBuilder.DropColumn(
                name: "Status",
                table: "PracticeAddOnTransfers");

            migrationBuilder.CreateIndex(
                name: "IX_PracticeAddOnTransfers_ConfirmedOnUtc_CreatedOnUtc",
                table: "PracticeAddOnTransfers",
                columns: ConfirmedCreatedColumns);

            migrationBuilder.CreateIndex(
                name: "IX_PracticeAddOnTransfers_PracticeId",
                table: "PracticeAddOnTransfers",
                column: "PracticeId");
        }
    }
}
