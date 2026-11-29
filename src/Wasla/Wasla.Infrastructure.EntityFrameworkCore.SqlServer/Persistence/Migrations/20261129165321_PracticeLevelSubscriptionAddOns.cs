using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable
#pragma warning disable CA1861 // EF-generated immutable migration arrays.

namespace Wasla.Infrastructure.EntityFrameworkCore.SqlServer.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class PracticeLevelSubscriptionAddOns : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_SubscriptionFeatureSnapshots_SubscriptionId_FeatureId",
                table: "SubscriptionFeatureSnapshots");

            migrationBuilder.AddColumn<DateTime>(
                name: "EffectiveFromUtc",
                table: "SubscriptionFeatureSnapshots",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "EffectiveUntilUtc",
                table: "SubscriptionFeatureSnapshots",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "AddOnSelectionQuoteVersion",
                table: "SubscriptionChangeRequests",
                type: "nvarchar(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "AddOnSelectionsJson",
                table: "SubscriptionChangeRequests",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "PracticeAddOnRequests",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    DoctorId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    PracticeId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    AllocationId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    SubscriptionId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    RequestedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    CreatedOnUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    Status = table.Column<int>(type: "int", nullable: false),
                    SubmittedQuoteJson = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    RevisedQuoteJson = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    RevisedOnUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    ConfirmedQuoteJson = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    ReviewedOnUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    ReviewedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    Reason = table.Column<string>(type: "nvarchar(2000)", maxLength: 2000, nullable: true),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PracticeAddOnRequests", x => x.Id);
                    table.ForeignKey(
                        name: "FK_PracticeAddOnRequests_ApplicationUsers_RequestedBy",
                        column: x => x.RequestedBy,
                        principalTable: "ApplicationUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_PracticeAddOnRequests_ApplicationUsers_ReviewedBy",
                        column: x => x.ReviewedBy,
                        principalTable: "ApplicationUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_PracticeAddOnRequests_DoctorPractices_PracticeId",
                        column: x => x.PracticeId,
                        principalTable: "DoctorPractices",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_PracticeAddOnRequests_DoctorSubscriptions_SubscriptionId",
                        column: x => x.SubscriptionId,
                        principalTable: "DoctorSubscriptions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_PracticeAddOnRequests_Doctors_DoctorId",
                        column: x => x.DoctorId,
                        principalTable: "Doctors",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_PracticeAddOnRequests_PracticeSubscriptionAllocations_AllocationId",
                        column: x => x.AllocationId,
                        principalTable: "PracticeSubscriptionAllocations",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "PracticeAddOnTransfers",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    DoctorId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    PracticeId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    SourceAllocationId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TargetPeriodId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    AcceptedQuoteJson = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    RequestedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    CreatedOnUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    ConfirmedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    ConfirmedOnUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    ResultAllocationId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PracticeAddOnTransfers", x => x.Id);
                    table.ForeignKey(
                        name: "FK_PracticeAddOnTransfers_ApplicationUsers_ConfirmedBy",
                        column: x => x.ConfirmedBy,
                        principalTable: "ApplicationUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_PracticeAddOnTransfers_ApplicationUsers_RequestedBy",
                        column: x => x.RequestedBy,
                        principalTable: "ApplicationUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_PracticeAddOnTransfers_DoctorPractices_PracticeId",
                        column: x => x.PracticeId,
                        principalTable: "DoctorPractices",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_PracticeAddOnTransfers_DoctorSubscriptions_TargetPeriodId",
                        column: x => x.TargetPeriodId,
                        principalTable: "DoctorSubscriptions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_PracticeAddOnTransfers_Doctors_DoctorId",
                        column: x => x.DoctorId,
                        principalTable: "Doctors",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_PracticeAddOnTransfers_PracticeSubscriptionAllocations_ResultAllocationId",
                        column: x => x.ResultAllocationId,
                        principalTable: "PracticeSubscriptionAllocations",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_PracticeAddOnTransfers_PracticeSubscriptionAllocations_SourceAllocationId",
                        column: x => x.SourceAllocationId,
                        principalTable: "PracticeSubscriptionAllocations",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "PracticeAddOnPeriods",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    SubscriptionId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    AllocationId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    PaymentId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    PurchaseRequestId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    Code = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    BillingCycle = table.Column<int>(type: "int", nullable: false),
                    Currency = table.Column<string>(type: "nvarchar(3)", maxLength: 3, nullable: false),
                    CatalogVersion = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    FullPeriodPrice = table.Column<decimal>(type: "decimal(18,2)", precision: 18, scale: 2, nullable: false),
                    CashPaidAmount = table.Column<decimal>(type: "decimal(18,2)", precision: 18, scale: 2, nullable: false),
                    AppliedCreditAmount = table.Column<decimal>(type: "decimal(18,2)", precision: 18, scale: 2, nullable: false),
                    PurchasedDays = table.Column<int>(type: "int", nullable: false),
                    StartsAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    EndsAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    SupersededAtUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    CreatedOnUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PracticeAddOnPeriods", x => x.Id);
                    table.CheckConstraint("CK_PracticeAddOnPeriods_Paid", "CAST([FullPeriodPrice] AS decimal(18,2)) > 0 AND CAST([CashPaidAmount] AS decimal(18,2)) >= 0 AND CAST([AppliedCreditAmount] AS decimal(18,2)) >= 0 AND CAST([CashPaidAmount] AS decimal(18,2)) + CAST([AppliedCreditAmount] AS decimal(18,2)) <= CAST([FullPeriodPrice] AS decimal(18,2)) AND (CAST([CashPaidAmount] AS decimal(18,2)) = 0 OR [PaymentId] IS NOT NULL)");
                    table.CheckConstraint("CK_PracticeAddOnPeriods_Time", "[StartsAtUtc] < [EndsAtUtc] AND [PurchasedDays] > 0 AND ([SupersededAtUtc] IS NULL OR ([StartsAtUtc] <= [SupersededAtUtc] AND [SupersededAtUtc] < [EndsAtUtc]))");
                    table.ForeignKey(
                        name: "FK_PracticeAddOnPeriods_DoctorSubscriptions_SubscriptionId",
                        column: x => x.SubscriptionId,
                        principalTable: "DoctorSubscriptions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_PracticeAddOnPeriods_PracticeAddOnRequests_PurchaseRequestId",
                        column: x => x.PurchaseRequestId,
                        principalTable: "PracticeAddOnRequests",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_PracticeAddOnPeriods_PracticeSubscriptionAllocations_AllocationId",
                        column: x => x.AllocationId,
                        principalTable: "PracticeSubscriptionAllocations",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_PracticeAddOnPeriods_SubscriptionPayments_PaymentId",
                        column: x => x.PaymentId,
                        principalTable: "SubscriptionPayments",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "OperatingCommitmentCoverages",
                columns: table => new
                {
                    RevisionId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    PracticeId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    AllocationId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    SubscriptionId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    AddOnPeriodId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    FeatureCode = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    AccessLevel = table.Column<int>(type: "int", nullable: false),
                    EffectiveAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_OperatingCommitmentCoverages", x => new { x.RevisionId, x.PracticeId });
                    table.ForeignKey(
                        name: "FK_OperatingCommitmentCoverages_DoctorPractices_PracticeId",
                        column: x => x.PracticeId,
                        principalTable: "DoctorPractices",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_OperatingCommitmentCoverages_DoctorSubscriptions_SubscriptionId",
                        column: x => x.SubscriptionId,
                        principalTable: "DoctorSubscriptions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_OperatingCommitmentCoverages_OperatingObligationRevisions_RevisionId",
                        column: x => x.RevisionId,
                        principalTable: "OperatingObligationRevisions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_OperatingCommitmentCoverages_PracticeAddOnPeriods_AddOnPeriodId",
                        column: x => x.AddOnPeriodId,
                        principalTable: "PracticeAddOnPeriods",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_OperatingCommitmentCoverages_PracticeSubscriptionAllocations_AllocationId",
                        column: x => x.AllocationId,
                        principalTable: "PracticeSubscriptionAllocations",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "PracticeAddOnCredits",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    OperationId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Disposition = table.Column<int>(type: "int", nullable: false),
                    CalculatedAmount = table.Column<decimal>(type: "decimal(28,12)", precision: 28, scale: 12, nullable: false),
                    AppliedAmount = table.Column<decimal>(type: "decimal(18,2)", precision: 18, scale: 2, nullable: false),
                    ReplacementId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    PaymentId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    CreatedOnUtc = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PracticeAddOnCredits", x => x.Id);
                    table.CheckConstraint("CK_PracticeAddOnCredits_Amount", "[CalculatedAmount] >= 0 AND [AppliedAmount] >= 0");
                    table.ForeignKey(
                        name: "FK_PracticeAddOnCredits_PracticeAddOnPeriods_Id",
                        column: x => x.Id,
                        principalTable: "PracticeAddOnPeriods",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_PracticeAddOnCredits_PracticeAddOnPeriods_ReplacementId",
                        column: x => x.ReplacementId,
                        principalTable: "PracticeAddOnPeriods",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_PracticeAddOnCredits_SubscriptionPayments_PaymentId",
                        column: x => x.PaymentId,
                        principalTable: "SubscriptionPayments",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "PracticeAddOnFeatures",
                columns: table => new
                {
                    PracticeAddOnPeriodId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    FeatureId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Code = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    AccessLevel = table.Column<int>(type: "int", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PracticeAddOnFeatures", x => new { x.PracticeAddOnPeriodId, x.FeatureId });
                    table.ForeignKey(
                        name: "FK_PracticeAddOnFeatures_CommercialFeatures_FeatureId",
                        column: x => x.FeatureId,
                        principalTable: "CommercialFeatures",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_PracticeAddOnFeatures_PracticeAddOnPeriods_PracticeAddOnPeriodId",
                        column: x => x.PracticeAddOnPeriodId,
                        principalTable: "PracticeAddOnPeriods",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "SubscriptionPaymentLines",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    PaymentId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Code = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    CashAmount = table.Column<decimal>(type: "decimal(18,2)", precision: 18, scale: 2, nullable: false),
                    CreditAmount = table.Column<decimal>(type: "decimal(18,2)", precision: 18, scale: 2, nullable: false),
                    AddOnPeriodId = table.Column<Guid>(type: "uniqueidentifier", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SubscriptionPaymentLines", x => x.Id);
                    table.CheckConstraint("CK_SubscriptionPaymentLines_Amounts", "[CashAmount] >= 0 AND [CreditAmount] >= 0");
                    table.ForeignKey(
                        name: "FK_SubscriptionPaymentLines_PracticeAddOnPeriods_AddOnPeriodId",
                        column: x => x.AddOnPeriodId,
                        principalTable: "PracticeAddOnPeriods",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_SubscriptionPaymentLines_SubscriptionPayments_PaymentId",
                        column: x => x.PaymentId,
                        principalTable: "SubscriptionPayments",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_SubscriptionFeatureSnapshots_SubscriptionId_FeatureId",
                table: "SubscriptionFeatureSnapshots",
                columns: new[] { "SubscriptionId", "FeatureId" },
                unique: true,
                filter: "[EffectiveUntilUtc] IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_OperatingCommitmentCoverages_AddOnPeriodId",
                table: "OperatingCommitmentCoverages",
                column: "AddOnPeriodId");

            migrationBuilder.CreateIndex(
                name: "IX_OperatingCommitmentCoverages_AllocationId",
                table: "OperatingCommitmentCoverages",
                column: "AllocationId");

            migrationBuilder.CreateIndex(
                name: "IX_OperatingCommitmentCoverages_PracticeId",
                table: "OperatingCommitmentCoverages",
                column: "PracticeId");

            migrationBuilder.CreateIndex(
                name: "IX_OperatingCommitmentCoverages_SubscriptionId",
                table: "OperatingCommitmentCoverages",
                column: "SubscriptionId");

            migrationBuilder.CreateIndex(
                name: "IX_PracticeAddOnCredits_OperationId",
                table: "PracticeAddOnCredits",
                column: "OperationId");

            migrationBuilder.CreateIndex(
                name: "IX_PracticeAddOnCredits_PaymentId",
                table: "PracticeAddOnCredits",
                column: "PaymentId");

            migrationBuilder.CreateIndex(
                name: "IX_PracticeAddOnCredits_ReplacementId",
                table: "PracticeAddOnCredits",
                column: "ReplacementId",
                unique: true,
                filter: "[ReplacementId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_PracticeAddOnFeatures_FeatureId",
                table: "PracticeAddOnFeatures",
                column: "FeatureId");

            migrationBuilder.CreateIndex(
                name: "IX_PracticeAddOnPeriods_AllocationId",
                table: "PracticeAddOnPeriods",
                column: "AllocationId");

            migrationBuilder.CreateIndex(
                name: "IX_PracticeAddOnPeriods_PaymentId",
                table: "PracticeAddOnPeriods",
                column: "PaymentId");

            migrationBuilder.CreateIndex(
                name: "IX_PracticeAddOnPeriods_PurchaseRequestId",
                table: "PracticeAddOnPeriods",
                column: "PurchaseRequestId");

            migrationBuilder.CreateIndex(
                name: "IX_PracticeAddOnPeriods_SubscriptionId_AllocationId_Code",
                table: "PracticeAddOnPeriods",
                columns: new[] { "SubscriptionId", "AllocationId", "Code" },
                unique: true,
                filter: "[SupersededAtUtc] IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_PracticeAddOnRequests_AllocationId",
                table: "PracticeAddOnRequests",
                column: "AllocationId");

            migrationBuilder.CreateIndex(
                name: "IX_PracticeAddOnRequests_DoctorId_PracticeId_Status",
                table: "PracticeAddOnRequests",
                columns: new[] { "DoctorId", "PracticeId", "Status" });

            migrationBuilder.CreateIndex(
                name: "IX_PracticeAddOnRequests_PracticeId",
                table: "PracticeAddOnRequests",
                column: "PracticeId");

            migrationBuilder.CreateIndex(
                name: "IX_PracticeAddOnRequests_RequestedBy",
                table: "PracticeAddOnRequests",
                column: "RequestedBy");

            migrationBuilder.CreateIndex(
                name: "IX_PracticeAddOnRequests_ReviewedBy",
                table: "PracticeAddOnRequests",
                column: "ReviewedBy");

            migrationBuilder.CreateIndex(
                name: "IX_PracticeAddOnRequests_Status_CreatedOnUtc",
                table: "PracticeAddOnRequests",
                columns: new[] { "Status", "CreatedOnUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_PracticeAddOnRequests_SubscriptionId",
                table: "PracticeAddOnRequests",
                column: "SubscriptionId");

            migrationBuilder.CreateIndex(
                name: "IX_PracticeAddOnTransfers_ConfirmedBy",
                table: "PracticeAddOnTransfers",
                column: "ConfirmedBy");

            migrationBuilder.CreateIndex(
                name: "IX_PracticeAddOnTransfers_ConfirmedOnUtc_CreatedOnUtc",
                table: "PracticeAddOnTransfers",
                columns: new[] { "ConfirmedOnUtc", "CreatedOnUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_PracticeAddOnTransfers_DoctorId_CreatedOnUtc",
                table: "PracticeAddOnTransfers",
                columns: new[] { "DoctorId", "CreatedOnUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_PracticeAddOnTransfers_PracticeId",
                table: "PracticeAddOnTransfers",
                column: "PracticeId");

            migrationBuilder.CreateIndex(
                name: "IX_PracticeAddOnTransfers_RequestedBy",
                table: "PracticeAddOnTransfers",
                column: "RequestedBy");

            migrationBuilder.CreateIndex(
                name: "IX_PracticeAddOnTransfers_ResultAllocationId",
                table: "PracticeAddOnTransfers",
                column: "ResultAllocationId");

            migrationBuilder.CreateIndex(
                name: "IX_PracticeAddOnTransfers_SourceAllocationId",
                table: "PracticeAddOnTransfers",
                column: "SourceAllocationId");

            migrationBuilder.CreateIndex(
                name: "IX_PracticeAddOnTransfers_TargetPeriodId",
                table: "PracticeAddOnTransfers",
                column: "TargetPeriodId");

            migrationBuilder.CreateIndex(
                name: "IX_SubscriptionPaymentLines_AddOnPeriodId",
                table: "SubscriptionPaymentLines",
                column: "AddOnPeriodId",
                unique: true,
                filter: "[AddOnPeriodId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_SubscriptionPaymentLines_PaymentId",
                table: "SubscriptionPaymentLines",
                column: "PaymentId");

            migrationBuilder.Sql("""
                UPDATE snapshot
                SET EffectiveFromUtc = proven.EffectiveAtUtc
                FROM dbo.SubscriptionFeatureSnapshots AS snapshot
                CROSS APPLY (
                    SELECT MAX(change.EffectiveAtUtc) AS EffectiveAtUtc
                    FROM dbo.SubscriptionHistories AS history
                    JOIN dbo.SubscriptionChangeRequests AS change ON change.SubscriptionId = history.SubscriptionId
                        AND change.Id = TRY_CONVERT(uniqueidentifier, JSON_VALUE(
                            CASE WHEN ISJSON(history.MetadataJson) = 1 THEN history.MetadataJson ELSE N'{}' END, '$.Id'))
                    WHERE history.SubscriptionId = snapshot.SubscriptionId AND history.EventType = 'ChangeApproved'
                        AND change.ChangeType = 1 AND change.Status = 6 AND change.EffectiveAtUtc IS NOT NULL
                        AND ISJSON(history.PreviousTermsSnapshotJson) = 1 AND ISJSON(history.NewTermsSnapshotJson) = 1
                        AND EXISTS (
                            SELECT 1 FROM OPENJSON(CASE WHEN ISJSON(history.NewTermsSnapshotJson) = 1 THEN history.NewTermsSnapshotJson ELSE N'{}' END, '$.Features')
                            WITH (Code nvarchar(200) '$.Code', AccessLevel int '$.AccessLevel') AS granted
                            WHERE granted.Code = snapshot.FeatureCodeSnapshot AND granted.AccessLevel = snapshot.AccessLevel)
                        AND NOT EXISTS (
                            SELECT 1 FROM OPENJSON(CASE WHEN ISJSON(history.PreviousTermsSnapshotJson) = 1 THEN history.PreviousTermsSnapshotJson ELSE N'{}' END, '$.Features')
                            WITH (Code nvarchar(200) '$.Code', AccessLevel int '$.AccessLevel') AS previous
                            WHERE previous.Code = snapshot.FeatureCodeSnapshot AND previous.AccessLevel = snapshot.AccessLevel)
                ) AS proven
                WHERE proven.EffectiveAtUtc IS NOT NULL;

                INSERT INTO dbo.SubscriptionMigrationIssues (Id, ResourceId, IssueCode, CreatedOnUtc)
                SELECT NEWID(), period.Id, 'UnverifiedUpgradeEntitlementHistory', SYSUTCDATETIME()
                FROM dbo.DoctorSubscriptions AS period
                WHERE EXISTS (
                    SELECT 1 FROM dbo.SubscriptionChangeRequests AS change
                    WHERE change.SubscriptionId = period.Id AND change.ChangeType = 1 AND change.Status = 6
                    AND NOT EXISTS (
                        SELECT 1 FROM dbo.SubscriptionHistories AS history
                        WHERE history.SubscriptionId = period.Id AND history.EventType = 'ChangeApproved'
                            AND ISJSON(history.PreviousTermsSnapshotJson) = 1 AND ISJSON(history.NewTermsSnapshotJson) = 1
                            AND change.Id = TRY_CONVERT(uniqueidentifier, JSON_VALUE(
                                CASE WHEN ISJSON(history.MetadataJson) = 1 THEN history.MetadataJson ELSE N'{}' END, '$.Id'))))
                AND NOT EXISTS (
                    SELECT 1 FROM dbo.SubscriptionMigrationIssues AS issue
                    WHERE issue.ResourceId = period.Id AND issue.IssueCode = 'UnverifiedUpgradeEntitlementHistory');

                UPDATE snapshot
                SET EffectiveFromUtc = snapshot.CreatedOnUtc
                FROM dbo.SubscriptionFeatureSnapshots AS snapshot
                JOIN dbo.DoctorSubscriptions AS period ON period.Id = snapshot.SubscriptionId
                WHERE snapshot.EffectiveFromUtc IS NULL AND snapshot.CreatedOnUtc > period.StartsAtUtc
                    AND snapshot.FeatureCodeSnapshot IN ('OPERATING_EXPENSES', 'SALARY_MANAGEMENT', 'RECEPTION_HANDOVER',
                        'OPERATIONAL_REPORTS', 'PDF_XLSX_EXPORT', 'ADVANCED_RULE_BASED_INSIGHTS', 'CROSS_PRACTICE_COMPARISON', 'ADVANCED_SEGMENTS_PRIORITY_QUOTA')
                    AND EXISTS (
                        SELECT 1 FROM dbo.SubscriptionMigrationIssues AS issue
                        WHERE issue.ResourceId = period.Id AND issue.IssueCode = 'UnverifiedUpgradeEntitlementHistory');
                """);

            migrationBuilder.Sql("""
                EXEC(N'CREATE TRIGGER dbo.TR_PracticeAddOnPeriods_Integrity ON dbo.PracticeAddOnPeriods
                AFTER INSERT, UPDATE, DELETE AS
                BEGIN
                    SET NOCOUNT ON;
                    IF EXISTS (
                        SELECT Id, SubscriptionId, AllocationId, PaymentId, PurchaseRequestId, Code, BillingCycle, Currency,
                            CatalogVersion, FullPeriodPrice, CashPaidAmount, AppliedCreditAmount, PurchasedDays, StartsAtUtc, EndsAtUtc, CreatedOnUtc
                        FROM deleted
                        EXCEPT
                        SELECT Id, SubscriptionId, AllocationId, PaymentId, PurchaseRequestId, Code, BillingCycle, Currency,
                            CatalogVersion, FullPeriodPrice, CashPaidAmount, AppliedCreditAmount, PurchasedDays, StartsAtUtc, EndsAtUtc, CreatedOnUtc
                        FROM inserted
                    ) OR EXISTS (
                        SELECT 1 FROM deleted AS d JOIN inserted AS i ON i.Id = d.Id
                        WHERE d.SupersededAtUtc IS NOT NULL AND (i.SupersededAtUtc IS NULL OR i.SupersededAtUtc <> d.SupersededAtUtc)
                    ) THROW 51065, ''Purchased add-on terms are immutable.'', 1;

                    IF EXISTS (
                        SELECT 1 FROM inserted AS i
                        JOIN dbo.PracticeSubscriptionAllocations AS a ON a.Id = i.AllocationId
                        JOIN dbo.DoctorSubscriptions AS s ON s.Id = i.SubscriptionId
                        JOIN dbo.CommercialProducts AS product ON product.Id = s.ProductId
                        JOIN dbo.DoctorPractices AS practice ON practice.Id = a.DoctorPracticeId
                        LEFT JOIN dbo.SubscriptionPayments AS payment ON payment.Id = i.PaymentId
                        LEFT JOIN dbo.PracticeAddOnRequests AS request ON request.Id = i.PurchaseRequestId
                        WHERE a.SubscriptionContractId <> s.SubscriptionContractId OR practice.DoctorId <> s.DoctorId
                           OR s.SubscriptionKind <> 1 OR product.Code <> ''FULL_PLATFORM''
                           OR s.StartsAtUtc IS NULL OR s.EndsAtUtc IS NULL
                           OR i.StartsAtUtc < s.StartsAtUtc OR i.StartsAtUtc < a.AllocatedFromUtc OR i.EndsAtUtc <> s.EndsAtUtc
                           OR i.BillingCycle <> s.BillingCycle OR i.Currency <> s.Currency
                           OR (i.PaymentId IS NOT NULL AND payment.SubscriptionId <> i.SubscriptionId)
                           OR (i.PurchaseRequestId IS NOT NULL AND (request.DoctorId <> s.DoctorId OR request.PracticeId <> a.DoctorPracticeId
                               OR request.SubscriptionId <> s.Id OR request.AllocationId <> a.Id))
                    ) THROW 51065, ''Practice add-on scope does not match its paid subscription.'', 1;

                    IF EXISTS (
                        SELECT 1 FROM inserted AS i
                        JOIN dbo.PracticeSubscriptionAllocations AS a ON a.Id = i.AllocationId
                        JOIN dbo.PracticeSubscriptionAllocations AS other ON other.DoctorPracticeId = a.DoctorPracticeId
                        JOIN dbo.PracticeAddOnPeriods AS p WITH (UPDLOCK, HOLDLOCK)
                            ON p.AllocationId = other.Id AND p.Code = i.Code AND p.Id <> i.Id
                        WHERE i.StartsAtUtc < COALESCE(i.SupersededAtUtc, i.EndsAtUtc)
                          AND p.StartsAtUtc < COALESCE(p.SupersededAtUtc, p.EndsAtUtc)
                          AND i.StartsAtUtc < COALESCE(p.SupersededAtUtc, p.EndsAtUtc)
                          AND p.StartsAtUtc < COALESCE(i.SupersededAtUtc, i.EndsAtUtc)
                    ) THROW 51064, ''Overlapping practice add-on coverage.'', 1;
                END');
                """);

            foreach (var table in new[] { "PracticeAddOnFeatures", "PracticeAddOnCredits", "SubscriptionPaymentLines", "OperatingCommitmentCoverages" })
                migrationBuilder.Sql($"""
                    EXEC(N'CREATE TRIGGER dbo.TR_{table}_Immutable ON dbo.{table} AFTER UPDATE, DELETE AS
                    BEGIN
                        SET NOCOUNT ON;
                        IF EXISTS (SELECT 1 FROM deleted) THROW 51065, ''Commercial history is immutable.'', 1;
                    END');
                    """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "OperatingCommitmentCoverages");

            migrationBuilder.DropTable(
                name: "PracticeAddOnCredits");

            migrationBuilder.DropTable(
                name: "PracticeAddOnFeatures");

            migrationBuilder.DropTable(
                name: "PracticeAddOnTransfers");

            migrationBuilder.DropTable(
                name: "SubscriptionPaymentLines");

            migrationBuilder.DropTable(
                name: "PracticeAddOnPeriods");

            migrationBuilder.DropTable(
                name: "PracticeAddOnRequests");

            migrationBuilder.DropIndex(
                name: "IX_SubscriptionFeatureSnapshots_SubscriptionId_FeatureId",
                table: "SubscriptionFeatureSnapshots");

            migrationBuilder.DropColumn(
                name: "EffectiveFromUtc",
                table: "SubscriptionFeatureSnapshots");

            migrationBuilder.DropColumn(
                name: "EffectiveUntilUtc",
                table: "SubscriptionFeatureSnapshots");

            migrationBuilder.DropColumn(
                name: "AddOnSelectionQuoteVersion",
                table: "SubscriptionChangeRequests");

            migrationBuilder.DropColumn(
                name: "AddOnSelectionsJson",
                table: "SubscriptionChangeRequests");

            migrationBuilder.CreateIndex(
                name: "IX_SubscriptionFeatureSnapshots_SubscriptionId_FeatureId",
                table: "SubscriptionFeatureSnapshots",
                columns: new[] { "SubscriptionId", "FeatureId" },
                unique: true);
        }
    }
}
