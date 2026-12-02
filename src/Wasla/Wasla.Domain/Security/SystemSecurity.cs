namespace Wasla.Domain.Security;

public static class SystemRoleNames
{
    public const string SuperAdmin = "SuperAdmin";
    public const string Doctor = "Doctor";
    public const string Reception = "Reception";
    public const string Patient = "Patient";
    public const string DrugCatalogManager = "DrugCatalogManager";
    public const string MedicalCatalogManager = "MedicalCatalogManager";
}

public static class SystemRoleIds
{
    public static readonly Guid SuperAdmin = Guid.Parse("10000000-0000-0000-0000-000000000001");
    public static readonly Guid Doctor = Guid.Parse("10000000-0000-0000-0000-000000000002");
    public static readonly Guid Reception = Guid.Parse("10000000-0000-0000-0000-000000000003");
    public static readonly Guid Patient = Guid.Parse("10000000-0000-0000-0000-000000000004");
    public static readonly Guid DrugCatalogManager = Guid.Parse("10000000-0000-0000-0000-000000000005");
    public static readonly Guid MedicalCatalogManager = Guid.Parse("10000000-0000-0000-0000-000000000006");
}

public static class PermissionNames
{
    public const string DoctorPatientsViewOwn = "DoctorPatients.ViewOwn";
    public const string DoctorPatientsViewHistoricalOwn = "DoctorPatients.ViewHistoricalOwn";
    public const string PrescriptionsExportOwn = "Prescriptions.ExportOwn";
    public static readonly IReadOnlyList<string> DoctorPatientDefaults =
        [DoctorPatientsViewOwn, DoctorPatientsViewHistoricalOwn, PrescriptionsExportOwn];
    public const string NotificationsViewOwn = "Notifications.ViewOwn";
    public const string NotificationsMarkReadOwn = "Notifications.MarkReadOwn";
    public const string NotificationsPreferencesViewOwn = "Notifications.PreferencesViewOwn";
    public const string NotificationsPreferencesManageOwn = "Notifications.PreferencesManageOwn";
    public const string NotificationsSettingsView = "Notifications.SettingsView";
    public const string NotificationsSettingsManage = "Notifications.SettingsManage";
    public const string NotificationsDeliveriesView = "Notifications.DeliveriesView";
    public const string NotificationsDeliveriesRetry = "Notifications.DeliveriesRetry";
    public static readonly IReadOnlyList<string> NotificationOwnDefaults = [NotificationsViewOwn, NotificationsMarkReadOwn,
        NotificationsPreferencesViewOwn, NotificationsPreferencesManageOwn];
    public static readonly IReadOnlyList<string> NotificationAdminDefaults = [NotificationsSettingsView, NotificationsSettingsManage,
        NotificationsDeliveriesView, NotificationsDeliveriesRetry];
    public const string PatientsRegisterFull = "Patients.RegisterFull";
    public const string PatientsRegistrationMatch = "Patients.RegistrationMatch";
    public const string PatientClaimsViewAll = "PatientClaims.ViewAll";
    public const string PatientClaimsViewDetails = "PatientClaims.ViewDetails";
    public const string PatientClaimsViewEvidence = "PatientClaims.ViewEvidence";
    public const string PatientClaimsApprove = "PatientClaims.Approve";
    public const string PatientClaimsReject = "PatientClaims.Reject";
    public const string PatientClaimsRequestModification = "PatientClaims.RequestModification";
    public const string PatientDuplicatesView = "PatientDuplicates.View";
    public const string PatientDuplicatesResolve = "PatientDuplicates.Resolve";

    public const string AccountRecoveryViewAll = "AccountRecovery.ViewAll";
    public const string AccountRecoveryViewDetails = "AccountRecovery.ViewDetails";
    public const string AccountRecoveryViewEvidence = "AccountRecovery.ViewEvidence";
    public const string AccountRecoveryViewHistory = "AccountRecovery.ViewHistory";
    public const string AccountRecoveryApprove = "AccountRecovery.Approve";
    public const string AccountRecoveryReject = "AccountRecovery.Reject";
    public const string AccountRecoveryRequestModification = "AccountRecovery.RequestModification";
    public static readonly IReadOnlyList<string> AccountRecoveryReviewDefaults = [AccountRecoveryViewAll, AccountRecoveryViewDetails,
        AccountRecoveryViewEvidence, AccountRecoveryViewHistory, AccountRecoveryApprove, AccountRecoveryReject, AccountRecoveryRequestModification];

    public const string FamilyMedicalAccessRequestsCreateOwn = "FamilyMedicalAccessRequests.CreateOwn";
    public const string FamilyMedicalAccessRequestsViewOwn = "FamilyMedicalAccessRequests.ViewOwn";
    public const string FamilyMedicalAccessRequestsWithdrawOwn = "FamilyMedicalAccessRequests.WithdrawOwn";
    public const string FamilyMedicalAccessRequestsResubmitOwn = "FamilyMedicalAccessRequests.ResubmitOwn";
    public const string FamilyMedicalAccessRequestsViewOwnDocuments = "FamilyMedicalAccessRequests.ViewOwnDocuments";
    public const string FamilyMedicalAccessRequestsViewAll = "FamilyMedicalAccessRequests.ViewAll";
    public const string FamilyMedicalAccessRequestsViewAdminDetails = "FamilyMedicalAccessRequests.ViewAdminDetails";
    public const string FamilyMedicalAccessRequestsDecide = "FamilyMedicalAccessRequests.Decide";
    public const string FamilyMedicalAccessRequestsRequestModification = "FamilyMedicalAccessRequests.RequestModification";
    public const string FamilyMedicalAccessRequestsViewAdminDocuments = "FamilyMedicalAccessRequests.ViewAdminDocuments";
    public const string FamilyMedicalAccessEligibilityReview = "FamilyMedicalAccessEligibility.Review";
    public const string FamilyMedicalAccessEligibilityDecide = "FamilyMedicalAccessEligibility.Decide";
    public const string FamilyMedicalAccessEligibilityRevoke = "FamilyMedicalAccessEligibility.Revoke";

    public const string MedicalRecordsViewOwn = "MedicalRecords.ViewOwn";
    public const string MedicalRecordsViewTreatingPatient = "MedicalRecords.ViewTreatingPatient";
    public const string MedicalRecordsViewDependent = "MedicalRecords.ViewDependent";
    public const string MedicalRecordsViewOwnAccessLog = "MedicalRecords.ViewOwnAccessLog";
    public const string MedicalEncounterVisibilityUpdateOwn = "MedicalEncounterVisibility.UpdateOwn";
    public const string MedicalEncounterVisibilityViewHistoryOwn = "MedicalEncounterVisibility.ViewHistoryOwn";
    public const string HiddenEncounterAccessRequestsCreate = "HiddenEncounterAccessRequests.Create";
    public const string HiddenEncounterAccessRequestsViewSent = "HiddenEncounterAccessRequests.ViewSent";
    public const string HiddenEncounterAccessRequestsViewIncoming = "HiddenEncounterAccessRequests.ViewIncoming";
    public const string HiddenEncounterAccessRequestsDecideOwn = "HiddenEncounterAccessRequests.DecideOwn";
    public const string HiddenEncounterAccessRequestsRevokeOwn = "HiddenEncounterAccessRequests.RevokeOwn";
    public const string HiddenEncounterAccessRequestsViewHistoryOwn = "HiddenEncounterAccessRequests.ViewHistoryOwn";

    public const string LabCatalogView = "LabCatalog.View";
    public const string LabCatalogCreate = "LabCatalog.Create";
    public const string LabCatalogUpdate = "LabCatalog.Update";
    public const string LabCatalogActivate = "LabCatalog.Activate";
    public const string LabCatalogDeactivate = "LabCatalog.Deactivate";
    public const string LabCatalogMerge = "LabCatalog.Merge";
    public const string LabCatalogImport = "LabCatalog.Import";
    public const string LabCatalogImportHistory = "LabCatalog.ImportHistory";
    public const string LabCatalogRequestsView = "LabCatalogRequests.View";
    public const string LabCatalogRequestsReview = "LabCatalogRequests.Review";
    public const string RadiologyCatalogView = "RadiologyCatalog.View";
    public const string RadiologyCatalogCreate = "RadiologyCatalog.Create";
    public const string RadiologyCatalogUpdate = "RadiologyCatalog.Update";
    public const string RadiologyCatalogActivate = "RadiologyCatalog.Activate";
    public const string RadiologyCatalogDeactivate = "RadiologyCatalog.Deactivate";
    public const string RadiologyCatalogMerge = "RadiologyCatalog.Merge";
    public const string RadiologyCatalogImport = "RadiologyCatalog.Import";
    public const string RadiologyCatalogImportHistory = "RadiologyCatalog.ImportHistory";
    public const string RadiologyCatalogRequestsView = "RadiologyCatalogRequests.View";
    public const string RadiologyCatalogRequestsReview = "RadiologyCatalogRequests.Review";
    public const string LabCatalogSearchActive = "LabCatalog.SearchActive";
    public const string LabCatalogRequestsCreateOwn = "LabCatalogRequests.CreateOwn";
    public const string LabCatalogRequestsViewOwn = "LabCatalogRequests.ViewOwn";
    public const string LabCatalogRequestsUpdateOwn = "LabCatalogRequests.UpdateOwn";
    public const string LabRequestsViewOwn = "LabRequests.ViewOwn";
    public const string LabRequestsManageOwnDraft = "LabRequests.ManageOwnDraft";
    public const string LabRequestsCreatePostVisitOwn = "LabRequests.CreatePostVisitOwn";
    public const string LabRequestsCancelOwn = "LabRequests.CancelOwn";
    public const string LabResultsViewOwn = "LabResults.ViewOwn";
    public const string LabResultsUploadOwn = "LabResults.UploadOwn";
    public const string LabResultsCorrectOwn = "LabResults.CorrectOwn";
    public const string LabResultsVoidOwn = "LabResults.VoidOwn";
    public const string LabResultSubmissionsViewOwn = "LabResultSubmissions.ViewOwn";
    public const string LabResultSubmissionsReviewOwn = "LabResultSubmissions.ReviewOwn";
    public const string RadiologyCatalogSearchActive = "RadiologyCatalog.SearchActive";
    public const string RadiologyCatalogRequestsCreateOwn = "RadiologyCatalogRequests.CreateOwn";
    public const string RadiologyCatalogRequestsViewOwn = "RadiologyCatalogRequests.ViewOwn";
    public const string RadiologyCatalogRequestsUpdateOwn = "RadiologyCatalogRequests.UpdateOwn";
    public const string RadiologyRequestsViewOwn = "RadiologyRequests.ViewOwn";
    public const string RadiologyRequestsManageOwnDraft = "RadiologyRequests.ManageOwnDraft";
    public const string RadiologyRequestsCreatePostVisitOwn = "RadiologyRequests.CreatePostVisitOwn";
    public const string RadiologyRequestsCancelOwn = "RadiologyRequests.CancelOwn";
    public const string RadiologyResultsViewOwn = "RadiologyResults.ViewOwn";
    public const string RadiologyResultsUploadOwn = "RadiologyResults.UploadOwn";
    public const string RadiologyResultsCorrectOwn = "RadiologyResults.CorrectOwn";
    public const string RadiologyResultsVoidOwn = "RadiologyResults.VoidOwn";
    public const string RadiologyResultSubmissionsViewOwn = "RadiologyResultSubmissions.ViewOwn";
    public const string RadiologyResultSubmissionsReviewOwn = "RadiologyResultSubmissions.ReviewOwn";
    public const string LabRequestsViewOwnIssued = "LabRequests.ViewOwnIssued";
    public const string LabResultsViewOwnCurrent = "LabResults.ViewOwnCurrent";
    public const string LabResultSubmissionsCreateOwn = "LabResultSubmissions.CreateOwn";
    public const string LabResultSubmissionsWithdrawOwn = "LabResultSubmissions.WithdrawOwn";
    public const string RadiologyRequestsViewOwnIssued = "RadiologyRequests.ViewOwnIssued";
    public const string RadiologyResultsViewOwnCurrent = "RadiologyResults.ViewOwnCurrent";
    public const string RadiologyResultSubmissionsCreateOwn = "RadiologyResultSubmissions.CreateOwn";
    public const string RadiologyResultSubmissionsWithdrawOwn = "RadiologyResultSubmissions.WithdrawOwn";
    public const string MedicalCatalogManagersViewAll = "MedicalCatalogManagers.ViewAll";
    public const string MedicalCatalogManagersViewDetails = "MedicalCatalogManagers.ViewDetails";
    public const string MedicalCatalogManagersCreate = "MedicalCatalogManagers.Create";
    public const string MedicalCatalogManagersUpdate = "MedicalCatalogManagers.Update";
    public const string MedicalCatalogManagersActivate = "MedicalCatalogManagers.Activate";
    public const string MedicalCatalogManagersDeactivate = "MedicalCatalogManagers.Deactivate";
    public static readonly IReadOnlyList<string> MedicalCatalogManagerDefaults = [LabCatalogView, LabCatalogCreate, LabCatalogUpdate, LabCatalogActivate, LabCatalogDeactivate, LabCatalogMerge, LabCatalogImport, LabCatalogImportHistory, LabCatalogRequestsView, LabCatalogRequestsReview, RadiologyCatalogView, RadiologyCatalogCreate, RadiologyCatalogUpdate, RadiologyCatalogActivate, RadiologyCatalogDeactivate, RadiologyCatalogMerge, RadiologyCatalogImport, RadiologyCatalogImportHistory, RadiologyCatalogRequestsView, RadiologyCatalogRequestsReview];
    public static readonly IReadOnlyList<string> DiagnosticDoctorDefaults = [LabCatalogSearchActive, LabCatalogRequestsCreateOwn, LabCatalogRequestsViewOwn, LabCatalogRequestsUpdateOwn, LabRequestsViewOwn, LabRequestsManageOwnDraft, LabRequestsCreatePostVisitOwn, LabRequestsCancelOwn, LabResultsViewOwn, LabResultsUploadOwn, LabResultsCorrectOwn, LabResultsVoidOwn, LabResultSubmissionsViewOwn, LabResultSubmissionsReviewOwn, RadiologyCatalogSearchActive, RadiologyCatalogRequestsCreateOwn, RadiologyCatalogRequestsViewOwn, RadiologyCatalogRequestsUpdateOwn, RadiologyRequestsViewOwn, RadiologyRequestsManageOwnDraft, RadiologyRequestsCreatePostVisitOwn, RadiologyRequestsCancelOwn, RadiologyResultsViewOwn, RadiologyResultsUploadOwn, RadiologyResultsCorrectOwn, RadiologyResultsVoidOwn, RadiologyResultSubmissionsViewOwn, RadiologyResultSubmissionsReviewOwn];
    public static readonly IReadOnlyList<string> DiagnosticPatientDefaults = [LabRequestsViewOwnIssued, LabResultsViewOwnCurrent, LabResultSubmissionsCreateOwn, LabResultSubmissionsViewOwn, LabResultSubmissionsWithdrawOwn, RadiologyRequestsViewOwnIssued, RadiologyResultsViewOwnCurrent, RadiologyResultSubmissionsCreateOwn, RadiologyResultSubmissionsViewOwn, RadiologyResultSubmissionsWithdrawOwn];

    public const string DrugCatalogView = "DrugCatalog.View";
    public const string DrugCatalogCreate = "DrugCatalog.Create";
    public const string DrugCatalogUpdate = "DrugCatalog.Update";
    public const string DrugCatalogActivate = "DrugCatalog.Activate";
    public const string DrugCatalogDeactivate = "DrugCatalog.Deactivate";
    public const string DrugCatalogMerge = "DrugCatalog.Merge";
    public const string DrugCatalogImport = "DrugCatalog.Import";
    public const string DrugCatalogImportHistory = "DrugCatalog.ImportHistory";
    public const string DrugCatalogRequestsView = "DrugCatalogRequests.View";
    public const string DrugCatalogRequestsReview = "DrugCatalogRequests.Review";
    public const string DrugCatalogSearchActive = "DrugCatalog.SearchActive";
    public const string DrugCatalogRequestsCreateOwn = "DrugCatalogRequests.CreateOwn";
    public const string DrugCatalogRequestsViewOwn = "DrugCatalogRequests.ViewOwn";
    public const string DrugCatalogRequestsUpdateOwn = "DrugCatalogRequests.UpdateOwn";
    public const string PrescriptionsViewOwn = "Prescriptions.ViewOwn";
    public const string PrescriptionsManageOwnDraft = "Prescriptions.ManageOwnDraft";
    public const string PrescriptionsCorrectOwn = "Prescriptions.CorrectOwn";
    public const string PrescriptionsVoidOwn = "Prescriptions.VoidOwn";
    public const string PrescriptionsViewOwnCompleted = "Prescriptions.ViewOwnCompleted";
    public const string DrugCatalogManagersViewAll = "DrugCatalogManagers.ViewAll";
    public const string DrugCatalogManagersViewDetails = "DrugCatalogManagers.ViewDetails";
    public const string DrugCatalogManagersCreate = "DrugCatalogManagers.Create";
    public const string DrugCatalogManagersUpdate = "DrugCatalogManagers.Update";
    public const string DrugCatalogManagersActivate = "DrugCatalogManagers.Activate";
    public const string DrugCatalogManagersDeactivate = "DrugCatalogManagers.Deactivate";

    public static readonly IReadOnlyList<string> DrugCatalogManagerDefaults = [DrugCatalogView, DrugCatalogCreate, DrugCatalogUpdate, DrugCatalogActivate, DrugCatalogDeactivate, DrugCatalogMerge, DrugCatalogImport, DrugCatalogImportHistory, DrugCatalogRequestsView, DrugCatalogRequestsReview];
    public static readonly IReadOnlyList<string> PrescriptionDoctorDefaults = [DrugCatalogSearchActive, DrugCatalogRequestsCreateOwn, DrugCatalogRequestsViewOwn, DrugCatalogRequestsUpdateOwn, PrescriptionsViewOwn, PrescriptionsManageOwnDraft, PrescriptionsCorrectOwn, PrescriptionsVoidOwn];
    public const string DoctorsViewAll = "Doctors.ViewAll";
    public const string DoctorsViewDetails = "Doctors.ViewDetails";
    public const string DoctorsApprove = "Doctors.Approve";
    public const string DoctorsReject = "Doctors.Reject";
    public const string DoctorsSuspend = "Doctors.Suspend";
    public const string DoctorsReactivate = "Doctors.Reactivate";
    public const string RolesView = "Roles.View";
    public const string PermissionsView = "Permissions.View";
    public const string RolePermissionsManage = "RolePermissions.Manage";
    public const string DoctorOnboardingViewOwn = "DoctorOnboarding.ViewOwn";
    public const string DoctorProfileViewOwn = "DoctorProfile.ViewOwn";
    public const string DoctorProfileUpdateOwn = "DoctorProfile.UpdateOwn";
    public const string PatientProfileViewOwn = "PatientProfile.ViewOwn";
    public const string SuperAdminsViewAll = "SuperAdmins.ViewAll";
    public const string SuperAdminsViewDetails = "SuperAdmins.ViewDetails";
    public const string SuperAdminsCreate = "SuperAdmins.Create";
    public const string SuperAdminsUpdate = "SuperAdmins.Update";
    public const string SuperAdminsActivate = "SuperAdmins.Activate";
    public const string SuperAdminsDeactivate = "SuperAdmins.Deactivate";
    public const string SuperAdminsDelete = "SuperAdmins.Delete";
    public const string SuperAdminsRestore = "SuperAdmins.Restore";
    public const string SpecializationsView = "Specializations.View";
    public const string SpecializationsCreate = "Specializations.Create";
    public const string SpecializationsUpdate = "Specializations.Update";
    public const string SpecializationsActivate = "Specializations.Activate";
    public const string SpecializationsDeactivate = "Specializations.Deactivate";
    public const string SpecializationsDelete = "Specializations.Delete";
    public const string SpecializationsRestore = "Specializations.Restore";
    public const string DoctorSpecializationsViewOwn = "DoctorSpecializations.ViewOwn";
    public const string DoctorSpecializationsSubmitOwn = "DoctorSpecializations.SubmitOwn";
    public const string DoctorSpecializationsResubmitOwn = "DoctorSpecializations.ResubmitOwn";
    public const string DoctorSpecializationRequestsViewAll = "DoctorSpecializationRequests.ViewAll";
    public const string DoctorSpecializationRequestsViewDetails = "DoctorSpecializationRequests.ViewDetails";
    public const string DoctorSpecializationRequestsAdjust = "DoctorSpecializationRequests.Adjust";
    public const string DoctorSpecializationRequestsApprove = "DoctorSpecializationRequests.Approve";
    public const string DoctorSpecializationRequestsReject = "DoctorSpecializationRequests.Reject";
    public const string DoctorSpecializationRequestsRequestModification = "DoctorSpecializationRequests.RequestModification";
    public const string DoctorPracticeLocationViewOwn = "DoctorPracticeLocation.ViewOwn";
    public const string DoctorPracticeLocationManageOwn = "DoctorPracticeLocation.ManageOwn";
    public const string PatientsSearchBasic = "Patients.SearchBasic";
    public const string PatientsRegister = "Patients.Register";
    public const string PatientProfileUpdateOwn = "PatientProfile.UpdateOwn";
    public const string PatientContactsViewOwn = "PatientContacts.ViewOwn";
    public const string PatientContactsManageOwn = "PatientContacts.ManageOwn";
    public const string FamiliesViewOwn = "Families.ViewOwn";
    public const string FamiliesManageOwn = "Families.ManageOwn";
    public const string FamilyRelationshipRequestsCreate = "FamilyRelationshipRequests.Create";
    public const string FamilyRelationshipRequestsViewOwn = "FamilyRelationshipRequests.ViewOwn";
    public const string FamilyRelationshipRequestsResubmitOwn = "FamilyRelationshipRequests.ResubmitOwn";
    public const string FamilyRelationshipRequestsCreateAssisted = "FamilyRelationshipRequests.CreateAssisted";
    public const string FamilyRelationshipRequestsViewAssisted = "FamilyRelationshipRequests.ViewAssisted";
    public const string FamilyRelationshipRequestsResubmitAssisted = "FamilyRelationshipRequests.ResubmitAssisted";
    public const string FamilyRelationshipRequestsViewAll = "FamilyRelationshipRequests.ViewAll";
    public const string FamilyRelationshipRequestsViewDetails = "FamilyRelationshipRequests.ViewDetails";
    public const string FamilyRelationshipRequestsApprove = "FamilyRelationshipRequests.Approve";
    public const string FamilyRelationshipRequestsReject = "FamilyRelationshipRequests.Reject";
    public const string FamilyRelationshipRequestsRequestModification = "FamilyRelationshipRequests.RequestModification";
    public const string DoctorPracticesViewOwn = "DoctorPractices.ViewOwn";
    public const string DoctorPracticesManageOwn = "DoctorPractices.ManageOwn";
    public const string DoctorPracticesActivateOwn = "DoctorPractices.ActivateOwn";
    public const string DoctorPracticeConfigurationViewOwn = "DoctorPracticeConfiguration.ViewOwn";
    public const string DoctorPracticeConfigurationManageOwn = "DoctorPracticeConfiguration.ManageOwn";
    public const string DoctorPracticeBrandingViewOwn = "DoctorPracticeBranding.ViewOwn";
    public const string DoctorPracticeBrandingManageOwn = "DoctorPracticeBranding.ManageOwn";
    public const string DoctorPracticeScheduleViewOwn = "DoctorPracticeSchedule.ViewOwn";
    public const string DoctorPracticeScheduleManageOwn = "DoctorPracticeSchedule.ManageOwn";
    public const string DoctorPracticeSegmentsViewOwn = "DoctorPracticeSegments.ViewOwn";
    public const string DoctorPracticeSegmentsManageOwn = "DoctorPracticeSegments.ManageOwn";
    public const string DoctorPracticePricingViewOwn = "DoctorPracticePricing.ViewOwn";
    public const string DoctorPracticePricingManageOwn = "DoctorPracticePricing.ManageOwn";
    public const string ReceptionUsersViewOwn = "ReceptionUsers.ViewOwn";
    public const string ReceptionUsersManageOwn = "ReceptionUsers.ManageOwn";
    public const string ReceptionAssignmentsViewOwn = "ReceptionAssignments.ViewOwn";
    public const string ReceptionAssignmentsManageOwn = "ReceptionAssignments.ManageOwn";
    public const string PracticeReservationsManage = "PracticeReservations.Manage";
    public const string PracticeQueueManage = "PracticeQueue.Manage";
    public const string PracticePaymentsRecord = "PracticePayments.Record";
    public const string PracticeWalkInsCreate = "PracticeWalkIns.Create";
    public const string ReservationsViewOwn = "Reservations.ViewOwn";
    public const string ReservationsCreateOwn = "Reservations.CreateOwn";
    public const string ReservationsCancelOwn = "Reservations.CancelOwn";
    public const string ReservationsRescheduleOwn = "Reservations.RescheduleOwn";
    public const string ReservationsViewDependents = "Reservations.ViewDependents";
    public const string ReservationsCreateDependents = "Reservations.CreateDependents";
    public const string ReservationsCancelDependents = "Reservations.CancelDependents";
    public const string ReservationsRescheduleDependents = "Reservations.RescheduleDependents";
    public const string DoctorPracticeReservationsViewOwn = "DoctorPracticeReservations.ViewOwn";
    public const string DoctorPracticeReservationsCancelOwn = "DoctorPracticeReservations.CancelOwn";
    public const string DoctorPracticeReservationsRescheduleOwn = "DoctorPracticeReservations.RescheduleOwn";
    public const string PracticeReservationsView = "PracticeReservations.View";
    public const string PracticeReservationsCreate = "PracticeReservations.Create";
    public const string PracticeReservationsCancel = "PracticeReservations.Cancel";
    public const string PracticeReservationsReschedule = "PracticeReservations.Reschedule";
    public const string PracticeReservationsRestoreNoShow = "PracticeReservations.RestoreNoShow";
    public const string ReservationsViewAdministrative = "Reservations.ViewAdministrative";
    public const string PracticeTicketsView = "PracticeTickets.View";
    public const string PracticeTicketsCheckIn = "PracticeTickets.CheckIn";
    public const string PracticeTicketsForceCheckIn = "PracticeTickets.ForceCheckIn";
    public const string PracticeTicketsCreateWalkIn = "PracticeTickets.CreateWalkIn";
    public const string PracticeTicketsRecordPayment = "PracticeTickets.RecordPayment";
    public const string PracticeTicketsCall = "PracticeTickets.Call";
    public const string PracticeTicketsManualCall = "PracticeTickets.ManualCall";
    public const string PracticeTicketsRestoreNoShow = "PracticeTickets.RestoreNoShow";
    public const string PracticeTicketsCancel = "PracticeTickets.Cancel";
    public const string DoctorPracticeTicketsViewOwn = "DoctorPracticeTickets.ViewOwn";
    public const string DoctorPracticeTicketsCallOwn = "DoctorPracticeTickets.CallOwn";
    public const string DoctorPracticeTicketsConfirmNoResponseOwn = "DoctorPracticeTickets.ConfirmNoResponseOwn";
    public const string DoctorPracticeTicketsManualCallOwn = "DoctorPracticeTickets.ManualCallOwn";
    public const string DoctorPracticeTicketsRestoreNoShowOwn = "DoctorPracticeTickets.RestoreNoShowOwn";
    public const string DoctorPracticeTicketsCancelOwn = "DoctorPracticeTickets.CancelOwn";
    public const string DoctorPracticeTicketsStartOwn = "DoctorPracticeTickets.StartOwn";
    public const string DoctorPracticeTicketsCompleteOwn = "DoctorPracticeTickets.CompleteOwn";
    public const string TicketsViewOwn = "Tickets.ViewOwn";
    public const string PracticePaymentsView = "PracticePayments.View";
    public const string PracticePaymentsCorrect = "PracticePayments.Correct";
    public const string PracticePaymentsRefund = "PracticePayments.Refund";
    public const string DoctorPracticePaymentsViewOwn = "DoctorPracticePayments.ViewOwn";
    public const string DoctorPracticePaymentsCorrectOwn = "DoctorPracticePayments.CorrectOwn";
    public const string DoctorPracticePaymentsRefundOwn = "DoctorPracticePayments.RefundOwn";
    public const string DoctorRevenueViewOwn = "DoctorRevenue.ViewOwn";
    public const string PaymentsViewOwn = "Payments.ViewOwn";
    public const string PlatformRevenueViewAggregates = "PlatformRevenue.ViewAggregates";

    public static readonly IReadOnlySet<string> RootOnly = new HashSet<string>(
        [
            SuperAdminsViewAll,
            SuperAdminsViewDetails,
            SuperAdminsCreate,
            SuperAdminsUpdate,
            SuperAdminsActivate,
            SuperAdminsDeactivate,
            SuperAdminsDelete,
            SuperAdminsRestore,
            DrugCatalogManagersViewAll,
            DrugCatalogManagersViewDetails,
            DrugCatalogManagersCreate,
            DrugCatalogManagersUpdate,
            DrugCatalogManagersActivate,
            DrugCatalogManagersDeactivate,
            MedicalCatalogManagersViewAll,
            MedicalCatalogManagersViewDetails,
            MedicalCatalogManagersCreate,
            MedicalCatalogManagersUpdate,
            MedicalCatalogManagersActivate,
            MedicalCatalogManagersDeactivate,
        ],
        StringComparer.OrdinalIgnoreCase);

    public const string MedicalEncountersViewOwn = "MedicalEncounters.ViewOwn";
    public const string MedicalEncountersStartOwn = "MedicalEncounters.StartOwn";
    public const string MedicalEncountersUpdateOwn = "MedicalEncounters.UpdateOwn";
    public const string MedicalEncountersCompleteOwn = "MedicalEncounters.CompleteOwn";
    public const string MedicalEncountersAmendOwn = "MedicalEncounters.AmendOwn";
    public const string DiagnosesViewOwn = "Diagnoses.ViewOwn";
    public const string DiagnosesManageOwn = "Diagnoses.ManageOwn";
    public const string FollowUpEligibilityViewOwn = "FollowUpEligibility.ViewOwn";
    public const string FollowUpEligibilityCreateOwn = "FollowUpEligibility.CreateOwn";
    public const string FollowUpEligibilityViewBookingEligibility = "FollowUpEligibility.ViewBookingEligibility";
    public const string MedicalEncountersViewOwnCompleted = "MedicalEncounters.ViewOwnCompleted";
    public const string DiagnosesViewOwnCompleted = "Diagnoses.ViewOwnCompleted";

    public static readonly IReadOnlyList<string> All =
    [
        DoctorsViewAll,
        DoctorsViewDetails,
        DoctorsApprove,
        DoctorsReject,
        DoctorsSuspend,
        DoctorsReactivate,
        RolesView,
        PermissionsView,
        RolePermissionsManage,
        DoctorOnboardingViewOwn,
        PatientProfileViewOwn,
        SuperAdminsViewAll,
        SuperAdminsViewDetails,
        SuperAdminsCreate,
        SuperAdminsUpdate,
        SuperAdminsActivate,
        SuperAdminsDeactivate,
        SuperAdminsDelete,
        SuperAdminsRestore,
        SpecializationsView,
        SpecializationsCreate,
        SpecializationsUpdate,
        SpecializationsActivate,
        SpecializationsDeactivate,
        SpecializationsDelete,
        SpecializationsRestore,
        DoctorSpecializationsViewOwn,
        DoctorSpecializationsSubmitOwn,
        DoctorSpecializationsResubmitOwn,
        DoctorSpecializationRequestsViewAll,
        DoctorSpecializationRequestsViewDetails,
        DoctorSpecializationRequestsAdjust,
        DoctorSpecializationRequestsApprove,
        DoctorSpecializationRequestsReject,
        DoctorSpecializationRequestsRequestModification,
        DoctorPracticeLocationViewOwn,
        DoctorPracticeLocationManageOwn,
        PatientsSearchBasic,
        PatientsRegister,
        PatientProfileUpdateOwn,
        PatientContactsViewOwn,
        PatientContactsManageOwn,
        FamiliesViewOwn,
        FamiliesManageOwn,
        FamilyRelationshipRequestsCreate,
        FamilyRelationshipRequestsViewOwn,
        FamilyRelationshipRequestsResubmitOwn,
        FamilyRelationshipRequestsCreateAssisted,
        FamilyRelationshipRequestsViewAssisted,
        FamilyRelationshipRequestsResubmitAssisted,
        FamilyRelationshipRequestsViewAll,
        FamilyRelationshipRequestsViewDetails,
        FamilyRelationshipRequestsApprove,
        FamilyRelationshipRequestsReject,
        FamilyRelationshipRequestsRequestModification,
        DoctorPracticesViewOwn,
        DoctorPracticesManageOwn,
        DoctorPracticesActivateOwn,
        DoctorPracticeConfigurationViewOwn,
        DoctorPracticeConfigurationManageOwn,
        DoctorPracticeBrandingViewOwn,
        DoctorPracticeBrandingManageOwn,
        DoctorPracticeScheduleViewOwn,
        DoctorPracticeScheduleManageOwn,
        DoctorPracticeSegmentsViewOwn,
        DoctorPracticeSegmentsManageOwn,
        DoctorPracticePricingViewOwn,
        DoctorPracticePricingManageOwn,
        ReceptionUsersViewOwn,
        ReceptionUsersManageOwn,
        ReceptionAssignmentsViewOwn,
        ReceptionAssignmentsManageOwn,
        PracticeReservationsManage,
        PracticeQueueManage,
        PracticePaymentsRecord,
        PracticeWalkInsCreate,
        DoctorProfileViewOwn,
        DoctorProfileUpdateOwn,
        // SystemPermissionIds is position-derived. New permissions must remain append-only.
        ReservationsViewOwn,
        ReservationsCreateOwn,
        ReservationsCancelOwn,
        ReservationsRescheduleOwn,
        ReservationsViewDependents,
        ReservationsCreateDependents,
        ReservationsCancelDependents,
        ReservationsRescheduleDependents,
        DoctorPracticeReservationsViewOwn,
        DoctorPracticeReservationsCancelOwn,
        DoctorPracticeReservationsRescheduleOwn,
        PracticeReservationsView,
        PracticeReservationsCreate,
        PracticeReservationsCancel,
        PracticeReservationsReschedule,
        PracticeReservationsRestoreNoShow,
        ReservationsViewAdministrative,
        PracticeTicketsView,
        PracticeTicketsCheckIn,
        PracticeTicketsForceCheckIn,
        PracticeTicketsCreateWalkIn,
        PracticeTicketsRecordPayment,
        PracticeTicketsCall,
        PracticeTicketsManualCall,
        PracticeTicketsRestoreNoShow,
        PracticeTicketsCancel,
        DoctorPracticeTicketsViewOwn,
        DoctorPracticeTicketsCallOwn,
        DoctorPracticeTicketsConfirmNoResponseOwn,
        DoctorPracticeTicketsManualCallOwn,
        DoctorPracticeTicketsRestoreNoShowOwn,
        DoctorPracticeTicketsCancelOwn,
        DoctorPracticeTicketsStartOwn,
        DoctorPracticeTicketsCompleteOwn,
        TicketsViewOwn,
        PracticePaymentsView,
        PracticePaymentsCorrect,
        PracticePaymentsRefund,
        DoctorPracticePaymentsViewOwn,
        DoctorPracticePaymentsCorrectOwn,
        DoctorPracticePaymentsRefundOwn,
        DoctorRevenueViewOwn,
        PaymentsViewOwn,
        PlatformRevenueViewAggregates,
        MedicalEncountersViewOwn,
        MedicalEncountersStartOwn,
        MedicalEncountersUpdateOwn,
        MedicalEncountersCompleteOwn,
        MedicalEncountersAmendOwn,
        DiagnosesViewOwn,
        DiagnosesManageOwn,
        FollowUpEligibilityViewOwn,
        FollowUpEligibilityCreateOwn,
        FollowUpEligibilityViewBookingEligibility,
        MedicalEncountersViewOwnCompleted,
        DiagnosesViewOwnCompleted,
        DrugCatalogView,
        DrugCatalogCreate,
        DrugCatalogUpdate,
        DrugCatalogActivate,
        DrugCatalogDeactivate,
        DrugCatalogMerge,
        DrugCatalogImport,
        DrugCatalogImportHistory,
        DrugCatalogRequestsView,
        DrugCatalogRequestsReview,
        DrugCatalogSearchActive,
        DrugCatalogRequestsCreateOwn,
        DrugCatalogRequestsViewOwn,
        DrugCatalogRequestsUpdateOwn,
        PrescriptionsViewOwn,
        PrescriptionsManageOwnDraft,
        PrescriptionsCorrectOwn,
        PrescriptionsVoidOwn,
        PrescriptionsViewOwnCompleted,
        DrugCatalogManagersViewAll,
        DrugCatalogManagersViewDetails,
        DrugCatalogManagersCreate,
        DrugCatalogManagersUpdate,
        DrugCatalogManagersActivate,
        DrugCatalogManagersDeactivate,
        LabCatalogView,
        LabCatalogCreate,
        LabCatalogUpdate,
        LabCatalogActivate,
        LabCatalogDeactivate,
        LabCatalogMerge,
        LabCatalogImport,
        LabCatalogImportHistory,
        LabCatalogRequestsView,
        LabCatalogRequestsReview,
        RadiologyCatalogView,
        RadiologyCatalogCreate,
        RadiologyCatalogUpdate,
        RadiologyCatalogActivate,
        RadiologyCatalogDeactivate,
        RadiologyCatalogMerge,
        RadiologyCatalogImport,
        RadiologyCatalogImportHistory,
        RadiologyCatalogRequestsView,
        RadiologyCatalogRequestsReview,
        LabCatalogSearchActive,
        LabCatalogRequestsCreateOwn,
        LabCatalogRequestsViewOwn,
        LabCatalogRequestsUpdateOwn,
        LabRequestsViewOwn,
        LabRequestsManageOwnDraft,
        LabRequestsCreatePostVisitOwn,
        LabRequestsCancelOwn,
        LabResultsViewOwn,
        LabResultsUploadOwn,
        LabResultsCorrectOwn,
        LabResultsVoidOwn,
        LabResultSubmissionsViewOwn,
        LabResultSubmissionsReviewOwn,
        RadiologyCatalogSearchActive,
        RadiologyCatalogRequestsCreateOwn,
        RadiologyCatalogRequestsViewOwn,
        RadiologyCatalogRequestsUpdateOwn,
        RadiologyRequestsViewOwn,
        RadiologyRequestsManageOwnDraft,
        RadiologyRequestsCreatePostVisitOwn,
        RadiologyRequestsCancelOwn,
        RadiologyResultsViewOwn,
        RadiologyResultsUploadOwn,
        RadiologyResultsCorrectOwn,
        RadiologyResultsVoidOwn,
        RadiologyResultSubmissionsViewOwn,
        RadiologyResultSubmissionsReviewOwn,
        LabRequestsViewOwnIssued,
        LabResultsViewOwnCurrent,
        LabResultSubmissionsCreateOwn,
        LabResultSubmissionsWithdrawOwn,
        RadiologyRequestsViewOwnIssued,
        RadiologyResultsViewOwnCurrent,
        RadiologyResultSubmissionsCreateOwn,
        RadiologyResultSubmissionsWithdrawOwn,
        MedicalCatalogManagersViewAll,
        MedicalCatalogManagersViewDetails,
        MedicalCatalogManagersCreate,
        MedicalCatalogManagersUpdate,
        MedicalCatalogManagersActivate,
        MedicalCatalogManagersDeactivate,
        MedicalRecordsViewOwn,
        MedicalRecordsViewTreatingPatient,
        MedicalRecordsViewDependent,
        MedicalRecordsViewOwnAccessLog,
        MedicalEncounterVisibilityUpdateOwn,
        MedicalEncounterVisibilityViewHistoryOwn,
        HiddenEncounterAccessRequestsCreate,
        HiddenEncounterAccessRequestsViewSent,
        HiddenEncounterAccessRequestsViewIncoming,
        HiddenEncounterAccessRequestsDecideOwn,
        HiddenEncounterAccessRequestsRevokeOwn,
        HiddenEncounterAccessRequestsViewHistoryOwn,
        FamilyMedicalAccessRequestsCreateOwn,
        FamilyMedicalAccessRequestsViewOwn,
        FamilyMedicalAccessRequestsWithdrawOwn,
        FamilyMedicalAccessRequestsResubmitOwn,
        FamilyMedicalAccessRequestsViewOwnDocuments,
        FamilyMedicalAccessRequestsViewAll,
        FamilyMedicalAccessRequestsViewAdminDetails,
        FamilyMedicalAccessRequestsDecide,
        FamilyMedicalAccessRequestsRequestModification,
        FamilyMedicalAccessRequestsViewAdminDocuments,
        FamilyMedicalAccessEligibilityReview,
        FamilyMedicalAccessEligibilityDecide,
        FamilyMedicalAccessEligibilityRevoke,
        .. Phase18PermissionNames.All,
        .. Phase18PartTwoPermissionNames.All,
        PatientsRegisterFull,
        PatientsRegistrationMatch,
        PatientClaimsViewAll,
        PatientClaimsViewDetails,
        PatientClaimsViewEvidence,
        PatientClaimsApprove,
        PatientClaimsReject,
        PatientClaimsRequestModification,
        PatientDuplicatesView,
        PatientDuplicatesResolve,
        .. NotificationOwnDefaults,
        .. NotificationAdminDefaults,
        .. DoctorPatientDefaults,
        .. Wasla.Domain.Subscriptions.SubscriptionPermissionNames.All,
        .. FamilySelfServicePermissionNames.All,
        .. FamilyExtensionPermissionNames.All,
        .. MedicalDocumentPermissionNames.All,
        .. DependentDiagnosticPermissionNames.All,
        .. FamilyGovernancePermissionNames.All,
        .. AccountRecoveryReviewDefaults,
    ];

    public static readonly IReadOnlySet<string> ReceptionAssignmentScoped = new HashSet<string>(
        [
            .. Phase18PermissionNames.ReceptionDefaults,
            .. Phase18PartTwoPermissionNames.ReceptionDefaults,
            PatientsRegisterFull,
            PatientsRegistrationMatch,
            PatientsSearchBasic,
            PatientsRegister,
            PracticeReservationsView,
            PracticeReservationsCreate,
            PracticeReservationsCancel,
            PracticeReservationsReschedule,
            PracticeReservationsRestoreNoShow,
            PracticeQueueManage,
            PracticePaymentsRecord,
            PracticeWalkInsCreate,
            PracticeTicketsView,
            PracticeTicketsCheckIn,
            PracticeTicketsForceCheckIn,
            PracticeTicketsCreateWalkIn,
            PracticeTicketsRecordPayment,
            PracticeTicketsCall,
            PracticeTicketsManualCall,
            PracticeTicketsRestoreNoShow,
            PracticeTicketsCancel,
            PracticePaymentsView,
            PracticePaymentsCorrect,
            PracticePaymentsRefund,
            FollowUpEligibilityViewBookingEligibility
        ],
        StringComparer.OrdinalIgnoreCase);

    public static readonly IReadOnlySet<string> PendingDoctorOnboarding = new HashSet<string>(
        [
            Wasla.Domain.Subscriptions.SubscriptionPermissionNames.ViewOwn,
            DoctorOnboardingViewOwn,
            DoctorSpecializationsViewOwn,
            DoctorSpecializationsSubmitOwn,
            DoctorSpecializationsResubmitOwn,
            DoctorPracticeLocationViewOwn,
            DoctorPracticeLocationManageOwn
        ],
        StringComparer.OrdinalIgnoreCase);
}

public static class SystemPermissionIds
{
    public static Guid For(string permissionName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(permissionName);
        var index = PermissionNames.All
            .Select((name, position) => (name, position))
            .Single(item => string.Equals(item.name, permissionName, StringComparison.Ordinal))
            .position + 1;
        return Guid.Parse($"20000000-0000-0000-0000-{index:D12}");
    }
}
