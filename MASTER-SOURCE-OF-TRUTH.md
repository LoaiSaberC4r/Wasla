# Wasla repository Master Source of Truth

This index integrates the approved business decisions available in this
repository. It does not reconstruct the unavailable original Healthcare
Platform v1.2 text or claim to contain its unseen provisions. Existing approved
domain rules remain in force; later explicit owner decisions govern conflicts.

For the PR #38 family/medical scope, read in order:

1. [Phase 16 final approved business rules](SOURCE-OF-TRUTH-PHASE-16-FINAL-BUSINESS-ADDENDUM.md).
2. [2026-11-07 family decision](SOURCE-OF-TRUTH-FAMILY-SELF-SERVICE-2026-11-07.md),
   retained as history; its disabled Production target is superseded.
3. [2026-11-08 owner decision v2](docs/family-self-service/DECISION-2026-11-08-v2.md),
   the approved Phase 16 policy, restriction grounds and activation rules.
4. [2026-11-08 owner decision v3](docs/family-self-service/DECISION-2026-11-08-v3.md),
   the latest approved storage decision: private paths are relative to
   ContentRootPath under App_Data/Wasla. V3 supersedes only the previous
   host-specific storage-path requirement; all other v2 medical, privacy,
   governance and activation rules remain unchanged.

The effective policy is WASLA-P16-FAMILY-MEDICAL-v1.0 with Product Owner approval
reference WASLA-P16-PRODUCT-OWNER-20261015. The complete evidence types, bases,
restriction/restoration requirements and five approved restriction grounds are
part of decision v2 and Production appsettings. MasterSourceOfTruthAdopted=true
records this repository integration. It does not represent external certification.

The other repository SOURCE-OF-TRUTH-* approved addenda continue governing their
respective modules. Proposed documents do not supersede final approved decisions.
No unrelated business rule, retention rule, patient identity or permission ID is
changed by this index.

[Practice-level subscription add-ons](SOURCE-OF-TRUTH-PRACTICE-ADD-ONS.md) governs
add-on purchases, credits, entitlement history, and related financial continuity.

[Transactional email design and architecture](docs/email-system/README.md) documents
the shared renderer and the existing caller-owned Email Outbox integration.

The Product Owner approved Egyptian national-format mobile storage, with Egypt
as the current registration region and E.164 for comparison and external
delivery. Formatting alone preserves the account phone revision. Ownership
verification and consent remain separate from normalization. The decision and
its rollout boundaries extend the [WhatsApp reservation pilot](docs/phase17/WHATSAPP-PILOT.md).
See the [transactional WhatsApp scope and verification guide](docs/phase17/WHATSAPP-FULL-INTEGRATION.md).
