# Dual-channel patient identity and authentication

## Repository state

Implementation branch `feature/dual-channel-patient-identity` was created from `main` at `ac9d03aea0d641a7cf282a5ecaf0cc7c2407369d`. The local branch, `origin/main`, and the remote `main` resolved to that commit at the start. The workspace was clean. This report and the [API handoff](API-HANDOFF.md) are part of the implementation commit.

## Decision coverage

The acceptance identifiers in the table refer to the approved task brief. Automated evidence is described under the corresponding validation headings below.

| Decision | Implementation and primary source | Acceptance and coverage |
| --- | --- | --- |
| D01 Patient-only registration | `ApplicationUser.cs` and `PatientIdentityWorkflow.cs` restrict the mobile path to patient accounts. Existing doctor registration retains mandatory email. | AC-01–03, AC-16. Mobile registration and trust/access regressions. |
| D02 Email and WhatsApp OTP | `AuthenticationOutbox.cs` and `AuthenticationDeliveryProcessor.cs` separate credential traffic from operational notification rules. Email uses the existing renderer and SMTP transport. WhatsApp uses the existing WAHA sender and readiness probe. | AC-08–10, AC-27–28. Mocked readiness, send, Unknown, and resend tests. Live device receipt is a release gate. |
| D03 Typed password login | `Authentication.cs` resolves username, email, and eligible mobile through separate indexed lookups. Untyped matches must resolve to one account. | AC-04–05, AC-15–16. Canonical mobile representations, contact-number rejection, JWT and `/me` tests. |
| D04 Unique mobile credential | `SecurityConfigurations.cs` applies filtered uniqueness to verified mobile and keeps contact phone indexing nonunique. | AC-06–07, AC-34. Native SQL Server concurrent enrollment and shared-contact tests. |
| D05 Nullable account email | `PatientIdentityWorkflow.cs`, `Registration.cs`, and `JwtAccessTokenService.cs` support mobile-only onboarding and null-safe token issuance. Optional registration email gets an explicit enrollment-required result. | AC-01–03, AC-29–30. Mobile-only registration and `/me` assertions. |
| D06 Verified password recovery | `PasswordRecovery.cs` binds the challenge and reset token to the account, original credential state, channel and destination. Non-patient email keeps the previous OTP length, lifetime and attempt configuration. | AC-08–11, AC-34. Legacy email and mobile reset, failed-attempt commit and single-use regressions. Outstanding old reset challenges require reissue. |
| D07 Credential management | `PatientCredentialManagement.cs` confirms the password, verifies the existing channel, verifies any new destination, and applies the change atomically. | AC-12–13, AC-26, AC-34. Scoped proof and idempotent completion tests. |
| D08 Mobile patient claims | `PatientClaimWorkflow.cs` and `PatientIdentityReads.cs` use typed verified subjects and attestations. The reviewer approves the target and current evidence before activation. | AC-17–19. Mobile claim test preserves historical email and links the original patient only on activation. |
| D09 Identity conflicts | `PatientClaimWorkflow.cs` and `PatientIdentityStore.cs` recheck live links, account ownership, pending slots and exact review bindings. Soft matches continue to use duplicate review. | AC-18–20. Claim, registration, and native uniqueness checks. Claims against a target with an existing account remain an account recovery matter. |
| D10 Reviewed account recovery | `AccountRecoveryWorkflow.cs` and `AccountRecoveryRequest.cs` add separate evidence revisions, permissioned case history, and fresh completion verification against the existing account and link. | AC-23–26, AC-33–34. Unauthorized staff and premature completion denial, same account and patient restoration. Evidence governance and scanner operation require release sign-off. |
| D11 Reception activation | `PatientIdentityWorkflow.cs` and `PatientActivationInvitation.cs` carry the approved channel and exact destination on the pending invitation. | AC-21–22, AC-26. Mobile OTP activation and legacy email activation regressions. |
| D12 Compatibility and migration | `20261202142415_DualChannelPatientAuthentication` expands the schema, types historical email workflow rows, and protects valid older account and patient IDs. | AC-15–16, AC-31–34. Populated native rehearsal, model snapshot and filtered-index checks. Representative production inventory is a release task. |
| D13 Legacy enrollment | `PatientCredentialManagement.cs` confirms the existing email and password before setting the first real verification timestamp. | AC-14–16. Legacy login, reset ineligibility until proof and existing-address verification test. |
| D14 Limits and provider behavior | `AuthenticationOutbox.cs`, `AuthenticationDeliveryProcessor.cs`, and `PatientIdentityWorkflow.cs` implement durable quotas, expiry, attempt accounting, scoped resend and conservative dispatch. | AC-08–10, AC-27. Canonical quota, cooldown, stale proof and Unknown tests. |
| D15 Operational compatibility | `NotificationEligibility.cs`, `FamilyRelationshipWorkflow.cs`, and the reservation recipient lookup tolerate absent email. Eligible linked accounts use the current verified email when present. WhatsApp notifications require a verified mobile that matches the current account contact number. | AC-28–31. Nullable-email API and notification routing regression checks. Synthetic mobile claim coverage retains the historical profile address without using it as the account address. |

## Architecture and security

`ApplicationUser` retains the same account key and role relations. `PatientAccountLink` remains the authority for linking the patient and the user. `PhoneNumber` and `PhoneRevision` serve contacts and operational delivery. `VerifiedMobileNumber` stores the normalized national value for authentication. `EmailVerifiedOnUtc`, `MobileVerifiedOnUtc`, and `LegacyPatientEmailLogin` govern authentication eligibility. Email recovery requires actual evidence of email ownership for patients in transition. Login by an existing legacy email remains available.

Onboarding, claims, invitations, password reset, credential changes, and account recovery each enforce their workflow state. OTPs are generated with the existing cryptographic protector, and stored HMACs bind the applicable challenge, channel, exact destination and request or account context. An opaque proof is purpose-specific. Mutation proofs are consumed with the successful transaction. Failed OTP accounting commits before the API returns the rejection. Account security snapshots include existing password and verified credential values and timestamps. They are scoped to a workflow and do not extend JWT claims.

The existing `Wasla:PatientIdentity` SQL application lock coordinates identity workflows and delivery admission. Recovery review and claim review use row versions, and updated `ApplicationUser` credentials are optimistic concurrency predicates. SQL filtered indexes remain authoritative for final races. Booking retains its existing lock order. The worker holds the identity lock through final admission and request initiation. The provider response is awaited after releasing the lock. An in-flight message may arrive after a concurrent change, and its stale proof will fail validation.

Authentication delivery writes ciphertext in `AuthenticationDeliveries` in the same transaction as the source. Data Protection isolates payloads by message, purpose, channel, exact destination and account context. Operational notification inspection endpoints have no access to the table. The worker redacts terminal payloads and stores only delivery metadata. A started submission with ambiguous acceptance becomes `Unknown` and cannot be automatically replayed. Definitive transient WAHA rejections use bounded retries. Email transport exceptions with uncertain acceptance are treated conservatively as `Unknown`. The next user-requested OTP follows the normal cooldown and rate limit.

Recovery review is scoped to persisted SuperAdmin permissions in the `AccountRecovery.*` catalog. The seven permission IDs are appended after 371 existing entries and classified as SuperAdmin governance. The case resolves the subject through an exact account identifier and matching demographics. A reviewer confirms the current document revision and exact linked patient, then approves a limited completion window. Completing recovery replaces the mobile and password on the same account, retires inaccessible email from authentication, preserves the previous address in restricted case metadata, and invalidates superseded proofs. The workflow reuses the existing private evidence validation, storage, authorization and audit patterns. The evidence retention worker for claims does not purge recovery case evidence. Existing JWTs may remain valid until their configured expiration.

## Database migration

Migration `20261202142415_DualChannelPatientAuthentication` follows `20261202091907_WhatsAppFullNotificationIntegration`. The migration covers these tables.

| Table | Changes |
| --- | --- |
| `ApplicationUsers` | Nullable `Email`, verification timestamps, `VerifiedMobileNumber`, and `LegacyPatientEmailLogin`. Filtered unique indexes for email and verified mobile. Checks for non-patient email, patient-only mobile, coherent timestamp pairs and valid legacy state. Existing username and contact-phone indexes stay in place. |
| `PatientOnboardingChallenges` | Channel and a marker for context-bound OTP hashes, with an index for scope and recent issuance. |
| `PatientClaimRequests`, `PatientIdentityAttestations` | Claimant channel, exact approval binding and activation proof metadata where applicable. Open-claim and replay indexes incorporate the verified subject channel. Existing evidence and histories remain in their tables. |
| `PatientActivationInvitations` | Channel, OTP requirement, and completion replay metadata. One live pending invitation slot per verified-mobile candidate destination. |
| `PasswordResetChallenges` | Selected channel, exact destination and credential binding. Outstanding legacy reset authorizations become invalid and can be requested again. |
| `AuthenticationDeliveries` | Protected payload, source, rate-limit metadata, expiry, lease, provider admission and terminal outcome. |
| `PatientCredentialChanges` | Operation expiry, exact trusted and proposed destinations, scoped OTP and completion state. |
| `AccountRecoveryRequests`, `AccountRecoveryEvidence`, `AccountRecoveryHistory` | Existing account and patient binding, protected media references, revisions, reviewer decisions, and completion state. A filtered index allows one actionable approved case per account. |

Historical channel rows default to Email. The migration marks eligible existing patient email logins for transition and leaves verification timestamps unassigned. It does not normalize historical phones, replace passwords, update account links, or change patient, family, and clinical keys. Historical auth email outbox rows retain delivery history while the rendered credential fields are scrubbed. Pending or processing legacy credential sends become suppressed and require reissue. Existing invitation and onboarding proof formats are accepted with the corresponding original HMAC key during the transition. For key rotation, restart affected OTP requests and reissue outstanding invitations. Claim records and evidence survive reissue.

The legacy `NormalizedEmail` columns in the onboarding and activation tables remain in place for schema compatibility. Interpret these fields with the row's channel. For WhatsApp rows, the value is the normalized mobile destination. Claim and attestation subject columns follow the same convention with `ClaimantChannel`.

For rollout planning, obtain a protected backup and inventory account categories, phone format and duplicate counts, active invitations, outstanding resets, legacy verification evidence, and the protected key ring using an isolated representative copy. The repository rehearsal uses synthetic SQL Server data. Stop dispatchers during an authorized schema transition and confirm the new worker and grants are available before restoring traffic. Downgrade checks fail if persisted feature use would discard credential, delivery, or recovery state. After feature use, retain the compatible schema and use a forward fix. Restoring a pre-change backup is a separate operator decision.

## Configuration

The approved appsettings enable `PatientAuthentication:MobileEnabled` and `PatientAuthentication:WhatsAppDeliveryEnabled`. The first controls eligible mobile sign-in and workflows. The second separately controls authentication delivery. WAHA transport settings provide the validated HTTPS URL, session and API key. Authentication OTPs operate independently of [WhatsApp notification activation and clinical release](../phase17/WHATSAPP-FULL-INTEGRATION.md).

| Setting under `PatientAuthentication` | Default |
| --- | --- |
| `OtpLength`, `OtpLifetimeMinutes`, `MaximumAttempts` | 6 digits, 10 minutes, 5 attempts |
| `ResendCooldownSeconds`, `DestinationRequestsPerHour` | 60 seconds per purpose and destination, 5 issuances per destination across purposes |
| `AccountRequestsPerHour`, `IpRequestsPerHour` | 10 for known account, 120 for trusted request client IP |
| `ContinuationLifetimeMinutes`, `CredentialChangeLifetimeMinutes` | 30 minutes each |
| `DeliveryPollingSeconds`, `DeliveryBatchSize`, `DeliveryRetrySeconds` | 5 seconds, 20 messages, 30 seconds |
| `DeliveryMaxAttempts`, `DeliveryMaxReadinessDeferrals` | 3 send attempts, up to 8 readiness deferrals |
| `RecoveryReviewLifetimeDays`, `RecoveryCompletionLifetimeHours` | 30 days for review, 48 hours for approved completion |

Provide `PasswordReset__HmacSecret` through approved private runtime configuration. The checked-in value is empty. Rotate any shared historical configuration value that has been exposed. OTP limits for the new patient flows come from `PatientAuthentication`. The existing `PasswordReset` settings still supply the reset token lifetime, HMAC and legacy non-patient OTP policy. Use the existing `MedicalRecord` Data Protection key ring and certificate settings with access limited to the service identity. In a multi-instance deployment the application instances need a common key ring. Retain prior Data Protection keys until the relevant ciphertext has expired or been redacted. HMAC rotation invalidates outstanding proofs and changes the derived IP rate-limit keys.

## Validation evidence

### Environment

Windows 10 x64, .NET SDK `10.0.401`, .NET runtime `10.0.12`, SQL Server 2022 Express `16.0.1000.6` on a local instance. SQL tests use unique disposable databases. API tests use isolated fixtures and synthetic identities. Provider tests substitute an in-process WAHA transport and do not send messages externally.

### Baseline checks

At `ac9d03aea0d641a7cf282a5ecaf0cc7c2407369d`, `dotnet restore Wasla.sln`, `dotnet restore BuildingBlock.sln`, `dotnet build Wasla.sln --no-restore`, and `dotnet build BuildingBlock.sln --no-restore` succeeded. Both builds reported zero warnings and errors. Baseline unit tests passed `620/620`, architecture tests passed `27/27`, and BuildingBlock tests passed `328/328` using `dotnet test <project> --no-build`.

```powershell
dotnet test tests/Wasla.Tests.Unit/Wasla.Tests.Unit.csproj --no-build --logger 'trx;LogFileName=dual-baseline-unit.trx'
dotnet test tests/Wasla.Tests.Architecture/Wasla.Tests.Architecture.csproj --no-build --logger 'trx;LogFileName=dual-baseline-architecture.trx'
dotnet test src/BuildingBlock/BuildingBlock.Tests/BuildingBlock.Tests.csproj --no-build --logger 'trx;LogFileName=dual-baseline-buildingblock.trx'
```

The baseline native-enabled integration invocation used `dotnet test tests/Wasla.Tests.Integration/Wasla.Tests.Integration.csproj --no-build --logger 'trx;LogFileName=dual-baseline-integration.trx' --blame-hang-timeout 75s`. It reported 230 passes and no completed test failures or skips before the host aborted. Serilog reported locked log files, and the blame collector listed the Phase 18 Part Two migration and a Phase 16 hardening test as in progress. The cause of the host abort was not conclusively established.

### Build

The updated Wasla solution restored successfully. Windows test hosts locked the shared integration output during one build. The final implementation build used `dotnet build Wasla.sln --no-restore --artifacts-path E:/Wasla/TestResults/dual-verified-artifacts -m:2 -v:q` and succeeded with zero warnings and zero errors. `dotnet build BuildingBlock.sln --no-restore -m:2 -v:q` also succeeded with zero warnings and zero errors.

### Wasla unit tests

`dotnet test tests/Wasla.Tests.Unit/Wasla.Tests.Unit.csproj --no-build --artifacts-path E:/Wasla/TestResults/dual-verified-artifacts --logger 'trx;LogFileName=dual-checked-unit.trx'` passed 620 tests with zero failures or skips.

### Architecture tests

`dotnet test tests/Wasla.Tests.Architecture/Wasla.Tests.Architecture.csproj --no-build --artifacts-path E:/Wasla/TestResults/dual-verified-artifacts --logger 'trx;LogFileName=dual-checked-architecture.trx'` passed 27 tests with zero failures or skips.

### BuildingBlock regression tests

`dotnet test src/BuildingBlock/BuildingBlock.Tests/BuildingBlock.Tests.csproj --no-build --logger 'trx;LogFileName=dual-final-buildingblock.trx'` passed 328 tests with zero failures or skips.

### Targeted integration tests

The final implementation passed 24 of 24 targeted integration tests with zero failures or skips. The run included disposable SQL Server activation and profile races, populated migration and concurrent mobile enrollment, mobile registration and reset resend, durable OTP attempts with indistinguishable rejection for neutral receipts, protected delivery rollback, claims, credential management, recovery, and Swagger contract verification.

```powershell
dotnet test tests/Wasla.Tests.Integration/Wasla.Tests.Integration.csproj --no-build --artifacts-path E:/Wasla/TestResults/dual-verified-artifacts --filter 'FullyQualifiedName~DualChannelPatientAuthentication|FullyQualifiedName~Phase5FinalBoundaryTests|FullyQualifiedName~Phase5FinalTransactionTests|FullyQualifiedName~Phase5FinalContractTests|FullyQualifiedName~Phase5FinalIdentityTransitionTests|FullyQualifiedName~TrustAccessApiTests' --logger 'trx;LogFileName=dual-closure-targeted.trx' --logger 'console;verbosity=normal' --blame-hang-timeout 100s --blame-hang-dump-type none
```

`WASLA_SQLSERVER_CONNECTION_STRING` selected the local SQL Server instance. The fixtures replaced the catalog with unique names. Test logging used a dedicated file with sharing enabled to avoid the baseline log locks.

### Broad integration regression

The final build's two complementary integration groups covered all 630 discovered cases with the general SQL Server opt-in disabled. The Phase group had 193 passes, zero failures, and 114 skips. The other group had 199 passes, zero failures, and 124 skips. Across both groups, 237 cases skipped for native SQL Server configuration and one skipped for browser opt-in. The TRX files retain the per-test results. The final targeted run above separately exercised native identity, migration, and concurrency cases on SQL Server.

```powershell
dotnet test tests/Wasla.Tests.Integration/Wasla.Tests.Integration.csproj --no-build --artifacts-path E:/Wasla/TestResults/dual-verified-artifacts --filter 'FullyQualifiedName~Wasla.Tests.Integration.Phase' --logger 'trx;LogFileName=dual-closure-phase-shard.trx' --blame-hang-timeout 150s --blame-hang-dump-type none
dotnet test tests/Wasla.Tests.Integration/Wasla.Tests.Integration.csproj --no-build --artifacts-path E:/Wasla/TestResults/dual-verified-artifacts --filter 'FullyQualifiedName!~Wasla.Tests.Integration.Phase' --logger 'trx;LogFileName=dual-closure-other-shard.trx' --blame-hang-timeout 150s --blame-hang-dump-type none
```

### SQL Server migration and concurrency

The populated rehearsal applied the preceding migration to a uniquely named local SQL Server database, seeded a historical patient, account link and credential email row, then applied the dual-channel migration. The checks confirmed that IDs, password hash, and the existing link survived. The legacy email remained eligible for transition login without a fabricated verification timestamp. The old queued credential body was removed and its send was suppressed. Two concurrent enrollment updates for equivalent mobile representations produced one winner. Three accounts could still share the same contact phone. Two mobile-only accounts could both store null email.

`dotnet ef migrations has-pending-model-changes --project src/Wasla/Wasla.Infrastructure.EntityFrameworkCore.SqlServer --startup-project src/Wasla/Wasla.Api --context WaslaDbContext --no-build` reported no pending model changes. `dotnet ef migrations script 20261202091907_WhatsAppFullNotificationIntegration 20261202142415_DualChannelPatientAuthentication --idempotent --no-build --project src/Wasla/Wasla.Infrastructure.EntityFrameworkCore.SqlServer --startup-project src/Wasla/Wasla.Api --context WaslaDbContext --output TestResults/dual-channel-patient-authentication.sql` generated the upgrade script.

### Authentication delivery validation

The isolated WAHA tests exercise readiness deferral without a POST, E.164 addressing, an ambiguous provider outcome, ciphertext removal, suppression of automatic replay, and invalidation after resend. API tests read protected local payloads through a test-only mailbox. Provider and device receipt were outside the isolated test environment.

### Earlier feature-branch runs

The initial focused integration run passed 8 tests, including the populated native migration. The first broad targeted run completed with 47 passes and two failed assertions for the former contact email and plaintext outbox behavior. The first broad native-enabled run reached its `660000` ms session limit with 68 passing, two failures in those same assertions, and one opt-in browser skip. The checks were updated to assert the approved contact and protected delivery behavior. A subsequent set of 42 targeted checks had 41 passes and one failure in the old outbox fault injection. The test now injects the failure into the authentication delivery interface and keeps the rollback and evidence compensation assertions. The next targeted run caught an incorrect expected HTTP `400` in the new negative reset test. The final test asserts the existing validation status `422` and compares stable error codes through OTP exhaustion.

A broad run without the native SQL Server variable reached the same session limit with 172 passed, zero failed, and 126 skipped. These broad runs used earlier implementation builds before the final reset response assertion and rollback test correction. The tests with native SQL dependencies remain separately covered where selected in the final targeted run.

### Release readiness

Production verification includes a representative migration rehearsal for the authentication schema, authorized WAHA session and device receipt checks, recovery evidence governance, operational monitoring and frontend integration. ClamAV is optional and disabled in Production appsettings. Recovery uploads still use the existing file validation and private storage controls. Those checks do not detect malware. Existing JWT lifetime behavior is the approved limitation. See the [frontend API handoff](API-HANDOFF.md).

## Final assessment

| Area | Status |
| --- | --- |
| Backend implementation | Implemented on the feature branch. |
| Validation | Partial overall. The final targeted suite passed, including the SQL Server migration and selected native concurrency scenarios. The full native-enabled suite did not finish in this environment. |
| Frontend integration | Pending. The API and OpenAPI contracts are available for integration. |
| Production readiness | Not ready. The release prerequisites above remain open. |
