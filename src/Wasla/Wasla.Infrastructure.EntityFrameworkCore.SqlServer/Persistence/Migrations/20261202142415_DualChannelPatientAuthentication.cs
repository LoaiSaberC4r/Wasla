using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Wasla.Infrastructure.EntityFrameworkCore.SqlServer.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class DualChannelPatientAuthentication : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_PatientOnboardingChallenges_NormalizedEmail_Purpose_CreatedOnUtc",
                table: "PatientOnboardingChallenges");

            migrationBuilder.DropIndex(
                name: "IX_PatientClaimRequests_ClaimantNormalizedEmail_IdempotencyKey",
                table: "PatientClaimRequests");

            migrationBuilder.DropIndex(
                name: "UX_PatientClaims_OpenEmail",
                table: "PatientClaimRequests");

            migrationBuilder.DropIndex(
                name: "IX_PatientActivationInvitations_NormalizedEmail_CreatedOnUtc",
                table: "PatientActivationInvitations");

            migrationBuilder.DropIndex(
                name: "UX_ApplicationUsers_Email",
                table: "ApplicationUsers");

            migrationBuilder.AddColumn<int>(
                name: "Channel",
                table: "PatientOnboardingChallenges",
                type: "int",
                nullable: false,
                defaultValue: 1);

            migrationBuilder.AddColumn<bool>(
                name: "ContextBoundOtp",
                table: "PatientOnboardingChallenges",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<int>(
                name: "ClaimantChannel",
                table: "PatientIdentityAttestations",
                type: "int",
                nullable: false,
                defaultValue: 1);

            migrationBuilder.AddColumn<string>(
                name: "ApprovedIdentityBinding",
                table: "PatientClaimRequests",
                type: "nvarchar(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "ClaimantChannel",
                table: "PatientClaimRequests",
                type: "int",
                nullable: false,
                defaultValue: 1);

            migrationBuilder.AddColumn<bool>(
                name: "RequiresActivationOtp",
                table: "PatientClaimRequests",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<int>(
                name: "Channel",
                table: "PatientActivationInvitations",
                type: "int",
                nullable: false,
                defaultValue: 1);

            migrationBuilder.AddColumn<Guid>(
                name: "CompletedAccountId",
                table: "PatientActivationInvitations",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "CompletedPatientId",
                table: "PatientActivationInvitations",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "CompletionFingerprint",
                table: "PatientActivationInvitations",
                type: "nvarchar(256)",
                maxLength: 256,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "CompletionKey",
                table: "PatientActivationInvitations",
                type: "nvarchar(1000)",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "RequiresOtp",
                table: "PatientActivationInvitations",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<int>(
                name: "Channel",
                table: "PasswordResetChallenges",
                type: "int",
                nullable: false,
                defaultValue: 1);

            migrationBuilder.AddColumn<string>(
                name: "CredentialBinding",
                table: "PasswordResetChallenges",
                type: "nvarchar(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Destination",
                table: "PasswordResetChallenges",
                type: "nvarchar(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AlterColumn<string>(
                name: "Email",
                table: "ApplicationUsers",
                type: "nvarchar(200)",
                maxLength: 200,
                nullable: true,
                oldClrType: typeof(string),
                oldType: "nvarchar(200)",
                oldMaxLength: 200);

            migrationBuilder.AddColumn<DateTime>(
                name: "EmailVerifiedOnUtc",
                table: "ApplicationUsers",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "LegacyPatientEmailLogin",
                table: "ApplicationUsers",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<DateTime>(
                name: "MobileVerifiedOnUtc",
                table: "ApplicationUsers",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "VerifiedMobileNumber",
                table: "ApplicationUsers",
                type: "nvarchar(11)",
                maxLength: 11,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "AccountRecoveryRequests",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    SourceChallengeId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ReplacementMobile = table.Column<string>(type: "nvarchar(11)", maxLength: 11, nullable: false),
                    TrackingHash = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: false),
                    SubmissionKey = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    SubmissionFingerprint = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: false),
                    ApplicantName = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    ApplicantDateOfBirth = table.Column<DateOnly>(type: "date", nullable: false),
                    ApplicantGender = table.Column<int>(type: "int", nullable: false),
                    AccountId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    PatientId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    AccountLinkId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    AccountBinding = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: true),
                    Status = table.Column<int>(type: "int", nullable: false),
                    EvidenceRevision = table.Column<int>(type: "int", nullable: false),
                    CreatedOnUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    LastActivityOnUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    ExpiresOnUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    ReviewedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    ReviewedOnUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    ReviewReason = table.Column<string>(type: "nvarchar(1000)", maxLength: 1000, nullable: true),
                    ResubmissionKey = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                    ResubmissionFingerprint = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: true),
                    ClosedOnUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    CompletionKey = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                    CompletionFingerprint = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: true),
                    RetiredAccountEmail = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AccountRecoveryRequests", x => x.Id);
                    table.ForeignKey(
                        name: "FK_AccountRecoveryRequests_ApplicationUsers_AccountId",
                        column: x => x.AccountId,
                        principalTable: "ApplicationUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_AccountRecoveryRequests_ApplicationUsers_ReviewedBy",
                        column: x => x.ReviewedBy,
                        principalTable: "ApplicationUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_AccountRecoveryRequests_PatientOnboardingChallenges_SourceChallengeId",
                        column: x => x.SourceChallengeId,
                        principalTable: "PatientOnboardingChallenges",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_AccountRecoveryRequests_Patients_PatientId",
                        column: x => x.PatientId,
                        principalTable: "Patients",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "AuthenticationDeliveries",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    SourceId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    AccountId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    Purpose = table.Column<int>(type: "int", nullable: false),
                    Channel = table.Column<int>(type: "int", nullable: false),
                    Destination = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    ClientKey = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                    ProtectedPayload = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    CreatedOnUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    ExpiresOnUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    DueOnUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    LeaseId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    SubmissionStartedOnUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    ProcessedOnUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    Attempts = table.Column<int>(type: "int", nullable: false),
                    ReadinessDeferrals = table.Column<int>(type: "int", nullable: false),
                    Status = table.Column<int>(type: "int", nullable: false),
                    ProviderMessageId = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AuthenticationDeliveries", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "PatientCredentialChanges",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    AccountId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TrustedChannel = table.Column<int>(type: "int", nullable: false),
                    TrustedDestination = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    TargetChannel = table.Column<int>(type: "int", nullable: false),
                    TargetDestination = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    EnrollLegacyEmail = table.Column<bool>(type: "bit", nullable: false),
                    AccountBinding = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                    CreatedOnUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    ExpiresOnUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    Stage = table.Column<int>(type: "int", nullable: false),
                    ChallengeId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    OtpHash = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: true),
                    OtpExpiresOnUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    Attempts = table.Column<int>(type: "int", nullable: false),
                    CompletionKey = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PatientCredentialChanges", x => x.Id);
                    table.ForeignKey(
                        name: "FK_PatientCredentialChanges_ApplicationUsers_AccountId",
                        column: x => x.AccountId,
                        principalTable: "ApplicationUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "AccountRecoveryEvidence",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    RequestId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Revision = table.Column<int>(type: "int", nullable: false),
                    Type = table.Column<int>(type: "int", nullable: false),
                    PrivateMediaKey = table.Column<string>(type: "nvarchar(1000)", maxLength: 1000, nullable: false),
                    ContentType = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    Size = table.Column<long>(type: "bigint", nullable: false),
                    Fingerprint = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: false),
                    UploadedOnUtc = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AccountRecoveryEvidence", x => x.Id);
                    table.ForeignKey(
                        name: "FK_AccountRecoveryEvidence_AccountRecoveryRequests_RequestId",
                        column: x => x.RequestId,
                        principalTable: "AccountRecoveryRequests",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "AccountRecoveryHistory",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    RequestId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Revision = table.Column<int>(type: "int", nullable: false),
                    From = table.Column<int>(type: "int", nullable: true),
                    To = table.Column<int>(type: "int", nullable: false),
                    ActorId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    OccurredOnUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    Reason = table.Column<string>(type: "nvarchar(1000)", maxLength: 1000, nullable: true),
                    ReviewedEvidence = table.Column<string>(type: "nvarchar(1000)", maxLength: 1000, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AccountRecoveryHistory", x => x.Id);
                    table.ForeignKey(
                        name: "FK_AccountRecoveryHistory_AccountRecoveryRequests_RequestId",
                        column: x => x.RequestId,
                        principalTable: "AccountRecoveryRequests",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_AccountRecoveryHistory_ApplicationUsers_ActorId",
                        column: x => x.ActorId,
                        principalTable: "ApplicationUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_PatientOnboardingChallenges_Channel_NormalizedEmail_Purpose_CreatedOnUtc",
                table: "PatientOnboardingChallenges",
                columns: ["Channel", "NormalizedEmail", "Purpose", "CreatedOnUtc"],
                descending: [false, false, false, true]);

            migrationBuilder.CreateIndex(
                name: "IX_PatientClaimRequests_ClaimantChannel_ClaimantNormalizedEmail_IdempotencyKey",
                table: "PatientClaimRequests",
                columns: ["ClaimantChannel", "ClaimantNormalizedEmail", "IdempotencyKey"],
                unique: true);

            migrationBuilder.CreateIndex(
                name: "UX_PatientClaims_OpenSubject",
                table: "PatientClaimRequests",
                columns: ["ClaimantChannel", "ClaimantNormalizedEmail"],
                unique: true,
                filter: "[TargetPatientId] IS NULL AND [Status] IN (1, 2, 3)");

            migrationBuilder.CreateIndex(
                name: "IX_PatientActivationInvitations_Channel_NormalizedEmail_CreatedOnUtc",
                table: "PatientActivationInvitations",
                columns: ["Channel", "NormalizedEmail", "CreatedOnUtc"]);

            migrationBuilder.CreateIndex(
                name: "UX_PatientActivationInvitations_OpenMobile",
                table: "PatientActivationInvitations",
                column: "NormalizedEmail",
                unique: true,
                filter: "[Channel] = 2 AND [ConsumedOnUtc] IS NULL AND [RevokedOnUtc] IS NULL");

            migrationBuilder.CreateIndex(
                name: "UX_ApplicationUsers_Email",
                table: "ApplicationUsers",
                column: "Email",
                unique: true,
                filter: "[Email] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "UX_ApplicationUsers_VerifiedMobileNumber",
                table: "ApplicationUsers",
                column: "VerifiedMobileNumber",
                unique: true,
                filter: "[VerifiedMobileNumber] IS NOT NULL");

            migrationBuilder.Sql("""
                UPDATE [ApplicationUsers] SET [LegacyPatientEmailLogin] = 1
                WHERE [UserType] = 4 AND [Email] IS NOT NULL AND ([IsActive] = 1 OR [IsFirstLogin] = 0);

                UPDATE [PasswordResetChallenges] SET [InvalidatedOnUtc] = SYSUTCDATETIME()
                WHERE [InvalidatedOnUtc] IS NULL AND [ConsumedOnUtc] IS NULL;

                UPDATE [EmailOutboxMessages]
                SET [HtmlBody] = N'', [TextBody] = NULL, [Subject] = N'Wasla authentication message',
                    [LastError] = CASE WHEN [Status] IN (1, 2) THEN N'Authentication.ReissueRequired' ELSE [LastError] END,
                    [ProcessedOnUtc] = CASE WHEN [Status] IN (1, 2) THEN SYSUTCDATETIME() ELSE [ProcessedOnUtc] END,
                    [ProcessingToken] = NULL, [NextAttemptOnUtc] = NULL,
                    [Status] = CASE WHEN [Status] IN (1, 2) THEN 5 ELSE [Status] END
                WHERE [IdempotencyKey] LIKE N'patient-otp:%' OR [IdempotencyKey] LIKE N'patient-full-invite:%'
                    OR [IdempotencyKey] LIKE N'password-reset-otp:%';
                """);

            migrationBuilder.AddCheckConstraint(
                name: "CK_ApplicationUsers_EmailVerification",
                table: "ApplicationUsers",
                sql: "[EmailVerifiedOnUtc] IS NULL OR [Email] IS NOT NULL");

            migrationBuilder.AddCheckConstraint(
                name: "CK_ApplicationUsers_LegacyPatientEmail",
                table: "ApplicationUsers",
                sql: "[LegacyPatientEmailLogin] = 0 OR ([UserType] = 4 AND [Email] IS NOT NULL AND [EmailVerifiedOnUtc] IS NULL AND [VerifiedMobileNumber] IS NULL)");

            migrationBuilder.AddCheckConstraint(
                name: "CK_ApplicationUsers_MobileVerification",
                table: "ApplicationUsers",
                sql: "([VerifiedMobileNumber] IS NULL AND [MobileVerifiedOnUtc] IS NULL) OR ([UserType] = 4 AND [VerifiedMobileNumber] IS NOT NULL AND [MobileVerifiedOnUtc] IS NOT NULL)");

            migrationBuilder.AddCheckConstraint(
                name: "CK_ApplicationUsers_NonPatientEmail",
                table: "ApplicationUsers",
                sql: "[UserType] = 4 OR [Email] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_AccountRecoveryEvidence_RequestId_Revision_Type",
                table: "AccountRecoveryEvidence",
                columns: ["RequestId", "Revision", "Type"],
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_AccountRecoveryHistory_ActorId",
                table: "AccountRecoveryHistory",
                column: "ActorId");

            migrationBuilder.CreateIndex(
                name: "IX_AccountRecoveryHistory_RequestId_OccurredOnUtc_Id",
                table: "AccountRecoveryHistory",
                columns: ["RequestId", "OccurredOnUtc", "Id"]);

            migrationBuilder.CreateIndex(
                name: "IX_AccountRecoveryRequests_AccountId_Status",
                table: "AccountRecoveryRequests",
                columns: ["AccountId", "Status"]);

            migrationBuilder.CreateIndex(
                name: "IX_AccountRecoveryRequests_PatientId",
                table: "AccountRecoveryRequests",
                column: "PatientId");

            migrationBuilder.CreateIndex(
                name: "IX_AccountRecoveryRequests_ReplacementMobile_SubmissionKey",
                table: "AccountRecoveryRequests",
                columns: ["ReplacementMobile", "SubmissionKey"],
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_AccountRecoveryRequests_ReviewedBy",
                table: "AccountRecoveryRequests",
                column: "ReviewedBy");

            migrationBuilder.CreateIndex(
                name: "IX_AccountRecoveryRequests_SourceChallengeId",
                table: "AccountRecoveryRequests",
                column: "SourceChallengeId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_AccountRecoveryRequests_Status_CreatedOnUtc",
                table: "AccountRecoveryRequests",
                columns: ["Status", "CreatedOnUtc"]);

            migrationBuilder.CreateIndex(
                name: "IX_AccountRecoveryRequests_Status_ExpiresOnUtc",
                table: "AccountRecoveryRequests",
                columns: ["Status", "ExpiresOnUtc"]);

            migrationBuilder.CreateIndex(
                name: "UX_AccountRecoveryRequests_ApprovedAccount",
                table: "AccountRecoveryRequests",
                column: "AccountId",
                unique: true,
                filter: "[AccountId] IS NOT NULL AND [Status] = 3");

            migrationBuilder.CreateIndex(
                name: "IX_AuthenticationDeliveries_AccountId_CreatedOnUtc",
                table: "AuthenticationDeliveries",
                columns: ["AccountId", "CreatedOnUtc"]);

            migrationBuilder.CreateIndex(
                name: "IX_AuthenticationDeliveries_Channel_Destination_CreatedOnUtc",
                table: "AuthenticationDeliveries",
                columns: ["Channel", "Destination", "CreatedOnUtc"]);

            migrationBuilder.CreateIndex(
                name: "IX_AuthenticationDeliveries_ClientKey_CreatedOnUtc",
                table: "AuthenticationDeliveries",
                columns: ["ClientKey", "CreatedOnUtc"]);

            migrationBuilder.CreateIndex(
                name: "IX_AuthenticationDeliveries_SourceId_Purpose_Channel",
                table: "AuthenticationDeliveries",
                columns: ["SourceId", "Purpose", "Channel"],
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_AuthenticationDeliveries_Status_DueOnUtc",
                table: "AuthenticationDeliveries",
                columns: ["Status", "DueOnUtc"]);

            migrationBuilder.CreateIndex(
                name: "IX_PatientCredentialChanges_AccountId_Stage",
                table: "PatientCredentialChanges",
                columns: ["AccountId", "Stage"]);

            migrationBuilder.CreateIndex(
                name: "IX_PatientCredentialChanges_ChallengeId",
                table: "PatientCredentialChanges",
                column: "ChallengeId",
                unique: true,
                filter: "[ChallengeId] IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                IF EXISTS (SELECT 1 FROM [ApplicationUsers] WHERE [Email] IS NULL OR [VerifiedMobileNumber] IS NOT NULL OR [EmailVerifiedOnUtc] IS NOT NULL)
                    OR EXISTS (SELECT 1 FROM [AuthenticationDeliveries])
                    OR EXISTS (SELECT 1 FROM [AccountRecoveryRequests])
                    OR EXISTS (SELECT 1 FROM [PatientCredentialChanges])
                    THROW 51031, 'Downgrade would discard patient authentication state. Use a forward migration.', 1;
                """);
            migrationBuilder.DropTable(
                name: "AccountRecoveryEvidence");

            migrationBuilder.DropTable(
                name: "AccountRecoveryHistory");

            migrationBuilder.DropTable(
                name: "AuthenticationDeliveries");

            migrationBuilder.DropTable(
                name: "PatientCredentialChanges");

            migrationBuilder.DropTable(
                name: "AccountRecoveryRequests");

            migrationBuilder.DropIndex(
                name: "IX_PatientOnboardingChallenges_Channel_NormalizedEmail_Purpose_CreatedOnUtc",
                table: "PatientOnboardingChallenges");

            migrationBuilder.DropIndex(
                name: "IX_PatientClaimRequests_ClaimantChannel_ClaimantNormalizedEmail_IdempotencyKey",
                table: "PatientClaimRequests");

            migrationBuilder.DropIndex(
                name: "UX_PatientClaims_OpenSubject",
                table: "PatientClaimRequests");

            migrationBuilder.DropIndex(
                name: "IX_PatientActivationInvitations_Channel_NormalizedEmail_CreatedOnUtc",
                table: "PatientActivationInvitations");

            migrationBuilder.DropIndex(
                name: "UX_PatientActivationInvitations_OpenMobile",
                table: "PatientActivationInvitations");

            migrationBuilder.DropIndex(
                name: "UX_ApplicationUsers_Email",
                table: "ApplicationUsers");

            migrationBuilder.DropIndex(
                name: "UX_ApplicationUsers_VerifiedMobileNumber",
                table: "ApplicationUsers");

            migrationBuilder.DropCheckConstraint(
                name: "CK_ApplicationUsers_EmailVerification",
                table: "ApplicationUsers");

            migrationBuilder.DropCheckConstraint(
                name: "CK_ApplicationUsers_LegacyPatientEmail",
                table: "ApplicationUsers");

            migrationBuilder.DropCheckConstraint(
                name: "CK_ApplicationUsers_MobileVerification",
                table: "ApplicationUsers");

            migrationBuilder.DropCheckConstraint(
                name: "CK_ApplicationUsers_NonPatientEmail",
                table: "ApplicationUsers");

            migrationBuilder.DropColumn(
                name: "Channel",
                table: "PatientOnboardingChallenges");

            migrationBuilder.DropColumn(
                name: "ContextBoundOtp",
                table: "PatientOnboardingChallenges");

            migrationBuilder.DropColumn(
                name: "ClaimantChannel",
                table: "PatientIdentityAttestations");

            migrationBuilder.DropColumn(
                name: "ApprovedIdentityBinding",
                table: "PatientClaimRequests");

            migrationBuilder.DropColumn(
                name: "ClaimantChannel",
                table: "PatientClaimRequests");

            migrationBuilder.DropColumn(
                name: "RequiresActivationOtp",
                table: "PatientClaimRequests");

            migrationBuilder.DropColumn(
                name: "Channel",
                table: "PatientActivationInvitations");

            migrationBuilder.DropColumn(
                name: "CompletedAccountId",
                table: "PatientActivationInvitations");

            migrationBuilder.DropColumn(
                name: "CompletedPatientId",
                table: "PatientActivationInvitations");

            migrationBuilder.DropColumn(
                name: "CompletionFingerprint",
                table: "PatientActivationInvitations");

            migrationBuilder.DropColumn(
                name: "CompletionKey",
                table: "PatientActivationInvitations");

            migrationBuilder.DropColumn(
                name: "RequiresOtp",
                table: "PatientActivationInvitations");

            migrationBuilder.DropColumn(
                name: "Channel",
                table: "PasswordResetChallenges");

            migrationBuilder.DropColumn(
                name: "CredentialBinding",
                table: "PasswordResetChallenges");

            migrationBuilder.DropColumn(
                name: "Destination",
                table: "PasswordResetChallenges");

            migrationBuilder.DropColumn(
                name: "EmailVerifiedOnUtc",
                table: "ApplicationUsers");

            migrationBuilder.DropColumn(
                name: "LegacyPatientEmailLogin",
                table: "ApplicationUsers");

            migrationBuilder.DropColumn(
                name: "MobileVerifiedOnUtc",
                table: "ApplicationUsers");

            migrationBuilder.DropColumn(
                name: "VerifiedMobileNumber",
                table: "ApplicationUsers");

            migrationBuilder.AlterColumn<string>(
                name: "Email",
                table: "ApplicationUsers",
                type: "nvarchar(200)",
                maxLength: 200,
                nullable: false,
                defaultValue: "",
                oldClrType: typeof(string),
                oldType: "nvarchar(200)",
                oldMaxLength: 200,
                oldNullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_PatientOnboardingChallenges_NormalizedEmail_Purpose_CreatedOnUtc",
                table: "PatientOnboardingChallenges",
                columns: ["NormalizedEmail", "Purpose", "CreatedOnUtc"],
                descending: [false, false, true]);

            migrationBuilder.CreateIndex(
                name: "IX_PatientClaimRequests_ClaimantNormalizedEmail_IdempotencyKey",
                table: "PatientClaimRequests",
                columns: ["ClaimantNormalizedEmail", "IdempotencyKey"],
                unique: true);

            migrationBuilder.CreateIndex(
                name: "UX_PatientClaims_OpenEmail",
                table: "PatientClaimRequests",
                column: "ClaimantNormalizedEmail",
                unique: true,
                filter: "[TargetPatientId] IS NULL AND [Status] IN (1, 2, 3)");

            migrationBuilder.CreateIndex(
                name: "IX_PatientActivationInvitations_NormalizedEmail_CreatedOnUtc",
                table: "PatientActivationInvitations",
                columns: ["NormalizedEmail", "CreatedOnUtc"]);

            migrationBuilder.CreateIndex(
                name: "UX_ApplicationUsers_Email",
                table: "ApplicationUsers",
                column: "Email",
                unique: true);
        }
    }
}
