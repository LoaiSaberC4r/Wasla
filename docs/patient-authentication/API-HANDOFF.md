# Patient identity and authentication API handoff

The existing `/api/v1` version, normal password login, permissions, and patient account links carry through the new flows. `Email` and `WhatsApp` are verification channels. `Username`, `Email`, and `Mobile` are login identifier types. Egypt mobile inputs equivalent to `01012345678`, `+201012345678`, and `00201012345678` resolve to the same authentication number.

## Register and sign in

`POST /api/v1/patient-onboarding/start` accepts either the legacy `{ "email": "patient@example.test", "purpose": "Register" }` body or the following body. The route returns `202` with `requestId` and `message` for a syntactically valid request, including when issuance is limited or disabled.

```json
{
  "channel": "WhatsApp",
  "destination": "01012345678",
  "purpose": "Register"
}
```

Submit `{ "requestId": "<guid>", "otp": "123456" }` to `POST /api/v1/patient-onboarding/verify`. `POST /verify-email` continues to accept email onboarding OTPs. Successful verification returns `verificationToken`, `expiresOnUtc` and `nextAction`. Registration can proceed on `RegisterNew`. Other outcomes are `ClaimExisting`, `LoginOrRecovery`, and `IdentityConflict`. Treat returned tokens like credentials.

Both `POST /api/v1/patient-onboarding/register` and `POST /api/v1/auth/patients/register` accept multipart form data and require a UUID `Idempotency-Key`. Send `userName`, `nameAr`, `dateOfBirth`, `gender`, an Egyptian mobile `phoneNumber`, `password`, `confirmPassword`, and any supported profile or identity images. Send one of `emailVerificationToken` for the legacy Email flow or `verificationToken` for the channel-aware flow. `registrationChannel` is optional and must match the proof when supplied. Email registration requires the verified `email`. For WhatsApp registration, `phoneNumber` must match the proof. When the form also includes `email`, the response has `emailEnrollmentRequired: true` and enrollment happens through authentication methods after login. Successful registration returns `201` with `patientId`, `applicationUserId`, and `accountStatus: "Active"`.

```json
{
  "identifierType": "Mobile",
  "identifier": "+201012345678",
  "password": "<password>"
}
```

Send this body to `POST /api/v1/auth/login` to choose an explicit type. Existing clients can omit `identifierType`. If the same input matches identifiers belonging to different accounts, the API returns `Auth.InvalidCredentials`. Retry only with the identifier type the patient intended. Login still returns `accessToken`, `expiresOnUtc`, and `passwordChangeRequired`.

`GET /api/v1/auth/me` returns nullable `email`, contact `phoneNumber`, nullable `verifiedMobileNumber`, verification timestamps and `patientIdentityEmailVerified`, `patientIdentityMobileVerified`, and `legacyVerificationRequired`. JWTs omit the email claim when the account has no email. Use the response status and timestamps for verification indicators. Opening the patient's profile stays under `GET /api/v1/patients/me`. Profile contact updates use `PUT /api/v1/patients/me`. Its existing email proof applies to the profile contact address. Changes to sign-in email use authentication methods.

## Activate through reception or claim

`POST /api/v1/patients/full` keeps the existing multipart fields, `Idempotency-Key`, `Patients.RegisterFull` permission, and practice delegation checks. Set `activationChannel` explicitly to `Email` or `WhatsApp` to request OTP-based activation. Email uses `email`. WhatsApp uses the patient's `phoneNumber`. The response adds `activationChannel` and `activationDestinationMasked`. It retains `activationEmailMasked` as a nullable compatibility field. The returned account is `PendingActivation`.

For a claim, request a `Claim` OTP with an optional `patientReference`. Submit its `verificationToken` to `POST /api/v1/patient-onboarding/claims` with the existing multipart demographic and evidence fields and `Idempotency-Key`. The existing `emailVerificationToken` remains valid for email intake. The authorized reception `ConfirmClaimIdentity` mode of `POST /api/v1/patients/registration-matches` accepts `claimantChannel` and `claimantDestination` for an exact channel match. Review and approval use the existing patient claim admin routes and permissions. An approved WhatsApp claim requires OTP activation. A historical target email remains on the patient profile and requires reviewer acknowledgment when approving a WhatsApp claim.

Claim tracking and resubmission use `X-Onboarding-Token`. To obtain a fresh claim-scoped proof, call onboarding `start` with `purpose: "ClaimAccess"`, `claimRequestId`, and the exact `channel` and `destination`, then verify the OTP. Claim access proofs authorize tracking and the applicable claim actions on that request. Administrative claimant projections expose the channel and masked destination. The legacy claimant email field is nullable for WhatsApp claims.

1. The patient receives an opaque invitation at the bound destination. Initiate OTP delivery with `POST /api/v1/patient-onboarding/activation/start` and `{ "invitationToken": "<invitation>" }`.
2. Submit that `requestId` and OTP to `POST /api/v1/patient-onboarding/verify`. The continuation returns `nextAction: "Activate"`.
3. Call `POST /api/v1/patient-onboarding/activate` with `invitationToken`, `verificationToken`, `password`, and `confirmPassword`. A UUID `Idempotency-Key` enables identical completion replay. The response reports `requiresLogin: true`.

Legacy email invitations issued through the original request shape continue to accept the invitation token and password fields. `POST /api/v1/patient-onboarding/activation/resend` uses a UUID `Idempotency-Key`. The body accepts legacy `email` or `channel` and `destination`. For approved claims, send `claimRequestId` and a scoped `verificationToken`. An accepted resend revokes the prior invitation. The response stays neutral.

## Reset a password

`POST /api/v1/auth/forgot-password/request-otp` accepts `{ "channel": "WhatsApp", "destination": "01012345678" }` or equivalent `Email` input and returns `202`. The legacy `{ "email": "patient@example.test" }` request retains `200`. Both responses contain `requestId` and a neutral message. A patient can reset only through an eligible verified destination. Existing non-patient email recovery continues through the email route.

`POST /api/v1/auth/forgot-password/verify-otp` takes `requestId` and `otp` and returns a scoped `resetToken` and expiry. Missing, invalid, expired, and exhausted password-reset OTP challenges have the same invalid-code response. `POST /api/v1/auth/forgot-password/reset` takes `requestId`, `resetToken`, `newPassword`, and `confirmPassword`. Success returns `204`. Start again if a proof expires or the credential state changes.

## Manage sign-in methods

`GET /api/v1/patients/me/authentication-methods` uses `PatientProfile.ViewOwn`. The response has `email`, `emailVerifiedOnUtc`, `contactPhone`, `verifiedMobileNumber`, `mobileVerifiedOnUtc`, and `legacyVerificationRequired`. Mutation routes require `PatientProfile.UpdateOwn` and a live active linked patient account.

| Route under `/api/v1/patients/me/authentication-methods/change` | Request and outcome |
| --- | --- |
| `POST /start` | `currentPassword`, target `channel`, `destination`, optional `existingChannel`. To remove email, use `channel: "Email"`, `removeEmail: true`, and omit `destination`. Returns `202` with `operationId`, `stage`, `expiresOnUtc`. |
| `POST /verify-existing` | `operationId` and `otp`. Returns `AwaitNewChallenge` or `Ready`. |
| `POST /start-new` | `operationId`. Queues an OTP for the proposed destination and returns `VerifyNew`. Use the same route to reissue after cooldown. |
| `POST /verify-new` | `operationId` and `otp`. Returns `Ready`. |
| `POST /complete` | `operationId` and UUID `Idempotency-Key`. Returns `Completed`. Refresh methods afterwards. |
| `POST /cancel` | `operationId`. Cancels an open operation. |

An account in legacy transition can verify its existing email using `channel: "Email"` and that exact address. To enroll mobile in the same operation, use `channel: "WhatsApp"` with the new destination. The existing email receives the confirmation challenge first. For a previously verified account, choose either eligible existing channel and then verify the proposed destination. Required confirmation is still needed to remove email, and a verified mobile is required before removal.

## Recover an existing account

Use this workflow when the patient has lost access to all verified recovery destinations. The public path starts at `/api/v1/account-recovery`.

| Route | Input and result |
| --- | --- |
| `POST /start` | `destination`. Returns neutral `202` with `requestId`. |
| `POST /verify-destination` | `requestId` and `otp`. Returns `RecoverAccount` and the intake `verificationToken`. |
| `POST /requests` | Multipart `identifier`, `identifierType`, `applicantName`, `dateOfBirth`, `gender`, `identityFront`, optional `identityBack` and `birthCertificate`. Send `X-Onboarding-Token` and `Idempotency-Key`. Returns `201` with `requestId`, `status`, and `trackingToken`. |
| `GET /requests/{id}` | `X-Recovery-Token`. Returns status, evidence revision, expiry, `rowVersion`, and `requiresLogin`. |
| `POST /requests/{id}/resubmit` | Same multipart fields plus `rowVersion`, with `X-Recovery-Token` and `Idempotency-Key`. Available after `ModificationRequested`. |
| `POST /requests/{id}/completion/start` | `X-Recovery-Token`. On `ApprovedPendingVerification`, returns `202` for a fresh WhatsApp challenge. |
| `POST /requests/{id}/completion/verify` | `requestId`, `otp`, and `X-Recovery-Token`. Returns a `CompleteRecovery` proof for this request. |
| `POST /requests/{id}/complete` | `verificationToken`, `password`, `confirmPassword`, `X-Recovery-Token`, and `Idempotency-Key`. Returns `Completed` and `requiresLogin: true`. |
| `POST /requests/{id}/cancel` | `X-Recovery-Token`. Cancels an open request. |

Tracking tokens are exact request credentials. Keep them out of URLs, telemetry, and shared support exports. The applicant view exposes workflow state. A permissioned reviewer supplies the internal review reason. Approval permits fresh verification and completion and does not change the account by itself.

Administrative routes under `/api/v1/admin/account-recovery` require a current active SuperAdmin account and individual persisted permissions.

| Route | Permission |
| --- | --- |
| `GET /` | `AccountRecovery.ViewAll` |
| `GET /{id}` | `AccountRecovery.ViewDetails` |
| `GET /{id}/evidence/{evidenceId}` | `AccountRecovery.ViewEvidence` |
| `GET /{id}/history` | `AccountRecovery.ViewHistory` |
| `POST /{id}/approve` | `AccountRecovery.Approve` |
| `POST /{id}/reject` | `AccountRecovery.Reject` |
| `POST /{id}/request-modification` | `AccountRecovery.RequestModification` |

Review mutations accept `rowVersion`, `reason`, `targetPatientId`, and `reviewedEvidenceIds`. Approval requires the exact target patient, the current government identity evidence reference, and an unchanged link and credential state. Evidence returns a private no-store download with a safe filename.

## Errors and retry behavior

| Response | Handle as |
| --- | --- |
| `202` from a public start | A neutral request receipt. The delivery provider may be unavailable or issuance may be limited. Follow the applicable cooldown before asking the patient to retry. |
| `400` or `422` | ProblemDetails for invalid inputs or workflow proof, including `PatientOnboarding.OtpInvalidOrExpired`. |
| `401` or `403` | Sign-in or permission failure, including `Auth.InvalidCredentials`. |
| `404` | Missing or inaccessible tracked request or evidence, including `AccountRecovery.NotFound`. |
| `409` | Conflict or changed workflow state. Examples include `Identity.AlreadyRegistered`, `PatientActivation.InvalidOrExpired`, `PatientAuthentication.InvalidOrExpired`, and `AccountRecovery.ConcurrencyConflict`. Reload progress if a row version changed. |
| `429` | A bounded attempt or request limit. Use `Retry-After` when present. |

Use the same idempotency key when retrying an identical mutation after a transport failure. Use a fresh key for a changed submission. The previous key does not grant access to any workflow. Active JWTs continue until their usual expiry.
