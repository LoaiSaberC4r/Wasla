# Practice-level subscription add-ons implementation report

## 1. Executive summary

The backend extends the existing Wasla commercial subscription system with six practice-level modules, manual purchase confirmation, explicit renewal selections, upgrade and transfer credits, and non-binding upgrade recommendations. Practice features resolve from the accepted base period and its practice-specific grants. Finance preserves full settlement of proven commitments and checks occurrence coverage before generating new obligations.

The implementation is in the local feature branch. Section 9 records local verification and section 11 tracks the remaining acceptance work. Frontend implementation and deployment are outside this task.

## 2. Repository evidence

| Item | Value |
| --- | --- |
| Backend | `LoaiSaberC4r/Wasla` |
| Reviewed branch | `main` |
| Reviewed baseline | `0831a0dffd3ce636286a1e93c3c952473b8edd85` |
| Remote verification | `git ls-remote origin refs/heads/main` returned the same SHA |
| Local branch | `feature/practice-add-ons` |
| Implementation revision | Commits on `feature/practice-add-ons` above the reviewed baseline |

The implementation used the master source and commercial v1.2 addendum, both Phase 18 addenda, the subscription contracts, v1.2 handoff and call-site inventory, the authorization coverage report, the Phase 18 finance domain and migration notes, and the current backend code. The approved rules and limited supersession are recorded in the [Practice Add-ons addendum](../../SOURCE-OF-TRUTH-PRACTICE-ADD-ONS.md).

## 3. Business decision coverage

The owner approved D1–D8 as written on 2026-11-29. The following table maps the approved decisions to implementation and verification areas.

| Decision | Backend behavior | Validation focus |
| --- | --- | --- |
| D1 Scheduling expiry | Current coverage gates effective priority and protected quota. Scheduled options, ordinary booking, follow-up and rescheduling use current availability. Existing reservation and check-in snapshots retain accepted priority. Basic segment edits can preserve omitted advanced settings. | Reservation capability, public discovery and booking regressions |
| D2 Paid future selections | The existing doctor commercial lock serializes renewal, transfer and release. A paid future retention causes a conflict identifying the period. | Scheduled renewal and SQL concurrency |
| D3 Comparison dependency | Paid grants persist. Entitlement windows are intersected with Operational Reports coverage. One practice can purchase in preparation. Comparison report, drilldown and export require two eligible practices. | Staged two-practice report, recommendation and reporting regression |
| D4 Zero-payable approval | Doctor submits the current transfer quote to confirm zero cash. Admin upgrades preserve the existing approval path and record the separate cash and credit amount. | Zero-cash Booking Only transfer, upgrade pricing, replay |
| D5 Credit day counting | Credit uses rounded-up interval days bounded by purchased duration. Upgrade rounding is allocated in a fixed source order. Transfers apply rounded credit only to the matching replacement module. | Pricing unit cases, upgraded credit and paid transfer tests |
| D6 Occurrence generation | Salary uses first-day membership in a covered calendar month. Recurring expenses use the later of cycle start and effective plan date in the report timezone. The plan cadence and due-date rules still apply. The generator creates missed eligible occurrences and skips periods lacking proof. | Occurrence catch-up and restoration, finance regression |
| D7 Shared finance | Every share must be currently covered when an obligation is created. Confirming actuals, settling, reversing and re-settling use immutable proof for the precise revision. Full detail and history require a readable aggregate. Reports and movements include authorized allocation amounts. | Finance continuity and existing shared-allocation reconciliation |
| D8 Historical migration | Additive migration preserves period, payment and allocation data. Existing upgrade history supplies verified effective start dates. Ambiguous upgrades receive a reconciliation issue and optional historical coverage starts at the recorded snapshot time. | Populated previous-schema migration rehearsal |

| Requirements | Implementation status and evidence |
| --- | --- |
| Catalog, eligibility, pricing and initial purchase | Implemented. The pricing unit tests and purchase API scenarios exercise proration, exact boundaries, quote changes, payment, request outcomes and practice isolation. |
| Renewal, upgrade, transfer and recommendations | Implemented. The focused suite covers scheduled renewal, a capped upgrade credit, a transfer with payment and inherited credit, and comparison across eligible practices. |
| Commercial access and historical records | Implemented. The focused suite covers current and historical scope for scheduling, handovers, insights, financial commitments and reporting. The inventory identifies production call sites and their commercial role. |
| Financial accounting, SQL integrity and migration | Implemented. LocalDB tests directly exercise concurrent confirmation, overlap rejection, and preservation of populated commercial data. The payment fault test exercises rollback. |
| Full regression and handoff | API handoff documented. Full regression and scenario-level verification are tracked in sections 9 and 11. |

## 4. Architecture and design

The existing catalog options supply the base catalog version, currency, payment policy and optional module overrides. Module-to-feature mappings reuse the seeded feature IDs. Every grant has a base subscription ID, allocation ID, accepted price, cash, credit, billing cycle, exclusive end and feature snapshots. Its payment, request and allocation records provide the audit trail. Expiration and scheduled access are derived from UTC bounds even when reconciliation is delayed.

Quote versions hash the material server-calculated fields. Mutations use the existing write transaction, lock by doctor, reload applicable state, check row versions and recompute quotes. Durable receipts associate retries with the recorded mutation. Payment history records physical cash receipt details and accepted breakdowns. Each terminal credit row references its source add-on and, where applicable, its replacement. Rounding applies to final amounts.

The current entitlement resolver and permission guard consume one shared feature-window projection. Optional grants remain separate from base plan snapshots. In-place upgrades preserve unchanged feature history and give new features their actual approval timestamp. Commercial locks precede operating-finance locks. Financial coverage proofs reference a precise obligation revision through its allocations and source period. Existing clinical commitment proofs continue through their own authorization path.

The persisted grant derives Scheduled, Active and Expired from its interval and records supersession explicitly. This reuses base period lifecycle reconciliation for projection invalidation and keeps effective access independent of background-worker timing. Historical requests use the underlying timestamps and audit rows.

## 5. Changed files

| Layer | Material files |
| --- | --- |
| Domain | `Subscriptions/PracticeAddOn*.cs`, `RenewalAddOnSelection.cs`, `SubscriptionPayment*.cs`, `SubscriptionChangeRequest.cs`, `SubscriptionFeatureSnapshot.cs`, `OperatingFinance/OperatingCommitmentCoverage.cs`, `Practices/DoctorPracticeCatalog.cs` |
| Application | `Features/Subscriptions/PracticeAddOn*.cs`, `SubscriptionAddOnChanges.cs`, `SubscriptionUpgradeRecommendations.cs`, existing contract, allocation, entitlement, lifecycle and permission workflows, reservation availability and walk-in creation |
| Infrastructure | `SubscriptionDataStore.AddOns.cs`, shared entitlement windows, EF configurations, operating coverage and generation, finance reads, reporting, insights, handover, public discovery and walk-in options |
| API | Practice add-on, transfer, contract and admin subscription controllers, plus resource-specific finance authorization preflight |
| Migration | `20261129165321_PracticeLevelSubscriptionAddOns.cs`, generated designer and model snapshot |
| Tests | Pricing and add-on workflow coverage, commercial and historical migration rehearsals, entitlement scoping, archive reporting and operating-finance fixtures |
| Documentation | Commercial addendum and master index, API handoff, authorization call-site inventory and this report |

<details>
<summary>Domain (13 files)</summary>

- `src/Wasla/Wasla.Domain/Practices/DoctorPracticeCatalog.cs`
- `src/Wasla/Wasla.Domain/Subscriptions/SubscriptionChangeRequest.cs`
- `src/Wasla/Wasla.Domain/Subscriptions/SubscriptionEnums.cs`
- `src/Wasla/Wasla.Domain/Subscriptions/SubscriptionFeatureSnapshot.cs`
- `src/Wasla/Wasla.Domain/Subscriptions/SubscriptionPayment.cs`
- `src/Wasla/Wasla.Domain/OperatingFinance/OperatingCommitmentCoverage.cs`
- `src/Wasla/Wasla.Domain/Subscriptions/PracticeAddOnCredit.cs`
- `src/Wasla/Wasla.Domain/Subscriptions/PracticeAddOnPeriod.cs`
- `src/Wasla/Wasla.Domain/Subscriptions/PracticeAddOnPricing.cs`
- `src/Wasla/Wasla.Domain/Subscriptions/PracticeAddOnRequest.cs`
- `src/Wasla/Wasla.Domain/Subscriptions/PracticeAddOnTransfer.cs`
- `src/Wasla/Wasla.Domain/Subscriptions/RenewalAddOnSelection.cs`
- `src/Wasla/Wasla.Domain/Subscriptions/SubscriptionPaymentLine.cs`

</details>

<details>
<summary>Application (19 files)</summary>

- `src/Wasla/Wasla.Application/Features/Practices/DoctorPracticeCatalog.cs`
- `src/Wasla/Wasla.Application/Features/Reporting/ReportingContracts.cs`
- `src/Wasla/Wasla.Application/Features/Reservations/FollowUpAvailability.cs`
- `src/Wasla/Wasla.Application/Features/Reservations/ReservationManagement.cs`
- `src/Wasla/Wasla.Application/Features/Subscriptions/PracticeSubscriptionAllocations.cs`
- `src/Wasla/Wasla.Application/Features/Subscriptions/SubscriptionCatalogOptions.cs`
- `src/Wasla/Wasla.Application/Features/Subscriptions/SubscriptionContinuity.cs`
- `src/Wasla/Wasla.Application/Features/Subscriptions/SubscriptionContracts.cs`
- `src/Wasla/Wasla.Application/Features/Subscriptions/SubscriptionEntitlements.cs`
- `src/Wasla/Wasla.Application/Features/Subscriptions/SubscriptionLifecycle.cs`
- `src/Wasla/Wasla.Application/Features/Subscriptions/SubscriptionManagement.cs`
- `src/Wasla/Wasla.Application/Features/Subscriptions/SubscriptionReadScope.cs`
- `src/Wasla/Wasla.Application/Features/Tickets/CreateWalkIn/CreateWalkIn.cs`
- `src/Wasla/Wasla.Application/Persistence/ISubscriptionDataStore.cs`
- `src/Wasla/Wasla.Application/Features/Subscriptions/PracticeAddOnCatalog.cs`
- `src/Wasla/Wasla.Application/Features/Subscriptions/PracticeAddOnPurchases.cs`
- `src/Wasla/Wasla.Application/Features/Subscriptions/PracticeAddOnTransfers.cs`
- `src/Wasla/Wasla.Application/Features/Subscriptions/SubscriptionAddOnChanges.cs`
- `src/Wasla/Wasla.Application/Features/Subscriptions/SubscriptionUpgradeRecommendations.cs`

</details>

<details>
<summary>Infrastructure (21 files)</summary>

- `src/Wasla/Wasla.Infrastructure.EntityFrameworkCore.SqlServer/Persistence/CommercialPracticeQuery.cs`
- `src/Wasla/Wasla.Infrastructure.EntityFrameworkCore.SqlServer/Persistence/Configurations/SubscriptionConfigurations.cs`
- `src/Wasla/Wasla.Infrastructure.EntityFrameworkCore.SqlServer/Persistence/DoctorInsightService.cs`
- `src/Wasla/Wasla.Infrastructure.EntityFrameworkCore.SqlServer/Persistence/HandoverService.cs`
- `src/Wasla/Wasla.Infrastructure.EntityFrameworkCore.SqlServer/Persistence/OperatingFinanceService.Reads.cs`
- `src/Wasla/Wasla.Infrastructure.EntityFrameworkCore.SqlServer/Persistence/OperatingFinanceService.cs`
- `src/Wasla/Wasla.Infrastructure.EntityFrameworkCore.SqlServer/Persistence/OperatingObligationGenerator.cs`
- `src/Wasla/Wasla.Infrastructure.EntityFrameworkCore.SqlServer/Persistence/PublicDiscoveryService.cs`
- `src/Wasla/Wasla.Infrastructure.EntityFrameworkCore.SqlServer/Persistence/ReportingAccessGuard.cs`
- `src/Wasla/Wasla.Infrastructure.EntityFrameworkCore.SqlServer/Persistence/ReportingQueryService.Finance.cs`
- `src/Wasla/Wasla.Infrastructure.EntityFrameworkCore.SqlServer/Persistence/ReportingQueryService.Handovers.cs`
- `src/Wasla/Wasla.Infrastructure.EntityFrameworkCore.SqlServer/Persistence/ReportingQueryService.Insights.cs`
- `src/Wasla/Wasla.Infrastructure.EntityFrameworkCore.SqlServer/Persistence/ReportingQueryService.cs`
- `src/Wasla/Wasla.Infrastructure.EntityFrameworkCore.SqlServer/Persistence/SubscriptionDataStore.cs`
- `src/Wasla/Wasla.Infrastructure.EntityFrameworkCore.SqlServer/Persistence/SubscriptionPersistenceErrorMapper.cs`
- `src/Wasla/Wasla.Infrastructure.EntityFrameworkCore.SqlServer/Persistence/WalkInOptionsReader.cs`
- `src/Wasla/Wasla.Infrastructure.EntityFrameworkCore.SqlServer/Persistence/WaslaDbContext.Subscriptions.cs`
- `src/Wasla/Wasla.Infrastructure.EntityFrameworkCore.SqlServer/Persistence/Configurations/OperatingCommitmentCoverageConfiguration.cs`
- `src/Wasla/Wasla.Infrastructure.EntityFrameworkCore.SqlServer/Persistence/Configurations/PracticeAddOnConfigurations.cs`
- `src/Wasla/Wasla.Infrastructure.EntityFrameworkCore.SqlServer/Persistence/OperatingCommercialCoverage.cs`
- `src/Wasla/Wasla.Infrastructure.EntityFrameworkCore.SqlServer/Persistence/SubscriptionDataStore.AddOns.cs`

</details>

<details>
<summary>API (6 files)</summary>

- `src/Wasla/Wasla.Api/Controllers/AdminSubscriptionsController.cs`
- `src/Wasla/Wasla.Api/Controllers/DoctorSubscriptionContractsController.cs`
- `src/Wasla/Wasla.Api/Controllers/OperatingFinanceController.cs`
- `src/Wasla/Wasla.Api/Controllers/PracticeSubscriptionAllocationsController.cs`
- `src/Wasla/Wasla.Api/Security/PermissionAuthorization.cs`
- `src/Wasla/Wasla.Api/Controllers/PracticeAddOnsController.cs`

</details>

<details>
<summary>Migration (3 files)</summary>

- `src/Wasla/Wasla.Infrastructure.EntityFrameworkCore.SqlServer/Persistence/Migrations/WaslaDbContextModelSnapshot.cs`
- `src/Wasla/Wasla.Infrastructure.EntityFrameworkCore.SqlServer/Persistence/Migrations/20261129165321_PracticeLevelSubscriptionAddOns.Designer.cs`
- `src/Wasla/Wasla.Infrastructure.EntityFrameworkCore.SqlServer/Persistence/Migrations/20261129165321_PracticeLevelSubscriptionAddOns.cs`

</details>

<details>
<summary>Tests (9 files)</summary>

- `tests/Wasla.Tests.Integration/CommercialV12MigrationRehearsalTests.cs`
- `tests/Wasla.Tests.Integration/FamilyMigrationRehearsalTests.cs`
- `tests/Wasla.Tests.Integration/Phase18OperatingFinanceApiTests.cs`
- `tests/Wasla.Tests.Integration/Phase18PartTwoSqlTests.cs`
- `tests/Wasla.Tests.Integration/SubscriptionEntitlementApiTests.cs`
- `tests/Wasla.Tests.Integration/SubscriptionMigrationTests.cs`
- `tests/Wasla.Tests.Integration/SubscriptionTestData.cs`
- `tests/Wasla.Tests.Integration/PracticeAddOnApiTests.cs`
- `tests/Wasla.Tests.Unit/PracticeAddOnPricingTests.cs`

</details>

<details>
<summary>Documentation (7 files)</summary>

- `MASTER-SOURCE-OF-TRUTH.md`
- `docs/subscriptions/API-CONTRACT.md`
- `docs/subscriptions/V1.2-API-ANGULAR-HANDOFF.md`
- `SOURCE-OF-TRUTH-PRACTICE-ADD-ONS.md`
- `docs/subscriptions/PRACTICE-ADD-ONS-API.md`
- `docs/subscriptions/PRACTICE-ADD-ONS-CALL-SITES.csv`
- `docs/subscriptions/PRACTICE-ADD-ONS-IMPLEMENTATION-REPORT.md`

</details>

## 6. API changes

Existing endpoints add optional fields for payments, practice entitlements, renewal and upgrades. The public catalog adds module definitions. New routes provide practice and admin purchase requests, quote revisions, transfer preview and confirmation, and upgrade recommendations. Idempotency, role and permission requirements, response fields and structured errors are in the [API and frontend handoff](PRACTICE-ADD-ONS-API.md).

## 7. Database migration

`20261129165321_PracticeLevelSubscriptionAddOns` adds request, grant, feature, credit, transfer, payment line and financial proof tables. It adds temporal bounds to the base feature snapshots and accepted selection fields to subscription changes. SQL Server uses foreign keys, filtered unique indexes, time and amount constraints, row versions, immutable audit constraints and the period integrity trigger. Source add-on ID is the credit ledger primary key.

The migration records ambiguous historical upgrade evidence under `UnverifiedUpgradeEntitlementHistory`. Inspect those records against the original change terms and approval timestamps. Maintain a backup before rollout. After accepting paid add-ons, use a forward fix or a data-preserving restore strategy for rollback decisions because down migration drops the new commercial history tables.

## 8. Authorization coverage

The [call-site inventory](PRACTICE-ADD-ONS-CALL-SITES.csv) records 280 production source references grouped by commercial role. The permission middleware is a preflight for account-wide requests. The actual practice, retained allocation, immutable source and delegated rights determine resource use. Finance continuity endpoints still require the original write permission and then prove the exact obligation or settlement revision. The reporting scope intersects feature-specific practice sets before totals, filters, export and drilldown.

## 9. Validation results

Checks ran on Windows with .NET SDK 10.0.401. SQL Server checks used uniquely named fixture databases on LocalDB. Legacy generator tests now start their fixture coverage at the expected occurrence boundary. A separate catch-up test places an occurrence outside coverage and checks later restoration. Local xUnit TRX files are under `_local-data/practice-add-ons`.

| Check | Revision and environment | Passed | Failed | Skipped |
| --- | --- | ---: | ---: | ---: |
| Release baseline build | Reviewed baseline, local | Build succeeded with zero warnings and errors | 0 | 0 |
| Original commercial integration filter | Reviewed baseline, LocalDB and SQLite | 29 | 0 | 0 |
| Focused pricing and domain checks | Feature branch, local | 7 | 0 | 0 |
| Focused add-on integration checks | Feature branch, LocalDB and SQLite | 17 | 0 | 0 |
| Scheduling expiry, catalog repricing and capped credit | Feature branch, SQLite | 3 | 0 | 0 |
| Expired handover and mixed-practice financial report scope | Feature branch, SQLite | 2 | 0 | 0 |
| Concurrent confirmation with cross-allocation overlap assertion | Feature branch, LocalDB | 1 | 0 | 0 |
| Add-on and Phase 18 operating-finance integration checks | Feature branch before full-run regression corrections, LocalDB and SQLite | 30 | 0 | 0 |
| BuildingBlock regression | Feature branch, LocalDB and Windows user context | 328 | 0 | 0 |
| Unit tests from full solution run | Feature branch, local | 554 | 0 | 0 |
| Architecture tests from full solution run | Feature branch, local | 26 | 0 | 0 |
| Integration tests from full solution run | Feature branch before regression corrections, LocalDB and SQLite | 553 | 13 | 1 |
| Add-on, entitlement, public discovery, migration and operating-finance retest | Corrected feature branch, LocalDB and SQLite | 48 | 0 | 0 |
| Export and directory timeout retest | Corrected feature branch, LocalDB and SQLite | 4 | 1 | 0 |
| Archive test retest | Corrected feature branch, LocalDB while parallel runs were finishing | 0 | 1 | 0 |
| Isolated archive and patient-directory retest | Corrected feature branch, LocalDB | 1 | 1 | 0 |
| Opt-in real Chromium smoke test | Corrected feature branch, restricted Windows sandbox | 0 | 1 | 0 |
| Opt-in real Chromium retry | Corrected feature branch, Windows user context | 0 | 1 | 0 |
| Opt-in real Chromium with a populated cache | Corrected feature branch, Windows user context | 1 | 0 | 0 |
| Release solution build | Corrected feature branch, local | Build succeeded with zero warnings and errors | 0 | 0 |
| Unit regression | Latest compiled implementation, local | 556 | 0 | 0 |
| Architecture regression | Latest compiled implementation, local | 26 | 0 | 0 |
| Expanded integration regression | Corrected implementation before the replay assertion correction, LocalDB and SQLite | 71 | 1 | 0 |
| Late downgrade, quote revision, payment replay and SQL model | Corrected feature branch, SQLite and SQL Server model | 2 | 0 | 0 |
| Scoped comparison catalog and archive report parity | Corrected feature branch, SQLite and LocalDB | 2 | 0 | 0 |
| Archive parity with opt-in PDF export | Corrected feature branch, LocalDB and populated Chromium cache | 1 | 0 | 0 |
| Transfer competing with renewal payment | Corrected feature branch, LocalDB | 1 | 0 | 0 |
| Add-on confirmation competing with the expiry worker | Corrected feature branch, LocalDB | 1 | 0 | 0 |
| Recurring expense generation competing with practice release | Corrected feature branch, LocalDB | 1 | 0 | 0 |

The focused integration run exercised a populated prior-schema migration, repeated application of the migration, backfill of an approved upgrade's feature start, concurrent payment confirmation, and rollback after payment-line persistence. It also covered stale purchase quotes, owner acceptance, cancellation and rejection, scheduled start, paid transfer, booking-only transfer, two-practice comparison, credit-backed upgrades, expired financial commitments, and catch-up boundaries.

```powershell
dotnet build Wasla.sln --no-restore -c Release -v minimal
$env:WASLA_SQLSERVER_CONNECTION_STRING = 'Server=(localdb)\MSSQLLocalDB;Database=master;Integrated Security=true;TrustServerCertificate=true'
# Baseline
dotnet test tests/Wasla.Tests.Integration/Wasla.Tests.Integration.csproj -c Release --no-build --no-restore --filter 'FullyQualifiedName~CommercialV12' --logger 'trx;LogFilePrefix=practice-add-ons-baseline-retry' --results-directory _local-data/practice-add-ons/baseline-sql-retry -- xUnit.MaxParallelThreads=2
# Feature
dotnet test Wasla.sln -c Release --no-build --no-restore --filter 'FullyQualifiedName~PracticeAddOn' --logger 'trx;LogFilePrefix=practice-add-ons-focused' --results-directory _local-data/practice-add-ons/focused -- xUnit.MaxParallelThreads=2
dotnet test tests/Wasla.Tests.Integration/Wasla.Tests.Integration.csproj -c Release --no-restore --output _local-data/practice-add-ons/scheduling-build --filter 'FullyQualifiedName~Credit_is_capped|FullyQualifiedName~Catalog_repricing|FullyQualifiedName~Scheduling_expiry_reverts_new_bookings' --logger 'trx;LogFilePrefix=practice-add-ons-edge-cases' --results-directory _local-data/practice-add-ons/edge-cases
dotnet test tests/Wasla.Tests.Integration/Wasla.Tests.Integration.csproj -c Release --no-restore --output _local-data/practice-add-ons/scheduling-build --filter 'FullyQualifiedName~Expired_handover_add_on|FullyQualifiedName~Finance_report_uses_only' --logger 'trx;LogFilePrefix=practice-add-ons-scope' --results-directory _local-data/practice-add-ons/scope
dotnet test tests/Wasla.Tests.Integration/Wasla.Tests.Integration.csproj -c Release --no-build --no-restore --output _local-data/practice-add-ons/scheduling-build --filter 'FullyQualifiedName~Competing_manual_confirmations' --logger 'trx;LogFilePrefix=practice-add-ons-overlap' --results-directory _local-data/practice-add-ons/overlap
dotnet test tests/Wasla.Tests.Integration/Wasla.Tests.Integration.csproj -c Release --no-restore --output _local-data/practice-add-ons/final-focused-build --filter 'FullyQualifiedName~PracticeAddOnApiTests|FullyQualifiedName~Phase18OperatingFinanceApiTests' --logger 'trx;LogFilePrefix=practice-add-ons-verified' --results-directory _local-data/practice-add-ons/verified -- xUnit.MaxParallelThreads=2
dotnet test Wasla.sln -c Release --no-build --no-restore --logger 'trx;LogFilePrefix=practice-add-ons-full' --results-directory _local-data/practice-add-ons/full -- xUnit.MaxParallelThreads=4
dotnet test tests/Wasla.Tests.Integration/Wasla.Tests.Integration.csproj -c Release --no-restore --output _local-data/practice-add-ons/regression-build --filter 'FullyQualifiedName~PracticeAddOnApiTests|FullyQualifiedName~SubscriptionEntitlementApiTests|FullyQualifiedName~PublicDiscoveryApiTests|FullyQualifiedName~FamilyMigrationRehearsalTests|FullyQualifiedName~CommercialV12MigrationRehearsalTests|FullyQualifiedName~Phase18OperatingFinanceApiTests' --logger 'trx;LogFilePrefix=practice-add-ons-regression' --results-directory _local-data/practice-add-ons/regression -- xUnit.MaxParallelThreads=2
dotnet test tests/Wasla.Tests.Integration/Wasla.Tests.Integration.csproj -c Release --no-build --no-restore --output _local-data/practice-add-ons/regression-build --filter 'FullyQualifiedName~DoctorPatientsSqlTests|FullyQualifiedName~Phase18ExportApiTests' --logger 'trx;LogFilePrefix=practice-add-ons-timeout-retry' --results-directory _local-data/practice-add-ons/timeout-retry -- xUnit.MaxParallelThreads=1
dotnet build Wasla.sln --no-restore -c Release -v minimal -p:BaseOutputPath=E:/Wasla/_local-data/practice-add-ons/release-build/
dotnet test tests/Wasla.Tests.Integration/Wasla.Tests.Integration.csproj -c Release --no-restore -p:BaseOutputPath=E:/Wasla/_local-data/practice-add-ons/release-build/ --filter 'FullyQualifiedName~Completed_encounter_stays_readable' --logger 'trx;LogFilePrefix=practice-add-ons-archive' --results-directory _local-data/practice-add-ons/archive -- xUnit.MaxParallelThreads=1
dotnet test tests/Wasla.Tests.Integration/Wasla.Tests.Integration.csproj -c Release --no-build --no-restore -p:BaseOutputPath=E:/Wasla/_local-data/practice-add-ons/release-build/ --filter 'FullyQualifiedName~Completed_encounter_stays_readable|FullyQualifiedName~Archive_move_preserves_membership' --logger 'trx;LogFilePrefix=practice-add-ons-sql-isolated' --results-directory _local-data/practice-add-ons/sql-isolated -- xUnit.MaxParallelThreads=1
dotnet test Wasla.sln -c Release --no-restore -p:BaseOutputPath=E:/Wasla/_local-data/practice-add-ons/final-build/ --filter 'FullyQualifiedName~PracticeAddOnPricingTests|FullyQualifiedName~Late_annual_to_monthly_downgrade|FullyQualifiedName~Sql_model_matches_migration' --logger 'trx;LogFilePrefix=practice-add-ons-final-boundaries' --results-directory _local-data/practice-add-ons/final-boundaries
dotnet build Wasla.sln --no-restore -c Release -v minimal -p:BaseOutputPath=E:/Wasla/_local-data/practice-add-ons/final-build/
dotnet test tests/Wasla.Tests.Unit/Wasla.Tests.Unit.csproj -c Release --no-build --no-restore -p:BaseOutputPath=E:/Wasla/_local-data/practice-add-ons/final-build/ --logger 'trx;LogFilePrefix=practice-add-ons-final-unit' --results-directory _local-data/practice-add-ons/final
dotnet test tests/Wasla.Tests.Architecture/Wasla.Tests.Architecture.csproj -c Release --no-build --no-restore -p:BaseOutputPath=E:/Wasla/_local-data/practice-add-ons/final-build/ --logger 'trx;LogFilePrefix=practice-add-ons-final-architecture' --results-directory _local-data/practice-add-ons/final
dotnet test tests/Wasla.Tests.Integration/Wasla.Tests.Integration.csproj -c Release --no-build --no-restore -p:BaseOutputPath=E:/Wasla/_local-data/practice-add-ons/final-build/ --filter 'FullyQualifiedName~PracticeAddOnApiTests|FullyQualifiedName~SubscriptionEntitlementApiTests|FullyQualifiedName~PublicDiscoveryApiTests|FullyQualifiedName~MigrationRehearsalTests|FullyQualifiedName~SubscriptionMigrationTests|FullyQualifiedName~Phase18OperatingFinanceApiTests|FullyQualifiedName~Phase18ExportApiTests|FullyQualifiedName~Completed_encounter_stays_readable|FullyQualifiedName~SubscriptionLegacyAndRenewalTests|FullyQualifiedName~CommercialV12ScopeTests' --logger 'trx;LogFilePrefix=practice-add-ons-final' --results-directory _local-data/practice-add-ons/final -- xUnit.MaxParallelThreads=2
dotnet test tests/Wasla.Tests.Integration/Wasla.Tests.Integration.csproj -c Release --no-restore --output _local-data/practice-add-ons/renewal-build --filter 'FullyQualifiedName~Late_annual_to_monthly_downgrade|FullyQualifiedName~Sql_model_matches_migration' --logger 'trx;LogFilePrefix=practice-add-ons-renewal-final' --results-directory _local-data/practice-add-ons/renewal-final
dotnet test tests/Wasla.Tests.Integration/Wasla.Tests.Integration.csproj -c Release --no-restore --output _local-data/practice-add-ons/renewal-build --filter 'FullyQualifiedName~Comparison_requires_two_report_enabled_practices|FullyQualifiedName~Completed_encounter_stays_readable' --logger 'trx;LogFilePrefix=practice-add-ons-reporting-final' --results-directory _local-data/practice-add-ons/reporting-final -- xUnit.MaxParallelThreads=1
dotnet test tests/Wasla.Tests.Integration/Wasla.Tests.Integration.csproj -c Release --no-restore --output _local-data/practice-add-ons/concurrency-build --filter 'FullyQualifiedName~Transfer_and_renewal_confirmation_cannot_both_consume' --logger 'trx;LogFilePrefix=practice-add-ons-renewal-race' --results-directory _local-data/practice-add-ons/renewal-race -- xUnit.MaxParallelThreads=1
dotnet test tests/Wasla.Tests.Integration/Wasla.Tests.Integration.csproj -c Release --no-restore --output _local-data/practice-add-ons/boundary-race-build --filter 'FullyQualifiedName~Confirmation_racing_the_expiry_worker' --logger 'trx;LogFilePrefix=practice-add-ons-expiry-race' --results-directory _local-data/practice-add-ons/expiry-race -- xUnit.MaxParallelThreads=1
dotnet test tests/Wasla.Tests.Integration/Wasla.Tests.Integration.csproj -c Release --no-restore --output _local-data/practice-add-ons/boundary-race-build --filter 'FullyQualifiedName~Generation_racing_a_practice_release' --logger 'trx;LogFilePrefix=practice-add-ons-finance-race' --results-directory _local-data/practice-add-ons/finance-race -- xUnit.MaxParallelThreads=1
$env:WASLA_RUN_BROWSER_TESTS = '1'
dotnet test tests/Wasla.Tests.Integration/Wasla.Tests.Integration.csproj -c Release --no-build --no-restore -p:BaseOutputPath=E:/Wasla/_local-data/practice-add-ons/release-build/ --filter 'FullyQualifiedName~ExportBrowserSmokeTests' --logger 'trx;LogFilePrefix=practice-add-ons-browser' --results-directory _local-data/practice-add-ons/browser
dotnet test tests/Wasla.Tests.Integration/Wasla.Tests.Integration.csproj -c Release --no-build --no-restore -p:BaseOutputPath=E:/Wasla/_local-data/practice-add-ons/release-build/ --filter 'FullyQualifiedName~ExportBrowserSmokeTests' --logger 'trx;LogFilePrefix=practice-add-ons-browser-retry' --results-directory _local-data/practice-add-ons/browser-retry
Copy-Item -LiteralPath '_local-data/practice-add-ons/release-build/Release/net10.0/Chrome','_local-data/practice-add-ons/release-build/Release/net10.0/ChromeHeadlessShell' -Destination '_local-data/practice-add-ons/renewal-build' -Recurse
dotnet test tests/Wasla.Tests.Integration/Wasla.Tests.Integration.csproj -c Release --no-build --no-restore --output _local-data/practice-add-ons/renewal-build --filter 'FullyQualifiedName~ExportBrowserSmokeTests' --logger 'trx;LogFilePrefix=practice-add-ons-browser-warm' --results-directory _local-data/practice-add-ons/browser-warm
dotnet test tests/Wasla.Tests.Integration/Wasla.Tests.Integration.csproj -c Release --no-build --no-restore --output _local-data/practice-add-ons/renewal-build --filter 'FullyQualifiedName~Completed_encounter_stays_readable' --logger 'trx;LogFilePrefix=practice-add-ons-archive-pdf' --results-directory _local-data/practice-add-ons/archive-pdf -- xUnit.MaxParallelThreads=1
Remove-Item Env:WASLA_RUN_BROWSER_TESTS
$env:BUILDINGBLOCK_SQLSERVER_CONNECTION_STRING = $env:WASLA_SQLSERVER_CONNECTION_STRING
$env:BUILDINGBLOCK_SQLSERVER_ALLOW_DATABASE_CREATE = 'true'
dotnet test src/BuildingBlock/BuildingBlock.Tests/BuildingBlock.Tests.csproj -c Release --no-build --no-restore --logger 'trx;LogFilePrefix=practice-add-ons-foundation-localdb' --results-directory _local-data/practice-add-ons/foundation-localdb
```

Initial sandboxed baseline integration returned 323 passed, 14 failed and 125 skipped outside the SQL concurrency category, while the SQL concurrency run returned 88 LocalDB startup failures. Initial sandboxed BuildingBlock execution returned 318 passed and 10 failures involving Event Log or Docker fixture access. The LocalDB and Windows-user reruns remove those sandbox restrictions. CI and production verification remain separate from these local runs.

The initial full integration run identified a two-query increase in public discovery. Its catalog projection now includes effective scheduling coverage in the existing query, and the original 13-query bound passed on retest. Entitlement fixtures now exercise the approved current and historical rules. Both migration rehearsals preserve their prior-schema checks and verify forward migration to the new head. The model check verifies the new migration head and the restricted relationships of add-on history. The export and large-directory timeouts cleared on narrowed retests. The directory run exercised 20,002 tickets over 21 pages and recorded five queries for the initial page before the later consolidation. The current directory regression checks three queries and independently verifies all three summary counts. The first archive rerun timed out during fixture migration. The following build's older archive fixture still queried comparison without the required second practice. The updated two-practice fixture passed report and XLSX parity before and after archive relocation. The opt-in PDF test failed to download Chromium in the sandbox and timed out during the first Windows-user retry. The populated-cache retry rendered bilingual reports and all issued prescription statuses in 27 seconds. The expanded integration run's single failure compared two JSON elements containing the same payment replay ID. The corrected check compares their GUID values and passed on retest.

The SQL races verified one winner when transfer and renewal competed for the same allocation, zero charges at the expiry boundary, and exactly one recurring obligation with proof of its original eligible allocation when generation competed with release.

## 10. Frontend integration handoff

Use the [API and frontend handoff](PRACTICE-ADD-ONS-API.md) for routes, request states, amounts and handling a revised quote. Render current features at practice scope. Preserve quote versions between preview and explicit confirmation. Treat the next paid period as scheduled until its start timestamp. Use `reportCode` to request feature-specific report filter options.

## 11. Remaining risks and blockers

- D1–D8 are approved. The local verification record covers the core workflows and the specific concurrency, rollback, and migration checks in section 9. Dedicated tests for every transfer, upgrade and billing-cycle combination remain open.
- The complete solution run predates the regression corrections. The subsequent runs exercised the affected suites and individual failures. The branch has no CI run or target environment evidence.
- Review `UnverifiedUpgradeEntitlementHistory` against the target database's accepted terms and timestamps during rollout preparation. The local rehearsal used synthetic and isolated prior-schema records.

## 12. Closure recommendation

The backend implementation and API handoff are available for review. Keep formal backend acceptance open for independent review of the remediation and its verification evidence.

## 13. PR #44 backend review remediation

The local and remote `feature/practice-add-ons` heads matched the reviewed revision `0f0c47e8f8b10e0ea6b4232df1e524737628356d` before implementation. The remediation applies the approved D1–D8 policies.

| Finding | Root cause | Correction |
| --- | --- | --- |
| Upgrade quote acceptance | Administrative review validated the latest computed quote against the admin's token. The request lacked a record of the doctor's accepted credit lines. | The doctor submits or reaccepts a version tied to the effective period and full credit breakdown. The accepted quote is saved on the change request and acceptance is recorded in subscription history. Confirmation recalculates under the commercial lock and checks the doctor's version, admin version, row versions and cash amount before payment. |
| Previous-period export scope | The previous-period calculation entered the preview path and resolved its own scope. Patient cohort history could also reach practices outside the export. | Current and previous periods share the resolved practice and feature scopes. Patient cohorts use scoped visit history, and financial practice breakdowns use the same scoped shares as headline metrics. |
| Export authorization recheck | The delivery check relied on aggregate permissions and generic view and export practice IDs. | Both renderers use the report's captured scope for a fresh authorization check before release. The check includes the specific comparison, financial, clinical and handover coverage used to generate the file. A denial preserves the existing audit outcome and failure code. |
| Stale transfer requests | The admin queue treated every unconfirmed row as actionable. The owner had no closure flow. | The queue filters current eligibility and quote validity before pagination. Owners can cancel or replace under the commercial lock. The database enforces one open request per practice, and payment, allocation movement and credit consumption stay in the existing transaction. |

SQL Server migration `20261129191439_CommercialReviewRemediation` adds nullable upgrade quote snapshots and transfer lifecycle fields. It leaves accepted legacy transfer quote snapshots intact, classifies confirmed rows, and keeps the latest pending request for each practice. Older pending rows are retained as `Superseded`. Legacy pending transfers are repriced against current terms. Existing base upgrades continue through the legacy approval flow when they have no accepted quote and no applicable credits.

Regression coverage checks changed and removed upgrade credits, stale quote and row versions, owner authorization, reacceptance, and duplicate approval. Reporting tests compare mixed-entitlement totals in the API, XLSX comparison sheet, and PDF template rendered through Chromium when browser tests are enabled. Delivery tests revoke finance, comparison, clinical and a comparison dependency during rendering and advance the clock across an entitlement expiry. Transfer tests cover concurrent submission and replacement, exclusive expiry, repricing, cancellation, stale approvals, source allocation integrity and idempotent payment. SQL Server fixtures rehearse the migration on existing confirmed and duplicate pending rows.
