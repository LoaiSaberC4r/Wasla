# WhatsApp implementation and validation report

| Repository reference | Value |
|---|---|
| Reviewed remote and local base | `main` at `41e9ecf1d75fb50c585e381d428920d799531f5a` |
| Working branch | `feature/whatsapp-full-notification-integration` |
| Implementation commit | `d5cedb36390e01eb58e7cc81cd0b2a8a675fa792` |
| Additional verification commit | `14699fbc63aa858a518ffcac155c1eedd54022cd` |
| Additive migration | `20261202091907_WhatsAppFullNotificationIntegration` |

The [implementation guide](WHATSAPP-FULL-INTEGRATION.md) contains the 27-template matrix, exact triggers and recipient rules, approved mobile storage decision, source-ordering guarantee, final configuration, isolated smoke scenarios, and operator procedures. The catalog contains 23 operational identities, one operational identity behind the independent clinical gate, and three blocked credential identities. The changes reuse the existing notification intent and delivery pipeline, WhatsApp outbox, and provider-independent sender. Default Email and InApp routing, reservation Email ownership, and existing permissions remain in place.

## Findings and disposition

| Item | Status | Result |
|---|---|---|
| WA-FIX-01 | Implemented | Provider readiness defers due work before the submission marker and transport attempt. Backoff is bounded, including eventual suppression and reminder expiry. |
| WA-FIX-02 | Implemented | Provider operation, numeric HTTP status, duration, safe classification and sanitized acceptance ID are available in structured logs. Ambiguous POSTs stay Unknown. |
| WA-FIX-03 | Implemented | Configuration, scope resolution and cycle processing failures stay inside the WhatsApp worker. Cancellation exits the worker gracefully. |
| WA-FIX-04 | Locally tested | A clean Release publish contains `PhoneNumbers.dll` version `9.0.44.0` and `libphonenumber-csharp/9.0.44` in the dependency manifest. The App_Data exclusion check passed. |
| WA-FIX-05 | Implemented | Shared metadata-based Egyptian validation, national write format and E.164 comparison. Eligible legacy representations are searchable through additive nonunique indexes. |
| WA-FIX-06 | Implemented | Formatting-only changes preserve PhoneRevision. Actual changes rotate the revision and invalidate earlier ownership and consent. Exact linked self-profile changes update the patient account, independent of Email verification. |
| WA-FIX-07 | Implemented | Durable claim and lease ownership, short source admission and current authority validation. Provider readiness and the POST response wait run outside business SQL transactions. |
| WA-FIX-08 | Implemented | Administrative retry decisions retain the actor and accepted decision ID. The terminal outcome audit commits with the outbox update. |
| WA-FIX-09 | Implemented | Exact patient, doctor, reception, family submitter and linked claimant policies. Deferred status is additive to admin filtering. Clinical consent and release are independent. |
| WA-FIX-10 | Local validation and baseline CI review | The specific unit failure on reviewed main was reproduced locally and corrected by restoring safe checked-in defaults. Feature-branch CI evidence is unavailable under the repository workflow's main-push and pull-request triggers. |

## Baseline CI

- Run `46826440371` at `615a992f` passed restore, Release build, publish exclusion and 588 unit tests. Integration output recorded a subscription migration model mismatch, prescription PDF generation errors and SQL connection failures before the job was cancelled. It produced no final integration count. SQL Server concurrency, architecture and compatibility stages were skipped. [Baseline job](https://github.com/LoaiSaberC4r/Wasla/actions/runs/46826440371/job/143272570277)
- Run `46843784383` at the reviewed base passed restore, Release build and publish exclusion. Unit tests recorded 587 passed and one failed. The failed case was `WhatsAppPilotTests.Binds_the_checked_in_appsettings_and_safe_reloads`, which expected disabled committed settings. Integration, SQL Server concurrency, architecture and compatibility stages were skipped. The local base run reproduced the same unit failure. [Reviewed job](https://github.com/LoaiSaberC4r/Wasla/actions/runs/46843784383/job/143330780364)

## Test environment

Local verification uses Windows, .NET SDK 10.0.401 and SQL Server 2022 Express 16.0.1000.6. SQL fixtures create uniquely named disposable databases using integrated authentication. Provider tests use synthetic credentials, a mock HTTP handler or a fake sender. The smoke process binds to loopback, uses a disposable database and disables external delivery.

## Local verification

| Check | Passed | Failed | Skipped | Evidence |
|---|---:|---:|---:|---|
| Final unit suite | 620 | 0 | 0 | `final-unit.trx` |
| Architecture | 27 | 0 | 0 | `commit-architecture.trx` |
| BuildingBlock Foundation and frozen API compatibility | 328 | 0 | 0 | `buildingblock.trx` |
| Focused WhatsApp, clinical, subscription and migration integration | 39 | 0 | 0 | `commit-focused.trx` |
| Additional business workflow verification | 19 | 0 | 0 | `workflow-final.trx` |
| Phase 17, Email outbox and subscription migration regressions | 66 | 0 | 0 | `notification-regressions.trx` |
| Full integration gate | 510 | 3 | 1 | `full-integration.trx` |
| Full SQL Server concurrency gate | 102 | 1 | 0 | `full-sql.trx` |
| Isolated archive migration recheck | 1 | 0 | 0 | `archive-rehearsal-recheck.trx` |
| Phase 18 API contract recheck in the standard build layout | 1 | 0 | 0 | `archive-contract-default-layout.trx` |
| Commercial migration failure reproduction on untouched main | 0 | 1 | 0 | `base-commercial-rehearsal.trx` |

A clean Release restore/build with an empty artifacts directory succeeded with zero compiler warnings and errors. The focused run includes all five reservation templates, source-lock ordering, rollback, overlapping claims, interruption recovery, cold-start deferral, revision change during deferral, admin retry correlation, and the pilot-to-expanded SQL Server migration. The migration preserved an existing Unknown delivery and its logical identity and attempt count. An existing formatted Egyptian account number remained equivalent during normalization without a new PhoneRevision. The filtered patient lookup found the legacy formatted phone.

The additional workflow run exercises doctor registration and each governance transition, specialization review, bound and unbound claims, all three family review decisions, prescription publication, and all seven subscription source paths. It verifies the pending and linked recipient boundaries, scheduled activation timing, reminder keys, and D0 deduplication. The [synthetic previews](WHATSAPP-PREVIEWS.md) contain both supported languages for all 24 renderable identities and record the three credential restrictions.

EF reported zero pending model changes and generated the idempotent script `artifacts/whatsapp-full/pilot-to-expanded.sql`. The published startup returned HTTP 200 Healthy. Its isolated database applied all 48 migrations, persisted a synthetic international input as Egyptian national digits and recorded zero WhatsApp outbox work. The portable publish contains all 82 runtime assemblies listed by its manifest, including `PhoneNumbers.dll` `9.0.44.0`. The existing sentinel test confirmed that private App_Data stays outside the artifact. Publish and smoke output is under `artifacts/whatsapp-full`.

SQL Server rehearsal on both the feature implementation and the reviewed main commit failed the same commercial assertions about an ambiguous reservation acquiring a provenance row. That existing commercial behavior remains a separate blocker. The historical family rehearsal fixture had used the current EF schema before its columns existed. Its data setup now uses the historical column contract, and the populated backup and restore test passed. The pilot rehearsal now checks the old outbox for emptiness without selecting fields introduced by the latest migration.

The earlier broad integration build used a four-digit synthetic phone in the administrator registration test. The verification commit gives that fixture a valid Egyptian number and isolates its shared SQLite connection from hosted workers. The release code still rejects malformed numbers and the updated governance test retains its registration, permission and state-transition assertions. The updated case passed in the 19-case workflow run.

The full integration run also reported a SQL command timeout in the Phase 18 archive migration rehearsal. The unchanged rehearsal passed when run independently against a disposable database. The full-run timeout remains recorded in the integration evidence.

The Phase 18 contract test resolves its endpoint manifest by walking a fixed number of parent directories from the binary. The relocated build pointed it under `artifacts/docs`. All 38 endpoint assertions passed when the unchanged test ran from the standard build location.

The full integration gate finished in 59 minutes 49 seconds. Its three failed cases are the administrator registration fixture, the archive migration timeout, and the relocated API contract test described above. All three passed in their respective reruns. The existing browser download smoke test skipped because `WASLA_RUN_BROWSER_TESTS` was unset. The full SQL Server gate finished in 22 minutes 22 seconds and remained red on the pre-existing commercial migration assertion. Both full runs used the implementation commit. The final workflow and targeted reruns used the additional verification commit with the same application code. Two provisional suite runs were cancelled after their build was superseded, before a final count was available.

Local test logs included temporary Serilog file-sink rollover warnings in parallel Windows test hosts. The loopback HTTP smoke test reported that no HTTPS redirect port was configured and still returned HTTP 200 Healthy.

### Executed commands

These are the Release verification commands from the repository root. The SQL connection setting below is used by disposable test fixtures.

```powershell
dotnet restore Wasla.sln --nologo
dotnet build Wasla.sln -c Release --artifacts-path artifacts/whatsapp-full/final-build --nologo
dotnet build Wasla.sln -c Release --no-restore --artifacts-path artifacts/whatsapp-full/final-build --nologo
dotnet test tests/Wasla.Tests.Unit/Wasla.Tests.Unit.csproj -c Release --artifacts-path artifacts/whatsapp-full/final-build --logger 'trx;LogFileName=final-unit.trx' --results-directory artifacts/whatsapp-full/test-results
dotnet test tests/Wasla.Tests.Architecture/Wasla.Tests.Architecture.csproj -c Release --no-build --artifacts-path artifacts/whatsapp-full/final-build --logger 'trx;LogFileName=commit-architecture.trx' --results-directory artifacts/whatsapp-full/test-results
dotnet test src/BuildingBlock/BuildingBlock.Tests/BuildingBlock.Tests.csproj -c Release --logger 'trx;LogFileName=buildingblock.trx' --results-directory artifacts/whatsapp-full/test-results

$env:WASLA_SQLSERVER_CONNECTION_STRING='Server=.\SQLEXPRESS;Database=master;Integrated Security=True;TrustServerCertificate=True'
dotnet test tests/Wasla.Tests.Integration/Wasla.Tests.Integration.csproj -c Release --no-build --artifacts-path artifacts/whatsapp-full/final-build --filter 'FullyQualifiedName~WhatsAppReservationPilotTests|FullyQualifiedName~WhatsAppPilotMigrationTests|FullyQualifiedName~Phase17ClinicalNotificationTests|FullyQualifiedName~FamilyMigrationRehearsalTests.Populated|FullyQualifiedName~SubscriptionApiTests.Pending_payment_activation' --logger 'trx;LogFileName=commit-focused.trx' --logger 'console;verbosity=normal' --results-directory artifacts/whatsapp-full/test-results -- xUnit.MaxParallelThreads=2
dotnet test tests/Wasla.Tests.Integration/Wasla.Tests.Integration.csproj -c Release --no-build --artifacts-path artifacts/whatsapp-full/final-build --filter 'Category!=SQLServerConcurrency' --logger 'trx;LogFileName=full-integration.trx' --results-directory artifacts/whatsapp-full/test-results --blame-hang-timeout 4m --blame-hang-dump-type none -- xUnit.MaxParallelThreads=2
dotnet test tests/Wasla.Tests.Integration/Wasla.Tests.Integration.csproj -c Release --no-build --artifacts-path artifacts/whatsapp-full/final-build --filter 'Category=SQLServerConcurrency' --logger 'trx;LogFileName=full-sql.trx' --results-directory artifacts/whatsapp-full/test-results --blame-hang-timeout 4m --blame-hang-dump-type none -- xUnit.MaxParallelThreads=2
dotnet test tests/Wasla.Tests.Integration/Wasla.Tests.Integration.csproj -c Release --artifacts-path artifacts/whatsapp-full/workflow-build --filter 'FullyQualifiedName~Phase5FinalClaimsApiTests|FullyQualifiedName~Phase17ClinicalNotificationTests.C01|FullyQualifiedName~DoctorOnboardingApiTests|FullyQualifiedName~TrustAccessApiTests.DoctorPatientAndRootGovernance|FullyQualifiedName~FamilyGovernanceApiTests.Invitation_is_one_use|FullyQualifiedName~FamilyGovernanceApiTests.Review_outcome|FullyQualifiedName~SubscriptionApiTests.Trial_reminders|FullyQualifiedName~SubscriptionApiTests.Upgrade_is_server_priced|FullyQualifiedName~CommercialV12ApiTests.Trial_is_doctor_started|FullyQualifiedName~CommercialV12RemindersAndTransferTests.Paid_reminders' --logger 'trx;LogFileName=workflow-final.trx' --results-directory artifacts/whatsapp-full/test-results --blame-hang-timeout 4m --blame-hang-dump-type none -- xUnit.MaxParallelThreads=2
dotnet test tests/Wasla.Tests.Integration/Wasla.Tests.Integration.csproj -c Release --no-build --artifacts-path artifacts/whatsapp-full/workflow-build --filter 'FullyQualifiedName~Phase17|FullyQualifiedName~EmailOutboxTests|FullyQualifiedName~EmailOutboxWorkerTests|FullyQualifiedName~SubscriptionMigrationTests' --logger 'trx;LogFileName=notification-regressions.trx' --results-directory artifacts/whatsapp-full/test-results --blame-hang-timeout 4m --blame-hang-dump-type none -- xUnit.MaxParallelThreads=2
dotnet test tests/Wasla.Tests.Integration/Wasla.Tests.Integration.csproj -c Release --no-build --artifacts-path artifacts/whatsapp-full/workflow-build --filter 'FullyQualifiedName~Phase18PartTwoMigrationTests.Nonempty_baseline_expand_population_cutover_restart_backfill_and_query_plan_rehearsal' --logger 'trx;LogFileName=archive-rehearsal-recheck.trx' --results-directory artifacts/whatsapp-full/test-results --blame-hang-timeout 4m --blame-hang-dump-type none
dotnet test tests/Wasla.Tests.Integration/Wasla.Tests.Integration.csproj -c Release --filter 'FullyQualifiedName~Phase18PartTwoContractTests.All_38_contracts' --logger 'trx;LogFileName=archive-contract-default-layout.trx' --results-directory artifacts/whatsapp-full/test-results

$env:ConnectionStrings__Database='Server=.\SQLEXPRESS;Database=WaslaWhatsAppModelOnly;Integrated Security=True;TrustServerCertificate=True'
dotnet ef migrations has-pending-model-changes --project src/Wasla/Wasla.Infrastructure.EntityFrameworkCore.SqlServer --startup-project src/Wasla/Wasla.Api --configuration Release --no-build
dotnet ef migrations script 20261201153532_WhatsAppReservationPilot 20261202091907_WhatsAppFullNotificationIntegration --idempotent --project src/Wasla/Wasla.Infrastructure.EntityFrameworkCore.SqlServer --startup-project src/Wasla/Wasla.Api --configuration Release --no-build --output artifacts/whatsapp-full/pilot-to-expanded.sql
dotnet publish src/Wasla/Wasla.Api/Wasla.Api.csproj -c Release --no-build --no-restore --artifacts-path artifacts/whatsapp-full/final-build -o artifacts/whatsapp-full/commit-publish
& 'C:\Program Files\Git\bin\bash.exe' tools/verify-app-data-publish-exclusion.sh
dotnet (Join-Path (Resolve-Path 'artifacts/whatsapp-full/commit-publish') 'Wasla.Api.dll') --environment WhatsAppSmoke --contentRoot (Resolve-Path 'artifacts/whatsapp-full/commit-smoke-content') --urls http://127.0.0.1:49828
Invoke-WebRequest 'http://127.0.0.1:49828/health' -TimeoutSec 10
```

The commercial migration reproduction used the detached reviewed base and the same disposable SQL connection.

```powershell
dotnet test tests/Wasla.Tests.Integration/Wasla.Tests.Integration.csproj -c Release --filter 'FullyQualifiedName~CommercialV12MigrationRehearsalTests.Existing_overcapacity' --logger 'trx;LogFileName=base-commercial-rehearsal.trx' --results-directory 'E:\Wasla\artifacts\whatsapp-full\test-results'
```

## Production approval boundaries

The only live-device evidence supplied for the previous pilot is the reservation confirmation. Its earlier Unknown submission was never replayed. The original HTTP response and exact server-side failure cause remain unverified. This branch's readiness contract was checked against upstream WAHA 2026.10.1 source and isolated mocked responses. Expanded device delivery and the other four reservation templates still need approved device verification.

Three credential templates remain blocked pending a separately approved authentication-channel design. Clinical WhatsApp release is disabled and requires independent privacy approval and patient-self consent. Claim actions that lack a current linked account suppress WhatsApp. Historical normalization requires separate approval and a protected staging inventory. Main history contains a previously exposed WAHA key and allowlist configuration. The feature branch removes those runtime values from the checked-in configuration. A new key is required before future approved rollout.

Local `main` remained at the reviewed SHA. Production systems, production data and the live provider were untouched. The changes stayed on the local feature branch without a pull request, merge, deployment or live activation.

## File inventory

The exact code and test inventory is available with `git diff --name-status 41e9ecf1d75fb50c585e381d428920d799531f5a 14699fbc63aa858a518ffcac155c1eedd54022cd`. The changes cover the application notification contracts, catalog and workflow hooks, the shared domain phone policy and account/profile models, SQL source capture and dispatch, indexed phone queries, the outbox and admin delivery projection, the WAHA transport and renderer, default JSON configuration, the additive EF migration and snapshot, and the corresponding tests. The branch also contains this report, the manual verification guide, the synthetic previews, and the API and Product Owner decision documentation.
