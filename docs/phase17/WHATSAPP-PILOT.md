# WhatsApp reservation notification pilot

## Repository

The implementation branch is `feature/whatsapp-reservation-notifications`, based on `main` at `365dd3657720c6b292705a5d1a9130819dff401c`. The fetched GitHub branch matched the reviewed commit. There were no intervening changes. The Phase 17 event matrix, reminder delivery window, Email ownership rules, and family operational authority addenda govern the existing reservation behavior.

## Implementation

| Existing event | Template version 1 |
| --- | --- |
| `Reservation.Created` | Reservation Confirmed |
| `Reservation.Rescheduled` | Reservation Rescheduled |
| `Reservation.Cancelled` | Reservation Cancelled |
| `Appointment.ReminderDue` | Appointment Reminder |
| `Reservation.RestoredFromNoShow` | Reservation Restored |

The existing reservation transaction captures the event and intent. The dispatcher uses the existing source lock, recipient resolution, and logical delivery identity. It saves the WhatsApp delivery and its outbox message in the same dispatch transaction that advances the intent. Each channel retains its own path. Legacy booking Email ownership and `OwnReservationEmails` continue to determine which existing path queues Email. The existing reminder scheduler still supplies the committed appointment UTC snapshot, revision, and 15-minute window. WhatsApp renders the committed local appointment time after revision validation using the existing Email date and time formatting.

The allowlist narrows the existing eligible audience to an exact active ApplicationUser and linked Patient. The account phone must normalize to the approved number and its current phone revision must match the approval. Before each request, the worker rechecks the account, link, phone, consent, ownership evidence, family operational authority, and source eligibility. The guard uses the existing reservation lock through HTTP request initiation. It commits a short serializable SQL transaction before the request and releases the source lock before awaiting the network response. A source change that commits before admission is visible to the guard. A later source change can proceed while the provider responds.

The application defines the sender, message, result, and template contracts. The infrastructure adapter calls `POST /api/sendText` over HTTPS, builds the routing address from the canonical phone number, and supplies the original key in the `X-Api-Key` header. Redirects are disabled and the request and response body share a bounded timeout. The adapter recognizes the GOWS successful response by its message ID and stores the message identifier without the destination prefix. Provider acceptance records successful submission. The operator confirms device receipt during the smoke test. The versioned provider source documents the [GOWS response shape](https://github.com/devlikeapro/waha/blob/2026.10.1/src/core/engines/gows/session.gows.core.ts), [pre-send session checks](https://github.com/devlikeapro/waha/blob/2026.10.1/src/core/abc/manager.abc.ts), and [send-text request](https://waha.devlike.pro/docs/how-to/send-messages/).

### Delivery and recovery

| State in administration | Meaning |
| --- | --- |
| `Queued` | Pending in the outbox, including definitively rejected sends waiting for backoff. |
| `Processing` | An outbox worker holds a claim. |
| `ProviderAccepted` | WAHA returned a valid acceptance identifier. |
| `Failed` | The provider definitively rejected the request, or the worker exhausted safely recoverable attempts. |
| `Suppressed` | The final gate denied delivery, including withdrawn consent or an outdated source. |
| `Unknown` | WAHA may have accepted a request before a timeout, connection failure, unusable response, or worker interruption. |

Each claim increments its attempt count and uses a processing token and bounded lease. An expired claim lacking a submission marker can be recovered subject to the attempt limit. A claim that expires with a marker transitions to `Unknown`. HTTP 429 and the versioned pre-send session-not-working response receive capped exponential backoff. Authentication failures and definitive request rejections terminate the automatic retry cycle. Undocumented responses, including generic upstream server failures, are ambiguous. Physical delivery can occur before Wasla receives a response, so the outbox guarantees logical uniqueness within Wasla and leaves unknown outcomes for investigation.

The existing admin list and detail routes accept `channel=WhatsApp` and the new `Processing`, `ProviderAccepted`, and `Unknown` statuses. The response includes attempt count, last attempt, safe failure code, and a row version covering the outbox row. Administrators with the existing retry permission can retry a definitively failed delivery after a fresh eligibility check. The action requires a current row version and uses the existing retry audit. Accepted, suppressed, and unknown messages cannot be retried. Patient preference requests and responses continue to use Email and InApp only. An admin frontend can adopt the additive channel and status values when it needs to display these records.

## Database

`20261201153532_WhatsAppReservationPilot` adds `WhatsAppOutboxMessages` and a nullable `ApplicationUsers.PhoneRevision` column. The new table has a primary key, a restrictive foreign key to `NotificationDeliveries`, unique indexes on `LogicalDeliveryKey` and `NotificationDeliveryId`, and polling indexes on `(Status, NextAttemptAtUtc)` and `(Status, LeaseUntilUtc)`. SQL Server generates its `rowversion`. The migration adds schema without seeding data or rewriting existing notification, preference, Email outbox, or reservation history.

An account's initial phone revision is null. Account contact updates create a new revision when the saved phone string changes, including formatting-only edits. A phone changed away and then restored still requires a fresh approval. The migration leaves existing accounts at a null revision until their next phone change.

## Configuration

The checked-in `Wasla.Api/appsettings.json` contains the following defaults.

```json
{
  "WhatsApp": {
    "Enabled": false,
    "Provider": "WAHA",
    "BaseUrl": "https://waha-wasla-waha.staxa.app",
    "ApiKey": "REPLACE_WITH_ACTUAL_WAHA_API_KEY",
    "Session": "default",
    "TimeoutSeconds": 20,
    "Pilot": {
      "Enabled": false,
      "ActivatedAtUtc": null,
      "Allowlist": []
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

Add each approved identity to `Pilot.Allowlist`. This example contains synthetic data.

```json
{
  "ApplicationUserId": "a0000000-0000-4000-8000-000000000001",
  "PatientId": "a0000000-0000-4000-8000-000000000002",
  "PhoneNumber": "+12025550100",
  "OwnershipVerified": true,
  "ConsentGranted": true,
  "PhoneRevision": null
}
```

- Use an international number with a leading `+` and a valid country code. The pilot accepts spaces, hyphens, dots, and balanced group parentheses. It compares canonical E.164 values and rejects local numbers, international dialling prefixes such as `00`, extensions, and chat IDs.
- Set `PhoneRevision` to the current account value. Omit it or use null when the database value is null. After a phone update, verify ownership and consent again and use the new revision. A queued message tied to a prior revision cannot be sent under the new approval.
- Set the original WAHA API key in the private runtime copy of `appsettings.json`. Use a UTC activation instant in `YYYY-MM-DDTHH:mm:ssZ` format. Set `Enabled` and `Pilot.Enabled` to true and leave `Outbox.Enabled` true. An invalid mapping, provider setting, or worker limit closes the WhatsApp gate. Duplicate users, patients, and canonical phones are rejected. The default worker limits shown above are unchanged from the brief.
- With the API's default configuration reload enabled, valid edits to runtime `appsettings.json` take effect without a restart after each running instance observes the file change. Replace the complete file atomically with valid JSON. Remove an entry or set its `ConsentGranted` to false to withdraw approval. Pause the pilot before an urgent change when propagation across instances cannot be confirmed. A request already initiated can finish.
- While disabled, workers leave pending rows unsubmitted. For a new pilot window, advance `ActivatedAtUtc` when re-enabling. Earlier events then remain ineligible, including previously queued work and reminders sourced from an earlier booking revision. Keeping the old boundary can resume pending, still-eligible work. Completed intents are never replayed. An in-flight request interrupted after its durable marker becomes unknown once recovery resumes.

## Synthetic template previews

All examples use `WSL-R-ABCDEF` and an appointment of 9 December 2026 at 13:35 local time.

| Event | English | Arabic |
| --- | --- | --- |
| Confirmation | Wasla<br>Your reservation has been confirmed.<br>Reservation reference: WSL-R-ABCDEF<br>Appointment: 9 Dec 2026, 01:35 PM | وصلة<br>تم تأكيد حجزك.<br>رقم الحجز: WSL-R-ABCDEF<br>الموعد: 9 ديسمبر 2026، 01:35 مساءً |
| Reschedule | Wasla<br>Your appointment has been rescheduled.<br>Reservation reference: WSL-R-ABCDEF<br>New appointment: 9 Dec 2026, 01:35 PM | وصلة<br>تم تغيير موعد حجزك.<br>رقم الحجز: WSL-R-ABCDEF<br>الموعد الجديد: 9 ديسمبر 2026، 01:35 مساءً |
| Cancellation | Wasla<br>Your reservation has been cancelled.<br>Reservation reference: WSL-R-ABCDEF | وصلة<br>تم إلغاء حجزك.<br>رقم الحجز: WSL-R-ABCDEF |
| Reminder | Wasla<br>This is a reminder of your upcoming appointment.<br>Reservation reference: WSL-R-ABCDEF<br>Appointment: 9 Dec 2026, 01:35 PM | وصلة<br>نذكّرك بموعد حجزك القادم.<br>رقم الحجز: WSL-R-ABCDEF<br>الموعد: 9 ديسمبر 2026، 01:35 مساءً |
| Restoration | Wasla<br>Your reservation has been restored.<br>Reservation reference: WSL-R-ABCDEF<br>Appointment: 9 Dec 2026, 01:35 PM | وصلة<br>تمت إعادة تفعيل حجزك.<br>رقم الحجز: WSL-R-ABCDEF<br>الموعد: 9 ديسمبر 2026، 01:35 مساءً |

## Opt-in smoke test

1. Obtain explicit Product Owner authorization for a live smoke test. Prepare a disposable local SQL Server database and a private local API runtime directory outside the Git worktree. Use synthetic practice, reservation, and patient data. Point the runtime's normal Wasla database configuration to the disposable database. Use a local SMTP test sink or an explicitly approved pilot mailbox for the Email comparison.
2. Apply the migration to the isolated database. For a local named SQL Server instance, run the following from the repository root and substitute the intended disposable catalog if needed.

   ```powershell
   dotnet ef database update 20261201153532_WhatsAppReservationPilot --project src/Wasla/Wasla.Infrastructure.EntityFrameworkCore.SqlServer --startup-project src/Wasla/Wasla.Api --connection 'Server=.\SQLEXPRESS;Database=WaslaWhatsAppPilot;Integrated Security=True;TrustServerCertificate=True'
   ```

3. Provision or identify an isolated, active pilot ApplicationUser and its linked Patient through the normal setup and account workflow. Enter the test phone on the actual account. Verify that the consenting tester controls the phone and manually record ownership evidence and explicit consent in the pilot allowlist. Confirm the IDs and phone revision against the local database. The following query takes the synthetic account ID as `@ApplicationUserId`.

   ```sql
   SELECT u.Id AS ApplicationUserId, l.PatientId, u.PhoneRevision
   FROM dbo.ApplicationUsers AS u
   JOIN dbo.PatientAccountLinks AS l ON l.ApplicationUserId = u.Id
   WHERE u.Id = @ApplicationUserId;
   ```

4. Fill the private runtime `WhatsApp` section with the original WAHA key and the approved entry. Set `ActivatedAtUtc` to the start of the approved UTC window, enable WhatsApp and the pilot, then start the existing Wasla API against the local database. Work with a reservation created after that boundary.
5. Book a new appointment through the existing patient reservation workflow. Use the reservation ID to verify that the normal `Reservation.Created` event and intent exist, the intent advances, and one WhatsApp `NotificationDelivery` and correlated outbox row appear. Check the authenticated admin delivery list with `channel=WhatsApp&eventType=Reservation.Created`. Verify the attempt and `ProviderAccepted` state. Have the tester confirm receipt on the device separately.
6. Reschedule through the existing authorized workflow and verify `Reservation.Rescheduled` and the new local time. For a reminder, create or reschedule sufficiently before the existing lead-time cutoff and wait for that revision's scheduled time. Verify `Appointment.ReminderDue` within its normal window and that an invalidated revision cannot send.
7. Mark a separate synthetic reservation as no-show via the existing lifecycle and restore it through the authorized workflow. Verify `Reservation.RestoredFromNoShow`. Cancel a synthetic active reservation through its normal workflow and verify `Reservation.Cancelled`. Check provider acceptance and tester receipt for each supported event. Check that marking no-show itself never creates a WhatsApp delivery.
8. Verify the existing Email sink and InApp notifications during the same workflows. Confirm no duplicate WhatsApp row after replaying a mutation with its original idempotency key. Revoke consent, remove the entry or disable the pilot, and verify that another eligible synthetic reservation produces no WhatsApp request after the change is observed.
9. Disable both pilot flags, remove the key and allowlist from the private runtime file, and stop the pilot API. Retain only the approved minimal smoke-test evidence. Record acceptance and actual receipt separately, using delivery identifiers and safe outcomes.

## Security and readiness

The destination is derived from the verified current account phone. Family eligibility comes from reviewed operational authority for the exact adult-child pair. The rendered payload contains reservation operations data only and excludes names, clinical content, internal reasons, URLs, and authentication material. Provider requests and raw responses are excluded from application logs. Payload fields are cleared on acceptance, suppression, or unknown outcome. Pending and definitively failed records retain the approved phone and rendered text for eligible retries under current outbox access and retention controls.

Restrict the private runtime file, database, backups, and WAHA access to the approved operator and runtime identities. Keep the file outside public static roots and source control. Never copy the API key, full phone, or message text into test results or support tickets. WAHA processes destination and appointment information outside Wasla. Use of the unofficial provider beyond the pilot requires a separate privacy and production-readiness assessment, an approved retention decision, and evidence for stability, capacity, session recovery, and service availability. The free 0.5 vCPU, 512 MiB host and prior infrastructure proof of concept provide no production service guarantee.
