# Wasla WhatsApp transactional notifications

General Availability uses the Phase 17 notification pipeline and existing account relationships. It replaces the manual allowlist and individual consent rules described in the [historical reservation pilot](WHATSAPP-PILOT.md). Operational delivery remains disabled in the repository until an operator supplies a rollout timestamp and enables it. Authentication OTPs use a separate delivery workflow.

- **Patients** need an eligible, linked account with an OTP-verified mobile credential. The account's current contact phone and verified mobile must normalize to the same destination. Existing family operational authority still applies to supported reservations. Email-only accounts retain their eligible Email and InApp channels.
- **Doctors and Reception** use their exact account's registered mobile number under the approved trust policy. Existing event, status, ownership, assignment and first-login rules still apply. These accounts do not need mobile OTP verification for notifications.
- **Clinical WhatsApp** requires the independent `WhatsApp:Privacy:ClinicalReleaseApproved` switch and authorization for the linked patient themself. The generic availability message contains no medical details, identifiers, attachments or unauthenticated links. The switch is checked again before provider submission.

The dispatcher queues notifications automatically for eligible recipients. Any ambiguous shared destination is suppressed. Phone matching never establishes account identity or family authority.

## Routing and coverage

Business workflows commit source history and the corresponding notification event and intent together. Reservations, clinical documents, and doctor approval, rejection, and suspension reuse their existing Phase 17 events. Doctor reactivation reuses `Doctor.Approved` and selects its own template from the associated status transition. Other lifecycle events use WhatsApp-only intents. The subscription workflow stages those intents alongside its existing Email outbox entries and stores a typed presentation snapshot of the catalog label and purchased period end. Dispatch builds an independent WhatsApp delivery and outbox entry in the same commit. Existing guarded Email and InApp routing and direct Email senders retain their ownership and eligibility rules.

All WhatsApp templates use version 1. The preferred language comes from the existing notification preferences, with Arabic as the fallback. Reservation dates use the durable appointment revision. The other templates use fixed customer-facing copy or the allowed fields listed below. The Email key also identifies the WhatsApp template in the catalog. Historical reservation outbox rows and their new equivalents retain their pilot event codes. [Synthetic Arabic and English previews](WHATSAPP-PREVIEWS.md)

| ID | Email and WhatsApp catalog key | Business trigger and durable source | Recipient and final source guard | WhatsApp fields | Channels | Local automated evidence |
|---|---|---|---|---|---|---|
| 01 | `Authentication.PasswordResetOtp` | Existing password reset challenge | Existing Email rules | — | Email. WhatsApp restricted | Catalog and renderer rejection |
| 02 | `Patient.EmailVerificationOtp` | Existing identity Email challenge | Existing Email rules | — | Email. WhatsApp restricted | Catalog and renderer rejection |
| 03 | `Patient.AccountActivation` | Existing activation invitation or resend | Existing Email rules | — | Email. WhatsApp restricted | Catalog and renderer rejection |
| 04 | `Doctor.RegistrationReceived` | Initial Pending doctor status history | Exact doctor account. Still pending on that transition | Fixed copy | Email, WhatsApp | Registration source and mock submission |
| 05 | `Doctor.AccountApproved` | `Doctor.Approved` from Pending, status-history ID | Exact doctor account. Current approval | Fixed copy | Email, eligible InApp, WhatsApp | API history and source capture |
| 06 | `Doctor.RegistrationRejected` | `Doctor.Rejected`, status-history ID | Exact doctor account. Current rejection | Fixed copy | Email, eligible InApp, WhatsApp | API history and source capture |
| 07 | `Doctor.AccountSuspended` | `Doctor.Suspended`, status-history ID | Exact doctor account. Current suspension | Fixed copy | Email, eligible InApp, WhatsApp | API history and source capture |
| 08 | `Doctor.AccountReactivated` | `Doctor.Approved` from Suspended, status-history ID | Exact doctor account. Current reactivation | Fixed copy | Email, existing Phase 17 InApp, WhatsApp | API history and source capture |
| 09 | `Doctor.SpecializationChangesRequested` | ModificationRequested review history ID | Exact doctor account. Review and revision still current | Fixed copy | Email, WhatsApp | API history and source capture |
| 10 | `Patient.IdentityClaimUpdate` | Submit, resubmit, request changes, reject, or finish linking. Claim action-history ID | Exact claim-linked active patient. Linking history must be current. Earlier actions have no authorized account binding in the current workflow | Fixed generic copy | Existing Email workflow, WhatsApp where bound | Unlinked suppression and linked payload |
| 11 | `Family.RelationshipApproved` | Approved relationship review history ID | Exact submitter with the original PatientAccountLink. Current review revision and state | Fixed copy | Email, WhatsApp | Review action and submitter payload |
| 12 | `Family.RelationshipRejected` | Rejected relationship review history ID | Same submitter and current revision rule | Fixed copy | Email, WhatsApp | Review action and submitter payload |
| 13 | `Family.RelationshipChangesRequested` | ModificationRequested relationship review history ID | Same submitter and current revision rule | Fixed copy | Email, WhatsApp | Review action and submitter payload |
| 14 | `Reception.AccountCreated` | Newly created Reception and ApplicationUser, Reception ID and initial account-state revision | Exact active reception account and current approved owner. First login is eligible. Existing assignments must retain that owner's scope | Fixed copy | Email, WhatsApp | API account creation and mock submission |
| 15 | `Reservation.Confirmed` | `Reservation.Created`, reservation history ID and appointment revision | Patient or authorized operational family recipient. Active current revision | Public reference and local appointment | Existing Email owner, InApp, WhatsApp | SQL Server and mock submission |
| 16 | `Reservation.Rescheduled` | `Reservation.Rescheduled`, reschedule history ID and new revision | Same recipient. Active current revision | Public reference and new local appointment | Existing Email owner, InApp, WhatsApp | SQL Server and mock submission |
| 17 | `Reservation.Cancelled` | `Reservation.Cancelled`, cancellation history ID, including doctor suspension | Same recipient. Source remains cancelled | Public reference | Existing Email owner, InApp, WhatsApp | SQL Server and mock submission |
| 18 | `Reservation.AppointmentReminder` | `Appointment.ReminderDue`, appointment revision | Same recipient. Current appointment, open operational day, active practice and original 15-minute reminder window | Public reference and local appointment | Guarded Email, InApp, WhatsApp | SQL Server and mock submission |
| 19 | `Reservation.RestoredFromNoShow` | `Reservation.RestoredFromNoShow`, restore history ID and appointment revision | Same recipient. Active current revision | Public reference and local appointment | Guarded Email, InApp, WhatsApp | SQL Server and mock submission |
| 20 | `Clinical.MedicalUpdateAvailable` | Seven Phase 17 clinical events listed below | Patient-self permission, active linked account, current source visibility and independent clinical release approval | Fixed generic copy | Independently gated Email, InApp and WhatsApp | Clinical event capture and independent gates |
| 21 | `Subscription.TrialStarted` | Committed lifetime trial start, period lifecycle key | Exact approved doctor, active trial and matching purchased-period revision | Localized plan label and period end | Email, WhatsApp | Lifecycle source capture |
| 22 | `Subscription.TrialReminder` | Persisted trial reminder due before expiry, period + revision + offset + schedule ID | Same doctor. Current active trial and queued reminder | Same commercial fields | Email, WhatsApp | Lifecycle source capture |
| 23 | `Subscription.TrialExpired` | Current trial D0 schedule or the existing lifecycle fallback | Same doctor. Expired trial and current period revision | Same commercial fields | Email, WhatsApp | Lifecycle source capture |
| 24 | `Subscription.TrialExtended` | Committed trial extension, period + extension revision | Same doctor. Current active trial and extension | Same commercial fields | Email, WhatsApp | Lifecycle source capture |
| 25 | `Subscription.PaidActivated` | Immediate paid activation, actual scheduled start, or applicable upgrade. Period activation key or change-request key | Same doctor. Active paid period and matching purchase snapshot | Same commercial fields | Email, WhatsApp | Immediate dispatch and scheduled source |
| 26 | `Subscription.PaidReminder` | Persisted non-D0 paid reminder, period + offset + schedule ID | Same doctor. Current active paid period, queued reminder and successor guard | Same commercial fields | Email, WhatsApp | Reminder source and successor policy |
| 27 | `Subscription.Expired` | Existing paid D0 or legacy expiry lifecycle path | Same doctor. Current expired period and applicable successor guard | Same commercial fields | Email, WhatsApp | D0 expiry source and duplicate prevention |

The clinical identity covers `Prescription.Available` (finalized version ID), `Lab.RequestAvailable` and `Radiology.RequestAvailable` (publish history ID), `Lab.OfficialResultAvailable` and `Radiology.OfficialResultAvailable` (recorded history and current version), and `DiagnosticResult.Corrected` and `DiagnosticResult.Voided` (action history and current official version). Each event retains its Phase 17 visibility checks and exact patient recipient. Patient uploads, private drafts and family proxies remain outside this route.

The event idempotency key combines event type, source type, source ID and source event key. The existing unique delivery identity includes the intent, channel and recipient. The WhatsApp outbox remains unique on both the delivery ID and logical delivery key. Subscription source revalidation compares the period terms, dates and trial extension revision with the captured revision and checks the reminder ID when present. The same paid activation key serves immediate and scheduled paths.

## Readiness and send admission

The worker claims due work using the existing conditional SQL update and a bounded lease. It checks `GET /api/sessions/{session}` through the provider-independent readiness probe. The tagged WAHA API returns the session name and status, and the send route checks session state before invoking the engine. `WORKING` continues. `STARTING`, `STOPPED`, `FAILED`, `SCAN_QR_CODE`, HTTP authentication failures, transport failures and invalid responses defer with bounded backoff. A QR state requires an operator to relink the session. The worker makes no provider calls when there is no due work. [Tagged session controller](https://github.com/devlikeapro/waha/blob/c42f68ab25b93fd77f583e17477cbcc9d14471cc/src/api/sessions.controller.ts) · [Tagged send controller](https://github.com/devlikeapro/waha/blob/c42f68ab25b93fd77f583e17477cbcc9d14471cc/src/api/chatting.controller.ts)

Deferral writes a safe reason and the next check time. A deferral consumes zero POST attempts and leaves the submission marker empty. Reminder expiry constrains the next readiness check. Exhausted readiness or expired work is suppressed. The worker releases its claim after deferral. A temporary dependency, configuration, scope or processing error remains inside the WhatsApp worker and uses a bounded pause with safe diagnostics.

After readiness, a short serializable admission transaction rechecks current ownership and lease, activation, privacy, destination and phone revision, recipient authority, source status and expiry. The source lock is held through request initiation and released before awaiting the response. The SQL transaction commits before any POST. A mutation committed before admission is visible to the guard. A request already initiated can still complete after a later mutation. Reservation and added workflow saves share their source lock with admission. Subscription admission uses the existing per-doctor subscription lock. Clinical eligibility and other mutable bindings are protected through the serializable admission read.

For patient deliveries, the worker also holds the existing patient identity lock through request initiation so contact and credential changes cannot commit between admission and the POST. The [Phase 17 SMTP implementation](IMPLEMENTATION.md) holds its session lock through the SMTP operation.

An accepted response must contain a valid provider identifier, with the routing prefix removed before recording it. The sender preserves definitive rejection handling for documented pre-engine WAHA session rejections and the pilot's established request/authentication rejections. Timeouts, reverse-proxy errors and malformed acceptances stay ambiguous. An interrupted worker recovers unmarked work through the claim lease and marks an interrupted submission as Unknown. Neither automatic nor administrative retry can replay Unknown. The pilot's original Unknown response was never captured, so its precise cause remains unverified.

Structured diagnostics include the delivery and logical identities, operation, numeric HTTP status when available, elapsed time, safe failure or readiness state, attempt number and sanitized provider message identifier. The worker does not persist raw provider responses. The admin API adds the `Deferred` status and safe readiness reason to existing filters and pagination. `ProviderAccepted` means the provider acknowledged the submission. Device receipt requires separate verification.

Administrative retries keep the existing permission and row-version check. Acceptance stamps the audit decision ID onto the outbox row. Terminal outcome and audit completion commit together. The completion action records `ProviderAccepted`, `Failed`, `Suppressed` or `Unknown` for that accepted decision and actor. An existing uncorrelated audit entry remains historical.

## Egyptian mobile numbers and historical data

The approved registration region is Egypt `EG`, calling code `+20`. Valid mobile inputs beginning `010`, `011`, `012` or `015` are validated with libphonenumber metadata, stored in national format and compared canonically in E.164. The shared policy accepts international and `00` dialing forms and bounded spaces, dots, hyphens and grouping parentheses. For example, `01012345678`, `+201012345678` and `0020 10 1234 5678` store as `01012345678` and send to `201012345678@c.us`. Patient record and contact fields that allow landlines retain that capability, and practice business contact storage retains its existing policy.

`PhoneRevision` follows the canonical contact number and is also rotated when a patient establishes or replaces a verified mobile credential, including account recovery. Cosmetic contact changes preserve the revision. Changing away and back cannot restore an older revision. Dispatch, submission and administrative retry validate the current destination and binding. Queued work with an older binding is never redirected. An authenticated patient changing their own profile phone updates their exact linked account. An unchanged profile number does not overwrite a different existing account number during an Email change. Dependent and contact edits grant no account ownership.

The additive migration `20261202091907_WhatsAppFullNotificationIntegration` adds readiness and retry correlation fields, the subscription presentation snapshot, and indexed formatted-phone search columns on Patients and PatientContacts. Historical WhatsApp state values 1–6, delivery identities and Unknown rows remain intact. The two new phone indexes are nonunique and EF can query them without materializing patient rows for canonical comparison. Partial, scoped searches preserve their existing behavior. The migration does not rewrite phone records.

Before rolling back the application binary, stop WhatsApp dispatch and retain a full database backup. A pilot binary predates Deferred work and retry completion correlation. Preserve those records for a forward recovery with compatible code. The field-removing down migration requires separate review once the expanded workflow has recorded deliveries.

### Historical normalization plan

1. Run a read-only inventory in an isolated copy using the same metadata library. Classify `ApplicationUsers.PhoneNumber`, `Patients.PhoneNumber`, `PatientContacts.PhoneNumber`, `PatientClaimRequests.ApplicantPhoneNumber`, and the phone columns in current child onboarding intake records. Keep immutable child intake revisions as historical evidence. Report counts by format and canonical duplicate group, without exporting full phone numbers.
2. Stage only valid Egyptian mobile numbers whose canonical value is unchanged by conversion. Record table, row identifier, expected original value, national value and account phone revision where present in protected, short-lived staging. Exclude invalid, ambiguous, foreign, landline, null and already-normalized values. Shared canonical phone values remain separate records.
3. In a disposable SQL Server rehearsal, update only a row whose current value and concurrency token still match the staged record, and keep PhoneRevision unchanged. Bounded batches can safely re-run after interruption. Confirm that E.164 and recipient eligibility are unchanged, unrelated row counts match, and historical Unknown stays Unknown.
4. Keep a secured pre-change snapshot and an inverse staged update that requires the expected normalized value and unchanged phone revision. Review run time and locks before production. Production normalization requires a separate Product Owner decision.

## Configuration

The root `appsettings.json` is the configuration entry point. Operational WhatsApp ships disabled. Preserve the configured WAHA transport and use the authorized API key for the target environment. The existing `Notifications:Enabled` and `Notifications:DispatchEnabled` switches remain prerequisites. `Notifications:OwnReservationEmails` continues to determine reservation Email ownership.

```json
{
  "PhoneNumbers": {
    "DefaultRegion": "EG",
    "SupportedRegions": ["EG"]
  },
  "WhatsApp": {
    "Enabled": false,
    "Provider": "WAHA",
    "BaseUrl": "https://waha.example.test",
    "ApiKey": "<redacted>",
    "Session": "default",
    "TimeoutSeconds": 20,
    "Readiness": {
      "TimeoutSeconds": 10,
      "InitialRetryDelaySeconds": 30,
      "MaxRetryDelaySeconds": 300,
      "MaxDeferrals": 8
    },
    "Activation": {
      "ActivatedAtUtc": null
    },
    "Privacy": {
      "ClinicalReleaseApproved": false
    },
    "Outbox": {
      "Enabled": true,
      "PollingIntervalSeconds": 15,
      "BatchSize": 10,
      "ClaimLeaseSeconds": 120,
      "MaxAttempts": 5,
      "InitialRetryDelaySeconds": 60,
      "MaxRetryDelaySeconds": 3600
    }
  }
}
```

To activate, set `WhatsApp:Enabled=true` and set `WhatsApp:Activation:ActivatedAtUtc` to the actual rollout instant in UTC ISO 8601 format with a trailing `Z`. Retain that value across restarts and do not backdate it. Both the source occurrence and creation must be at or after that boundary. Missing, malformed or future activation leaves delivery inactive. Completed intents and historical records are never replayed, and previously accepted, suppressed and unknown deliveries remain terminal. Reloaded configuration is observed before submission. A request already in flight can complete.

`PatientAuthentication:MobileEnabled` and `PatientAuthentication:WhatsAppDeliveryEnabled` govern authentication independently of notification activation and clinical policy. Authentication still requires valid WAHA transport settings. The configured phone region remains Egypt. No new migration or per-recipient database updates are required for General Availability.

## Isolated manual verification

Use a disposable Wasla database, an isolated WAHA instance or local mock, synthetic accounts, and individually authorized test destinations. Configure the activation boundary before creating the synthetic source records. Verify patient mobiles through the existing OTP flows and register staff test phones in their accounts. Keep a separate pre-activation source to verify historical suppression.

| Scenario | Action and expected evidence |
|---|---|
| Doctor 04–09 | Register a doctor, verify receipt wording, approve, suspend, then reactivate. Reject a different pending doctor. Request changes on a pending specialization review. Inspect each status-history or review revision and verify the exact doctor and safe copy. Run dispatch after each action for the positive cases. Run two actions before dispatch for the stale case. |
| Claim 10 | Submit and review an unlinked claim and verify WhatsApp suppression. Complete an approved synthetic claim's account linking with a verified mobile that matches its contact phone and verify only the generic update. Compare the verified Email invitation behavior separately. |
| Family 11–13 | Submit three eligible requests as a synthetic adult and have a reviewer approve, reject and request changes. Verify the original submitter receives each case. Resubmit before dispatch in a fourth case and verify the prior review is suppressed. |
| Reception 14 | Create a new reception account through the owning doctor and validate the approved current binding at first login. Verify the message contains no initial password or username. Associate an existing account with another permitted workflow and verify onboarding is not duplicated. |
| Reservations 15–19 | Create, reschedule, cancel, run the appointment reminder while the revision is current, and restore a separate no-show. Verify legacy and guarded Email ownership in their respective configurations. Compare family operational authority cases with patient-self bookings. |
| Clinical 20 | In isolation, finalize a prescription, publish lab and radiology requests, record an official result of each kind, correct one result and void one result. Each uses the same generic copy and current source. Enable the clinical gate in isolation and verify patient-self delivery. Disable the gate before an admitted source's queued message is processed and verify zero submissions. Repeat with a family proxy and verify no clinical delivery. |
| Subscriptions 21–27 | Start a trial, process a non-D0 trial reminder, extend the trial, then expire it. Activate a paid period immediately, process a non-D0 paid reminder and let it expire without a successor. Separately schedule a paid period and verify activation occurs only when it becomes active. Repeat the scheduler scan and verify stable IDs. Confirm a paid successor suppresses its predecessor's reminders. |
| Credentials 01–03 | Run password reset, Email verification and activation. Verify WhatsApp creates zero outbox payloads and the existing challenge lifetime and attempts remain in effect. |
| Cold start | Return `STARTING` or HTTP 503 from the isolated provider before returning `WORKING`. Confirm Deferred, zero attempts and no submission marker during startup, then one accepted POST. Change source or recipient during deferral and verify suppression after readiness. |
| Egyptian local input | Register or update a test recipient with `01012345678`. Verify direct national storage, compare with an equivalent international representation, and confirm E.164 admission and WAHA chat ID formation. |

For every eligible case, record the committed workflow outcome, source event and revision, intent, recipient, versioned template and unique delivery and outbox keys. Verify readiness and final admission before checking the provider identifier. Verify device receipt and message content separately on the test device. Inspect the independent Email and InApp result wherever those channels apply. Repeat the original mutation or scheduler scan and confirm that it cannot queue the same logical delivery twice. Do not replay a historical Unknown delivery.

Use the authorized admin list with `channel=WhatsApp`, event type and delivery status. The following isolated read-only query excludes destinations and rendered text.

```sql
SELECT e.EventType, e.SourceType, e.SourceEventKey, e.SourceRevisionKey,
       i.Status AS IntentStatus, d.Id AS DeliveryId, d.TemplateCode, d.TemplateVersion,
       w.Status AS OutboxStatus, w.AttemptCount, w.ReadinessDeferralCount,
       w.NextAttemptAtUtc, w.SubmissionStartedAtUtc, w.FailureCode, w.ProviderMessageId
FROM dbo.WhatsAppOutboxMessages AS w
JOIN dbo.NotificationDeliveries AS d ON d.Id = w.NotificationDeliveryId
JOIN dbo.NotificationIntents AS i ON i.Id = d.NotificationIntentId
JOIN dbo.NotificationEvents AS e ON e.Id = d.NotificationEventId
WHERE e.SourceId = @SyntheticSourceId
ORDER BY w.CreatedAtUtc;
```

## Publish and operator handoff

Publish to an empty directory, verify `PhoneNumbers.dll` and the libphonenumber entry in `Wasla.Api.deps.json`, and inspect the transitive runtime assemblies. Point the published API at a disposable SQL Server database in a local test environment and check `/health`. Keep external delivery disabled and use a synthetic seed phone to exercise assembly loading. The tests can use an isolated server named by `WASLA_SQLSERVER_CONNECTION_STRING`. This test setting is independent of the application's private `appsettings.json`.

For an authorized future IIS rollout, stop the site or place it in maintenance, keep a complete rollback artifact, protect runtime configuration and App_Data, stage and verify the complete publish directory, then switch files and restart. A file lock or failed extraction requires a verified clean replacement before restart. The exact server-side cause of the pilot's assembly loading failure remains unconfirmed.

The historical pilot configuration and validation records describe the earlier rollout. For General Availability use the configuration above and the [Production deployment guide](../../deploy/family-production/README.md). Provider acceptance and live device receipt require separate verification.
