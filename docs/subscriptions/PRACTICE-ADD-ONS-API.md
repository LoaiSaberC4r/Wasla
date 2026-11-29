# Practice add-ons API and frontend handoff

All paths use `/api/v1`. Every mutation in this handoff uses `Idempotency-Key`. Reuse the key with the same arguments when retrying an uncertain result. Use a new key after re-quoting or changing the request. Treat quote versions and Base64 row versions as opaque strings.

## Catalog and entitlement state

The public commercial catalog adds `addOns`. Each module lists its code, name, monthly and annual EGP price, feature codes, purchase eligibility flag and required feature where applicable. The base product and plan entries retain their v1.2 semantics.

`GET /doctors/me/practices/{practiceId}/add-ons` requires `Subscriptions.ViewOwn`. It returns the effective subscription and allocation IDs, current module availability, purchased periods and feature windows. Use the selected practice's feature windows to build its navigation. A feature window supplies the exclusive end and commercial source identifiers. `current` identifies effective coverage. Historical access also depends on the requested record, actor, and delegated permission.

| Field | Values |
| --- | --- |
| `modules[].state` | `Included`, `Available`, `Active`, `Pending`, `Unavailable`, `UnavailableDependency` |
| `periods[].status` | `Scheduled`, `Active`, `Expired`, `Superseded` |
| Request status | `PendingPayment`, `Confirmed`, `Rejected`, `Cancelled` |

For Comparison, practice-level coverage contributes one practice toward eligibility. Report Comparison requires at least two currently covered practices with Operational Reports. Use the comparison endpoint without a single-practice filter. The report catalog and report endpoint enforce that usage requirement.

Pass the current `reportCode` to the report filter options endpoint so its practices, segments and visit types reflect that report's scope. The default options remain available to the Starter dashboard.

## Initial purchase

| Method and path | Body or result | Permission |
| --- | --- | --- |
| POST `/doctors/me/practices/{id}/add-ons/quote` | `{ codes }` returns `{ quote, quoteVersion }` | `Subscriptions.RequestChangeOwn` |
| POST `/doctors/me/practices/{id}/add-ons/requests` | `{ codes, quoteVersion }` returns request and row version | `Subscriptions.RequestChangeOwn` |
| GET `/doctors/me/add-on-requests` | Optional `status`, `page`, `size` | `Subscriptions.ViewOwn` |
| GET `/doctors/me/add-on-requests/{id}/quote` | Current quote for a pending request | `Subscriptions.RequestChangeOwn` |
| POST `/doctors/me/add-on-requests/{id}/accept-quote` | `{ rowVersion, quoteVersion }` | `Subscriptions.RequestChangeOwn` |
| POST `/doctors/me/add-on-requests/{id}/cancel` | `{ rowVersion, reason? }` | `Subscriptions.RequestChangeOwn` |
| GET `/admin/add-on-requests` | Defaults to the pending queue, with `status`, `page`, `size` filters | `Subscriptions.ViewAll` |
| GET `/admin/add-on-requests/{id}/quote` | Latest confirmation quote | `Subscriptions.Activate` |
| POST `/admin/add-on-requests/{id}/approve` | `{ rowVersion, quoteVersion, amountReceived, paidAtUtc?, reference? }` | `Subscriptions.Activate` |
| POST `/admin/add-on-requests/{id}/reject` | `{ rowVersion, reason }` | `Subscriptions.Activate` |

The quote includes doctor, practice, allocation, base period and concurrency identifiers, remaining billable days and module snapshots. Use each module's `fullPeriodPrice`, `acceptedAmount`, billing cycle and catalog version when presenting prices. `quote.amountPayable` is the exact cash amount. The request response preserves `submitted`, `accepted`, and `confirmed` quote snapshots. Use the latest request row version after the doctor accepts a revision. An optional backdated cash receipt time belongs to payment history. The grant starts at confirmation and follows the base period's expiration.

## Renewal

The existing GET `/doctors/me/subscriptions/{contractId}/renewal-preview` adds `addOnQuote` with per-practice proposal states. Use POST on the same path with `{ selection, retainedAllocations, addOnSelections }` to price an explicit selection. Each add-on selection has `{ practiceId, codes }`. Omit `addOnSelections` to request initial presentation options, and send an empty list to confirm no paid modules. The quote lists charged lines, base price, add-on total and cash payable. Included modules carry no additional charge.

Send the selected quote version as `addOnQuoteVersion` alongside `addOnSelections` and retained allocations to the existing renewal-selection endpoint. Plan change intents that take effect at renewal accept those same fields. The admin renews through the existing period endpoint using `addOnQuoteVersion` and the combined cash amount. Only the saved owner selection participates in payment. A paid early renewal creates a separate scheduled base period and add-on grants. The scheduled grants take effect at the base period's start.

If prices change before payment, preview the saved target and retained allocations again. After the doctor accepts the revised add-on selection, submit it to the same renewal-selection endpoint with a new idempotency key and the outstanding change request's `changeRowVersion`. Then confirm payment with the revised quote version and cash amount. The saved target plan and retained allocations govern the revision.

## Upgrades and recommendations

The doctor can retrieve `GET /doctors/me/subscriptions/{contractId}/upgrade-preview?targetPlan=PROFESSIONAL`. The response shows the full-period base difference, per-source unused credit, aggregate and applied credit, and final cash. Send the displayed `quoteVersion` as `addOnQuoteVersion` on the existing change-request POST to accept those terms. The token is required when the quote contains add-on credits. A legacy request with no accepted quote and no applicable credits can follow the existing base-upgrade flow. The change request exposes `acceptedUpgradeQuote` and `acceptedUpgradeQuoteVersion`.

| Method and path | Body or result | Permission |
| --- | --- | --- |
| GET `/doctors/me/subscriptions/{contractId}/change-requests/{requestId}/upgrade-quote` | Current terms for the owner's pending upgrade | `Subscriptions.ViewOwn` |
| POST `/doctors/me/subscriptions/{contractId}/change-requests/{requestId}/accept-upgrade-quote` | `{ rowVersion, quoteVersion }` returns updated subscription details | `Subscriptions.RequestChangeOwn` |
| GET `/admin/subscriptions/{subscriptionId}/change-requests/{requestId}/upgrade-quote` | Current terms for a pending upgrade | `Subscriptions.ReviewChangeRequests` |

For revisions, send the pending change request's row version in the owner acceptance body. Use the updated change row version for administrative approval. The admin passes the current quote version as `addOnQuoteVersion` and `amountPayable` as `amountReceived`. Confirmation recalculates under the commercial transaction lock and requires the doctor's accepted version to match when credits apply or the doctor previously accepted a quote. This includes revisions that remove all credits. Approval keeps the original base period end and supersedes only the modules fully included by the new plan. Zero cash still requires explicit approval.

`GET /doctors/me/subscriptions/{contractId}/upgrade-recommendations` compares current configuration and higher plans with sufficient capacity. POST to the same path with an array of `{ practiceId, codes }` to include additional eligible modules. The response includes full-period differences, remaining modules, capacity, and the current credit estimate. Use the recommendation to explain choices before submitting any change.

## Transfers

1. Submit `{ targetContractId, continuedReceptionIds, retainedAddOnCodes, allocationVersion }` to `POST /doctors/me/practices/{id}/subscription-allocation/transfer-quote`. The response shows source grants, target charge, calculated and applied credits, cash payable, and features that will be lost.
2. Send `{ selection, quoteVersion, replaces? }` to `POST /doctors/me/practices/{id}/subscription-allocation/transfer-requests`. The doctor explicitly confirms a zero-cash transfer through this call. An additional cash amount creates an owner-approved intent for administrative confirmation. A practice can have one open request. To replace it, obtain a fresh quote and include `replaces: { requestId, rowVersion }` for the existing request. A successful replacement retains the original as `Superseded`.
3. Read doctor transfer history at `GET /doctors/me/practice-transfer-requests`. Cancel an open or stale request with `POST /doctors/me/practice-transfer-requests/{id}/cancel` and `{ rowVersion }`. Transfer history includes `status` and `closedOnUtc`. Values are `PendingPayment`, `Confirmed`, `Stale`, `Cancelled`, and `Superseded`. `Stale` reflects the request's current quote validity and eligibility. New quote responses and accepted snapshots include `expiresAtUtc`, an exclusive UTC boundary. Legacy requests without an expiry timestamp are checked against current terms.
4. The admin queue at `GET /admin/practice-transfer-requests` contains actionable requests. The admin confirms a paid request with `POST /admin/practice-transfer-requests/{id}/approve` and `{ rowVersion, quoteVersion, amountReceived, paidAtUtc?, reference? }`.

An allowed transfer writes the replacement allocation and any replacement add-on together. In a replacement, effective paid value equals cash plus applied credit. A target plan that already includes a module continues access through its base feature. A transfer to Booking Only or an explicit release ends the Full Platform add-on. A paid future selection that retains the current allocation causes a conflict with the affected subscription ID and UTC start.

## Report export comparisons

XLSX and PDF exports use the same authorized practices and feature scopes for both periods, including the visit history used for patient cohorts. Financial figures require applicable financial coverage within the export scope. The server rechecks view, export, comparison, financial, clinical, and handover coverage used by the report before delivering the rendered file. A lost grant results in a denied response and a `DeniedBeforeRelease` audit entry.

## Errors and payment history

| Code suffix under `Subscription.` | UI response |
| --- | --- |
| `AddOnQuoteChanged` | The error details contain `quoteVersion` and `amountPayable`. Fetch the complete terms from the applicable quote or preview endpoint and present them for acceptance. Purchase, upgrade, and unpaid renewal revisions use the existing request. A transfer revision uses a replacement request. |
| `AddOnTransferAlreadyPending`, `AddOnTransferQuoteExpired` | Load the owner's transfer history and use the cancellation or replacement route. |
| `StaleRowVersion`, `AddOnScopeChanged` | Reload the practice or request and refresh its commercial state. |
| `AddOnAlreadyIncluded`, `AddOnAlreadyActive`, `AddOnAlreadyPending` | Refresh module availability and request status. |
| `AddOnIneligiblePeriod`, `AddOnDependencyMissing`, `AddOnCatalogUnavailable` | Present the eligibility requirement and refresh the catalog. |
| `AddOnRequestAlreadyProcessed`, `IdempotencyConflict`, `PaymentAlreadyRecorded` | Reload the latest operation status before attempting another mutation. |
| `PaymentAmountMismatch` | Validate the recorded cash against the latest accepted quote. |
| `PaidFutureAllocationConflict`, `AddOnTransferQuoteRequired` | Present the paid future period or use the transfer quote flow. |
| `AddOnCreditConsumed`, `AddOnPeriodOverlap` | Refresh the entitlement and credit state before continuing. |

Subscription details add add-on periods and consumed credits. The admin's existing payment history adds line items. The payment's `amount` remains cash, line cash amounts reconcile to the parent amount, and credit remains separate. Base subscription `priceAmount` remains the plan price.
