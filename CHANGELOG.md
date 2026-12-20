## 1.16.0-dev.5 — 2026-12-20

- MW-AUDITCORE-061 allows an authorized tenant event with no record to be verified with two null entity fields. Both fields must still match the stored event exactly. Partial or blank identities remain unavailable. No schema change.

## 1.16.0-dev.4 — 2026-12-20

- Request audit events now record the user when authentication runs after the audit middleware. The event is created before the rest of the pipeline, so it previously kept the user name "System" and no user id in that ordering. The middleware now reads the authenticated principal once the request has completed and sets the user name, user id, identity id and full name on the event. Hosts that place the middleware after authentication see no change.
- New `AuditMiddlewareOptions.UserIdClaimType` (default `AppUserId`) names the claim that holds the host's user id as a GUID. A host whose name-identifier claim is that GUID sets it to `ClaimTypes.NameIdentifier`. Without a matching GUID claim no user id is stored, as before.
- A blank e-mail or name claim is now treated as absent, so the user name falls back to the identity name and is not stored as an empty string.
- Schema: migration `20261220170301_AddAuditEventTenantDateIndex` adds index `IX_AuditEvents_Tenant_Date_EventId` on `audit.AuditEvents` (`TenantId`, `InsertedDate` descending, `EventId` descending) including `EventType`, `AppUserId` and `User`, for a host's tenant-wide counts and pages over a date range.
- Request events written before this version are not changed.

## 1.16.0-dev.2 — 2026-12-19

- Add `IAuditIntegrityRebuildService.RebuildLegacyChainsAsync`. It removes integrity records written before algorithm version 4, which all sit in the system chain, and writes a new record for each of their events in the chain the event's tenant owns. Audit events are not changed or deleted.
- The rebuild discards the previous chain. New records are signed at rebuild time with the current key and carry the rebuild time as their trusted timestamp, so the first scans afterwards cover every rebuilt record. Evidence that the old chain was intact is lost; the host operator decides whether that is acceptable. The library does not authorize the caller.
- It runs in batches, can run while events are being written, can be interrupted and run again, and does nothing once no old records and no unchained completed events remain. Records already written under version 4 are kept; older events are appended after them, so a chain is not in event-time order where the two meet.
- Only events whose integrity status is Completed or Reconciled are re-chained. Events that never had a record are left to the normal integrity pipeline.
- New repository methods `IAuditIntegrityRepository.DeleteBelowAlgorithmVersionAsync` and `IAuditEventRepository.GetChainedWithoutIntegrityPageAsync`.
- No schema changes from dev.1.
- Checked on 2026-12-19: 6 SQLite tests; on the port 1435 SQL Server, 2,400 events in three chains rebuilt in 1.2 s with batches of 500, every chain contiguous and valid, second run a no-op.

## 1.16.0-dev.1 — 2026-12-19

Per-tenant integrity chains (MW-AUDITCORE-057). Breaking for hosts that call the verification API.

- The integrity hash chain is now one chain per tenant plus one system chain for events with no tenant. `AuditIntegrity.ChainId` holds the tenant ID, or `Guid.Empty` for the system chain. Sequence numbers start at 1 in each chain and are unique per (`ChainId`, `SequenceNumber`).
- Requires migration `AddAuditIntegrityChainId`. It adds the column with a default of `Guid.Empty` and replaces the unique `SequenceNumber` index with a unique (`ChainId`, `SequenceNumber`) index that still includes `TrustedTimestamp`. Existing rows are not rewritten or deleted: they become the system chain and keep verifying.
- Appends take one `sp_getapplock` per chain (`audit:integrity:append:{ChainId:N}`), so writes for different tenants no longer wait on each other. Batches take their chain locks in one fixed order.
- Algorithm version 4: the HMAC and digital signature input now includes the chain ID. Version 3 rows verify under the version 3 input and are valid only in the system chain.
- `ITamperDetectionService.VerifyChainIntegrityAsync`, `VerifySequenceIntegrityAsync` and `DetectTamperingAsync` now take an `AuditChainScope`. The scope-less overloads are removed. New `ListChainsAsync` pages through existing chains. The host must authorize the caller for the scope it passes.
- New finding: an integrity row that is not in the chain its event belongs to (`TamperDetectionService.ChainMismatchReason`, alert type `Chain Mismatch`).
- `TamperDetectionResult`, `TamperAlert` and `AuditIntegrityDto` carry `chain_id`. The exported integrity proof names the chain. Tamper security events include `ChainId` in their details.
- Callers of `CreateIntegrityRecordAsync` and `CreateIntegrityRecordBatchAsync` must set `AuditIntegrityDto.TenantId` to the event's tenant. `AuditLogger` and `IntegrityReconciliationService` now do.
- `IAuditIntegrityRepository` sequence methods take a chain ID; new `GetChainIdsAsync`.
- `AuditMaintenanceBackgroundService` checks every chain instead of one global chain.
- Not covered: detecting deletion of a whole tenant chain or of a chain's newest rows (MW-AUDITCORE-058), and per-tenant signing keys (MW-AUDITCORE-017).
- Checked on 2026-12-19: 2,822 passed, 23 skipped, 0 failed with the port 1435 SQL fixtures enabled and the Testcontainers-started fixtures (`Integration.SqlServer`, `Garnet`, `Endurance`) not run.

## 1.15.4-dev.18 — 2026-11-10

- Update dependencies and fix nullable test predicates and deprecated NUnit ordering attributes.
- No schema changes relative to dev.17.

## 1.15.4-dev.17 — 2026-10-23

- Allow in-flight and queued deferred request audit persistence to finish within one shared shutdown grace period; preserve DLQ fallback on timeout or an earlier host shutdown deadline.
- Dispatcher regression suite: 11 passed. No new migrations relative to dev.16.

## 1.15.4-dev.15 — 2026-10-19

## 1.15.4-dev.16 — Audit filter lookup reads

- Adds the incremental AddAuditEventUserIndex migration with a narrow ordered User index.
- Reads low-cardinality user/event-type options using at most 128 ordered-key probes before falling back to DISTINCT, retaining exact ordering, existing empty-value rules and search limits.
- Preserves provider/query-filter/converter/custom-collation semantics through the original LINQ/SQL path; missing indexes safely fall back until migrations are applied.
- Adds isolated 1435 SQL result/read/rollback, high-cardinality, custom-schema/collation and filtered-context/cancellation checks. Actual host timing acceptance follows package adoption and Jesse's API rebuild.


- Add a narrow InsertedDate/EventId descending index for audit key paging and date counts.
- Verify before/after plans, reads, stable page IDs/counts and actual migration rollback on a disposable SQL catalog.
- Application migration and cold-storage performance remain separate rebuild/live gates.

## 1.15.4-dev.14 — 2026-10-19

- Select ordered audit event keys before payload hydration for canonical and repository offset paging.
- Include the optional AddAuditEventWordSearch migration and reviewed full-text installer. Unsupported engines keep exact-ID/metadata reads; word activation remains deferred.
- Package delivery and host resolution are verified separately from Jesse’s application rebuild and live paging acceptance.

# Changelog

All notable changes to this project will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

### Fixed

- Give in-flight and queued deferred request audits one shared shutdown grace period before cancelling persistence; retain DLQ fallback on timeout or an earlier host shutdown deadline.

- Harden the source full-text installer to reject incompatible existing definitions and transaction/capability preconditions before deferred DDL; add a read-only readiness verifier and activation plan. Three SQL Edge negative preflight cases pass; FTS-capable positive qualification and activation remain pending. These SQL changes are not included in published dev.13.

- Bound user agents to 500 characters and request paths to 2,048 characters after redaction and sanitization, preventing oversized HTTP metadata from failing audit inserts. Restore the request-path model limit and add `RestoreAuditEventRequestPathLimit` to reconcile databases using the later 500-character snapshots.
- Map GUID-form explicit-event user IDs to the application user field while retaining the original ASP.NET identity string, restoring actor identity in indexed audit queries.

### Local prerelease — 1.15.4-dev.13 (published to both local feeds)

- Publish the current `AuditSearchRequest.EventId`/`EntityId` filters and `AuditSearchUnavailableException` required by the MillWorks audit controller, correcting the dev.12 package/source mismatch. Includes current administration, private archive transport, and metadata/actor fixes; the EF package carries `RestoreAuditEventRequestPathLimit`.
- Five packages and symbols were hash-verified and published to both local feeds, preserving existing artifacts; updated 21 active MillWorks project references. API/AI compilation and runtime acceptance remain in Jesse's rebuild batch.
- Validation: 230 focused Release tests passed; a package-only consumer compiled and executed the exact missing contracts. Corrected one stale query fixture to vary a requested entity-type filter. Full-suite/SQL qualification was not performed.
- Source, test, package and delivery evidence: `docs/evidence/audit-pipeline-2026-10/release-dev13/README.md`.

### Local prerelease — 1.15.4-dev.12 (published to both local feeds)

- Recheck recovery authorization after saving evidence, before committing, and before returning existing operation receipts or rejected no-op transitions. Inspect rechecks after loading handoff counts. Expired authority cannot commit or return protected results after database awaits.
- Add `AuditOutboxOperationConflictException` with the durable operation ID. The corresponding MillWorks source distinguishes HTTP 409 identity conflicts from HTTP 503 uncertain commits and independently commits standalone observations with fresh contexts on provider retries.
- Retain dev.11 JSON reader fixes, H4 orchestration and guarded cleanup. No schema migration or queue-format change. API compilation/runtime acceptance and H5 remain separate gates.
- Validation: 2,770 passed, one existing 10,000-row integrity SQL timeout, 23 expected skips. All 24 new recovery provider cases and all seven drainer cases passed. Three drainer tests now wait for committed outcomes instead of fixed delays. The full suite is not green; the unchanged integrity timeout remains open under H5.
- Published five packages and symbols to both local feeds; updated 21 active MillWorks projects and verified API restore against the delivered hashes. API compilation/restart and runtime acceptance remain pending.
- Validation and publication evidence: `docs/evidence/audit-pipeline-2026-10/release-dev12/README.md`.

### Local prerelease — 1.15.4-dev.9 (published to both local feeds)

- Give each EF entity mutation a GUID identity, retained across failed/cancelled saves and retired after successful SaveChanges. Separate creations with reused temporary keys and separate repeated updates no longer alias prior audit history.
- Add `AuditMutationIdentity.Capture`/`Restore` and serializable `AuditMutationToken` for caller-owned retries in replacement contexts. Callers must retain tokens and original semantic inputs; equal values cannot identify a retry. Remove the unused content-derived `AuditEnvelope.ComputeDeterministicId` helper after checking AuditCore and MillWorks callers.
- Capture unresolved generated primary keys as unknown in entity locators, snapshots, governance resource keys and subject references; retain that provenance when restoring a token after store-key fixup. No backfill, ID rewrite, ledger relaxation, migration or queue-format bump.
- Report failed envelope/logical IDs, entity types, actions and bounded error codes without payload values. Exclude internal audit receipt/handoff/resolution and subject-index bookkeeping from automatic entity-change capture via `[NoAudit]`.
- Release validation passed 2,664 tests with zero failures, plus 27 focused and four targeted SQL passes. Published all five packages/symbols to both local feeds from the fingerprinted working tree at baseline `18090b6`; changes remain uncommitted for Jesse. MillWorks dependency restore resolves the exact delivered package hashes; Jesse rebuilt/restarted the host: all 54 focused host tests pass, and populated startup has 78 new role-claim creation records with 78 receipts and no matching observed audit errors. Other producer rollout remains separate. See `docs/evidence/audit-pipeline-2026-10/release-dev9/README.md`.

### Local prerelease — 1.15.4-dev.8 (published to both local feeds)

- Coordinates all five packages at a fresh version for the reviewed H2/H3a/H3 changes below, including the split-read and late-conflict fixes. Published all five packages and symbols to both established local feeds from committed source `6f560a1`; versions and hashes were verified.
- Includes `20261016230118_AddAuditEnvelopeIdentities`. Before host activation, supply stable producer IDs/time and trusted write authorization, map/apply receipts in owning databases, update custom logger/outbox contracts, and review queue-version-1 data before enabling version 2. Existing H1 migrations and rollout gates still apply.
- Release verification: 2,644 SQL-enabled regressions and 416 final committed-source checks passed, zero failures. A package-only consumer verified all five dev.8 dependencies and contracts. No MillWorks host update or API build/restart is part of this package release. Source and package provenance is retained in `docs/evidence/audit-pipeline-2026-10/release-dev8/README.md`.

### H3a/H3 review corrections (included in dev.8)

- Recheck missing receipt evidence when source rows become visible between reads, so a concurrent atomic winner is classified as verified replay or content conflict instead of unverified historical data. Preserve unknown-history rejection.
- Preserve confirmed new/duplicate outcomes when per-event fallback discovers a late conflict. Return that conflict in complete metadata, continue unresolved inputs, and keep resilient tracing consistent with the failed result.
- Added SQL regressions for both RCSI modes and immediate/mapped outbox paths. All 14 new SQL cases pass after the fixes; 10 failed against the reviewed source. Wider verification: 322 focused and 2,443 broad passes, zero failures. Evidence: `docs/evidence/audit-pipeline-2026-10/h3-review-fixes-2026-10-16/README.md`.

### H3 exact internal outcomes (included in dev.8; host rollout pending)

- Require exact per-event metadata on the envelope logger capability. Preserve new versus content-verified duplicate outcomes through single-item, mixed and concurrent-insert recovery paths; map aliases back to EnvelopeId without aggregate guesses.
- Validate complete logger/writer/processor results before result-derived transitions or outcome counters. Contract defects leave claims recoverable, bypass ordinary failure/DLQ conversion, and fault the drainer after its configured defect threshold.
- Verification: 2,442 broad regressions and 155 focused tests passed, zero failures; the focused run includes real SQL RCSI off/on. Reports and exact commands: `docs/evidence/audit-pipeline-2026-10/h3-outcomes-2026-10-16/README.md`.
- Tag identity conflicts and unverifiable identities separately in failed-envelope metrics. Add real SQL mixed-batch race tests for both RCSI settings, SQLite fallback/replay/metrics coverage, malformed-result checks and bounded escalation coverage. See `docs/plans/BatchPublishingH3Implementation.md`.

### H3a logical event identity (included in dev.8; host rollout pending)

- Require ExplicitEventId for explicit envelopes, persist it as EventId, and reserve EnvelopeId for correlation. Compare versioned canonical semantic content through atomic identity receipts; changed or unverifiable reuse fails closed.
- Add the incremental identity-receipt migration, mandatory host authorization and explicit custom logger/outbox capabilities. Queue format advances to version 2; historical rows are not rewritten or backfilled.
- Respect SQL Server's 32-character savepoint limit; verify raw-call rollback preserves earlier caller transaction work and SERIALIZABLE entity repair blocks concurrent cleanup.
- Preserve comparison context through ordinary DLQ serialization and retain cross-store identity conflicts through the H1 failure path. SQL verification passed with RCSI off/on (178 identity/ownership and 114 final focused passes, zero failures); producer/data rollout gates remain open; see `docs/plans/BatchPublishingH3aImplementation.md`. Published dev.7 remains unchanged.

### H2 batch acceptance and failure contract (included in dev.8; host rollout pending)

- Reject null batch entries with an argument exception before either immediate writer or the outbox writer runs. Empty batches and valid input order/identity remain supported.
- Correct sink/logger contracts and README examples: immediate writers commit independently, explicit-event race recovery may partially persist, and outbox acceptance does not commit the consumer transaction. Document returned failed IDs separately from interrupted calls and preserve identities on retry.
- Add real SQLite partial-commit, retry-exhaustion, fallback-interruption and consumer-rollback coverage. Retained commands/results: `docs/evidence/audit-pipeline-2026-10/h2-acceptance-2026-10-16/README.md`. Published dev.7 packages are unchanged. H2/H3a/H3 are now published locally as dev.8; host rollout remains open.

### Outbox H1 ownership and failure recovery — 1.15.4-dev.7 (published to local feeds)

- Fresh acquisition tokens and independent untracked state scopes guard claim, grouped outcomes, bounded recovery, operator resolution and projection acknowledgement. Current tokens may finish after expiry until conditional recovery wins.
- Durable immutable operation receipts verify uncertain SQL commits without repeated state mutation. Terminal source failure and its per-cycle external DLQ projection commit atomically; projection retry never republishes audit work.
- Add host-authorized inspection, replay, skip and post-window cleanup, preserving actor/time/reason evidence. Built-in DLQs and the generic processor exclude ordinary replay of diagnostic projections. Routing metrics count confirmed external writes.
- Add `20261016210852_AddOutboxOwnershipEvidence` and `20261016211640_RetainOutboxFailureSources`; existing migrations are unchanged. Apply before starting the new drainer and coordinate host retention/authorization. Local verification: 299 passed, 19 expected provider skips.
- Published all five dev.7 packages and symbols to both established local feeds from the uncommitted working tree. Full Release verification: 2,536 passed, zero failed; 23 console skips plus nine explicit opt-outs recorded in TRX. Source/package fingerprints and commands: `docs/evidence/audit-pipeline-2026-10/release-dev7/README.md`. Distributed dev.6 is unchanged; host rollout, external copied-data handling and H2/H3a/H3 remain open.

### Sequence validation consistency — 1.15.4-dev.6 (release candidate)

- SQL Server sequence summaries now run on a dedicated connection/context in a short SERIALIZABLE transaction, independent of caller and ambient transaction isolation. The aggregate still returns at most one summary row.
- Bound each command to two seconds, lock waits to 1.5 seconds, and overall validation to a seven-second cancellation deadline. Retry lock timeout, command timeout, and deadlock failures at most twice with fresh contexts; incomplete reads throw instead of becoming corruption findings.
- Add isolated SQL concurrency coverage for append/rollback, prefix retention, interior gaps, caller isolation, cancellation, and retry exhaustion. This source change is not included in previously distributed packages and does not establish running-API acceptance.

### Local dependency update — 1.15.4-dev.5

- Update package dependencies and explicitly require System.Security.Cryptography.Pkcs 10.0.13 to replace SqlClient's vulnerable transitive 9.0.11 dependency.
- Migrate async assertions to NUnit 5 and await startup/shutdown in integrity-batcher shutdown tests.
- Publish all five packages under a coordinated prerelease version, including the pending source reconciliation and lookup migration described below. SQL Server sequence acceptance and batch hardening H1–H3 remain open; local package publication does not establish runtime acceptance.

### Package reconciliation — 1.15.4-dev.4 (not yet packed or deployed)

- Advance the shared default and all three project version overrides beyond distributed dev.3; release notes identify dev.4 and disclose the included lookup migration.
- This reserves a new identity for the pending source reconciliation. Historical dev.1/dev.3 packages must not be overwritten. Commit/package provenance, validation, and consumer delivery remain pending.
- SQL Server sequence acceptance and batch hardening H1–H3 remain open; no new runtime correctness fix is claimed by the metadata update.

### SQL stall recovery — 1.15.4-dev.3

- Both ExecuteInTransactionAsync overloads preserve the original operation/commit exception when rollback or disposal also fails. Secondary cleanup failures are attached to the original exception's Data; rollback uses an uncanceled token and transaction state is cleared before cleanup.
- No model or migration changes. Bump the affected persistence package and its dependent packages; unrelated package versions remain unchanged.

### Fixed

- Entity-envelope replay lookups now have a covering `EnvelopeId` index that includes rows with null `PropertyName`, avoiding the clustered-index scan caused by the narrower unique index. A new incremental EF migration adds the lookup index; existing migrations and uniqueness rules are unchanged.

## [1.15.4-dev.1] - 2026-10-08

### Fixed

- Sequence integrity verification now uses a single aggregate result (count, distinct count, minimum and maximum) rather than materializing the complete sequence column and copying it into another list on every background scan.
- Retains gap and duplicate detection, empty-sequence validity, and support for contiguous sequences starting above 1. Range arithmetic handles the full Int64 domain without overflow.
- Regression tests cover duplicate/gap combinations, boundary values, and a SQLite query over 2,100 rows that executes as one aggregate command.

### Changed

- Replaces `IAuditIntegrityRepository.GetAllSequenceNumbersAsync` with `IsSequenceContiguousAsync`; all in-repository callers and test mocks use the new contract. No schema change.

## [1.15.3] - 2026-10-05

### Fixed

- Explicit audit events now populate the searchable `AuditEvents.EntityId` column from envelope record IDs, allowing compliance evidence exports to discover those events. GUID IDs use canonical `D` formatting and take precedence over string IDs; string IDs are mapped when the GUID ID is absent.
- Regression coverage exercises the real batch writer/logger mapping for GUID and string record IDs and verifies entity type, searchable ID, and the `Exported` action.

### Compatibility

- No schema change. Previously stored events with missing searchable record IDs are not backfilled by this release.

## [1.15.2] - 2026-09-27

### Fixed

- Entity audit batches now check persisted envelope/property keys and write missing rows and their subject links. Mixed batches, partial replays, and repeated envelopes no longer lose new records or provoke avoidable duplicate inserts.
- Concurrent duplicate-key races retry in fresh contexts. Exhausted conflicts return retryable failures instead of acknowledging an uncommitted batch as successful.

## [1.15.1] - 2026-09-24

### Added

- **Optional ambient tenant metadata** — consumer DbContexts may implement `IAuditTenantContextSource` to supply the tenant governing an operation when a subject-indexed entity does not carry a mapped `TenantId`. An entity's own non-empty tenant always takes precedence.

### Compatibility

- Additive and opt-in. Consumers that do not register an `IAuditSubjectIdentityPolicy` have no new requirement. When subject indexing is requested, AuditCore still fails closed if neither entity metadata nor the optional context source provides a non-empty tenant.

## [1.15.0] - 2026-09-24

### Added

- **Payload-independent subject discovery** — `IAuditSubjectIdentityPolicy` lets a host declare direct typed `Guid` subject properties for audited EF entities. `AuditSaveChangesInterceptor` reads those values through EF metadata, uses original values for deleted rows, and adds bounded `AuditSubjectReference` values to the entity-change envelope without searching descriptions, snapshots, or arbitrary JSON.
- **Normalized AuditLog subject index** — `AuditEntityBatchWriter` persists one `AuditLogSubjectLinks` row per distinct envelope subject reference for every AuditLog fan-out row. Migration `20260924124659_AddAuditLogSubjectLinks` creates the indexed table and a cascading foreign key to `AuditLogs` so sanctioned retention deletion cannot strand links.
- **Tenant-scoped lookup service** — `IAuditSubjectLookupService` discovers a subject's records across typed `AuditEvents` columns, normalized `AuditLogSubjectLinks`, and typed `SecurityEvents` columns. Results use deterministic `(OccurredAt, Store, RecordId)` keyset pagination and bounded indexed queries rather than payload scans.

### Boundaries

- Subject policies describe direct person identifiers only. AuditCore does not treat arbitrary foreign keys such as `GroupId` or `ProvisioningOperationId` as subject IDs and does not infer transitive domain ownership. A host's domain inventory remains responsible for those dependent relationships.
- Existing AuditLog rows are not silently inferred or backfilled from payload text. They have no subject-link rows until a separately reviewed, typed backfill supplies them.

### Compatibility

- Additive and non-breaking. Hosts that register no subject policy retain their existing behavior; typed AuditEvent and SecurityEvent lookup remains available through the new service.

## [1.14.0] - 2026-09-23

### Added

- **Stable governance identity for entity-change audit evidence** — `AuditGovernanceIdentity` carries the required tenant identity and an optional paired canonical resource type/resource id. `AuditEnvelope.GovernanceIdentity` transports it without coupling AuditCore to a host governance implementation.
- **Host-owned canonical resource mapping** — consumers may register `IAuditResourceIdentityPolicy` implementations to map audited CLR entity types onto their own stable resource-type keys. AuditCore remains unaware of Compliance or legal-hold contracts.
- **Persisted retention metadata** — `AuditLogEntity.GovernanceMetadata` stores the bounded serialized identity for every fan-out row produced from an entity-change envelope. Migration `20260923164652_AddAuditLogGovernanceMetadata` adds the nullable `nvarchar(512)` column.

### Changed

- `AuditSaveChangesInterceptor` derives `TenantId` through EF property metadata, including original values for deleted rows, and attaches tenant-only identity when no exact resource policy applies. A single-Guid primary key becomes the resource id only when a host policy supplies a canonical type.

### Compatibility

- Additive and non-breaking. Existing audit rows remain valid with null governance metadata; retention consumers can deliberately fail closed on those legacy rows.

## [1.11.0] - 2026-07-19

### Performance

- **Audit dashboard query timeouts fixed** — `GET /audit/summary` and `GET /audit/chain/status` were hitting the 30s SQL command timeout on large audit tables. Three changes remove the underlying scans/sorts:
  - **`AuditService.GetAuditSummary` now bounds an unbounded request** — when the caller passes no `startDate`, it defaults to a 90-day lookback (`DefaultSummaryWindow`) instead of aggregating over the entire append-only history. Every summary aggregate (`CountAsync`, `GetUniqueUserCountAsync`, `GetEventTypeCountsAsync`, `GetTopUsersByActivityAsync`) now seeks a date range rather than scanning all rows. **Behavior change:** a summary with no dates previously reported all-time; callers wanting a wider/all-time range must now pass an explicit `startDate` (`DateTimeOffset.MinValue` opts back into a full scan).
  - **Covering index `IX_AuditEvents_Date_Type` now includes `[User]`** (SQL Server only; migration `20260719131302_AddAuditEventsUserCoveringIndex`). The distinct-user count and top-users aggregation are served entirely from the date-range index — no clustered-index key lookups. `[User]` is a string column that no index previously covered.
  - **`TamperDetectionService.VerifyChainIntegrityAsync` switched from OFFSET to keyset pagination** — OFFSET paging (`Skip(skip)/Take`) re-sorted the whole window and grew more expensive with every page (quadratic over a high-volume window). It now seeks `WHERE SequenceNumber > @last ORDER BY SequenceNumber` over the unique `IX_AuditIntegrity_SequenceNumber` index, so each page is a bounded index-range read with no sort.

### Added

- **`IAuditIntegrityRepository.GetWithAuditEventsAfterSequenceAsync`** — keyset (seek) pagination over `SequenceNumber` for chain walks; additive, non-breaking. The existing `GetWithAuditEventsPagedAsync` (OFFSET) remains for callers that need arbitrary-offset paging.

### Deployment Notes

- Migration `20260719131302_AddAuditEventsUserCoveringIndex` **drops and recreates** `IX_AuditEvents_Date_Type` to add the `INCLUDE (User)` column. On a large `AuditEvents` table on non-Enterprise SQL Server this is an **offline** index rebuild that briefly locks the table — schedule off-peak, or add `WITH (ONLINE = ON)` manually on Enterprise.

## [1.10.0] - 2026-07-06

### Added
- **NIST compliance validator** — `NistValidator` (`MillWorks.AuditCore.Services.Validators`) registers an `IComplianceValidator` for `ComplianceStandard.NIST`, which previously had none. Before this, `AuditComplianceService.GenerateComplianceReportAsync(ComplianceStandard.NIST, …)` and `ValidateEventTypeComplianceAsync(…, NIST, …)` threw `NotSupportedException: Compliance standard NIST not supported`, breaking any consumer that mapped a NIST-family framework (NIST 800-53 / CSF / 800-171) onto that standard.
  - **Approximate, overlap-derived coverage** — rather than duplicating a full NIST 800-53 control catalog, `NistValidator` composes the existing `StigValidator` (DISA STIG controls map directly onto the NIST 800-53 AU/AC/IA/SI families) with the `Iso27001Validator` (ISMS logging/monitoring breadth), unioning their findings de-duplicated by rule name. The two validators' rule-name spaces (`… (V-###### / AU-*)` vs `… (A.12.4.*)`) do not collide.
  - **Always returns real results when invoked** — runs whenever `NIST` **or** either constituent standard (`STIG` / `ISO27001`) is enabled, and force-enables `STIG` + `ISO27001` in the delegated context so the sub-validators always execute. This deliberately differs from the single-standard validators (which early-return when their standard is disabled): a NIST report is *derived from* the overlap, and an empty report is dangerous for continuous-monitoring drift trackers that read "no failing rules" as "every control now passes" and would falsely auto-resolve open NIST drift.
  - Registered in `MillWorksAuditBuilder.UseCompliance` via `TryAddEnumerable` with a factory (it composes the two stateless, unregistered constituent validators itself). Additive and non-breaking.

## [1.9.4] - 2026-07-02

### Dependencies
- Bumped the `MillWorks.Cryptography` dependencies to the latest local build: `MillWorks.Cryptography` `0.1.0` → `0.1.2` (`MillWorks.AuditCore.Services`) and `MillWorks.Cryptography.FileSystem` / `MillWorks.Cryptography.KeyVault` `0.1.0` → `0.1.2` (`MillWorks.AuditCore.AspNetCore`); `MillWorks.Cryptography.Abstractions` arrives transitively at `0.1.2`. Dependency-only patch — no AuditCore public API change; the full solution builds clean against `0.1.2`.

## [1.9.3] - 2026-07-02

### Changed
- **Crypto standardization — AuditCore consumes `MillWorks.Cryptography`** (plans `docs/plans/completed/A1-ConsumeCryptography.md` + `A2-ConsumeCryptographyEncryption.md`). AuditCore takes its first upstream MillWorks dependency and stops hand-rolling cryptographic primitives; there is no dependency cycle (Cryptography references nothing in AuditCore).
  - **Integrity chain (A1)** — `TamperDetectionService` delegates its primitives to the shared library while keeping chain orchestration in AuditCore. Event hash / checksum route through `IHasher.Sha256`; the chain-binding HMAC through `HmacSha256Signer` (`ISigner`/`IVerifier`); the optional RSA-PSS digital signature through `RsaPssSigner` — each over a **dedicated** `ISigningKeyProvider`. Constant-time compares → `ConstantTime`, Base64 → `CryptoEncoding`, dev master-key RNG → `ISecureRandom`. **Unchanged and still AuditCore-owned**: `sp_getapplock` serialization, sequence allocation, previous-hash linkage, the atomic event+integrity transaction, persistence, the retry/DLQ path, the length-prefixed field projection, and `AuditCanonicalizer` (deliberately **not** swapped to the RFC 8785 byte primitive — it is internal tamper-evidence verified only by AuditCore, so the event-hash/checksum byte projections stay byte-identical to 1.9.2).
  - **Field encryption (A2)** — `FieldEncryptionService` consumes Cryptography's `IAeadCipher` (`AesGcmCipher`) + `IEncryptionKeyProvider` (`FileEncryptionKeyProvider` / `AzureKeyVaultEncryptionKeyProvider`, which own HKDF field derivation, rotation/versioning, and at-rest master-key wrapping) instead of AuditCore's own AES-GCM cipher and key stores. **Unchanged**: the `IFieldEncryptionService` contract, `EncryptedValueConverter`, `ModelBuilderEncryptionExtensions`, `FieldEncryptionException`, and the `[EncryptedField]` / `[SensitiveData]` attributes. Because the EF value converter is synchronous, the converter call path runs sync-over-async over the async-only provider (steady-state CPU-bound HKDF after the master key is cached).

### Added
- **Rotation-safe integrity key ids** — every integrity row now persists the producing key id (`AuditIntegrityEntity.HmacKeyId`, `AuditIntegrityEntity.DigitalSignatureKeyId`; additive migration `20260628213010_AddIntegritySigningKeyIds`). Verification rebuilds the exact `SignatureEnvelope` and reselects that key id, so verification is unambiguous and survives signing-key rotation.
- **Integrity-key backend configuration** — new `SecurityOptions.IntegrityKeyStorePath`, `SecurityOptions.IntegrityKeyMasterKeyBase64`, and `SecurityOptions.AllowIntegrityKeyAutoGeneration`. `MillWorksAuditBuilder.UseSecurity` wires `AddMillWorksCryptography()` plus two **disjoint** file-system `ISigningKeyProvider`s (HMAC under `…/hmac`, RSA-PSS under `…/rsa`) and their signers via `TryAdd`, so a host can override with a KeyVault-backed signer. The RSA backend is built only when `EnableDigitalSignatures` is on. The "signing key required in Production" rule moved from `AuditOptions`/the ctor to the key backend: **Production fails closed** when no `IntegrityKeyMasterKeyBase64` is configured; non-Production uses a warned, process-ephemeral master key + temp store (signatures do not survive a restart).
- **`IntegrityKeyUsageIsolationTests`** — boots the real DI graph and asserts the HMAC and RSA integrity keys come from disjoint key spaces (distinct key ids; neither verifies the other's envelope) and that `TamperDetectionService` takes no `IEncryptionKeyProvider` / AEAD dependency (cannot cross-route an encryption key onto the signing path). New shared test helper `Helpers/FakeEncryptionKeyProvider.cs` backs the rewritten encryption fixtures over the **real** `AesGcmCipher`.

### Removed
- **BREAKING — AuditCore's own crypto provider stack** — deleted `Abstractions/Interfaces/IEncryptionKeyProvider.cs`, `Services/Providers/FileBasedKeyProvider.cs`, `Services/Providers/AzureKeyVaultProvider.cs`, `Services/Providers/KeyProviderException.cs`, `Services/FieldKeyDerivation.cs`, and `Services/EncryptedFieldPayload.cs`. File/Key-Vault key storage, HKDF derivation, and key-file wrapping are now owned (and tested) by `MillWorks.Cryptography`. No type forwarders ship (greenfield posture). This also removes the name collision between AuditCore's `IEncryptionKeyProvider` / `KeyProviderException` and Cryptography's.
- **BREAKING — key-source options** — removed `AuditOptions.HmacKey` and `SecurityOptions.DigitalSignaturePrivateKeyPath` / `DigitalSignaturePublicKeyPath` (and the HmacKey-in-Production and HmacKey-with-DigitalSignatures validators). Integrity signing keys now resolve through `ISigningKeyProvider`, not from configuration.
- Provider-internal test fixtures (`AzureKeyVaultProviderTests`, `FileBasedKeyProviderSecurityTests`, `EncryptionKeyProviderTests`, `FieldKeyDerivationTests`) — the storage, rotation, HKDF-derivation, and key-file-wrapping behavior they covered moved to the `MillWorks.Cryptography` suite. AuditCore's responsibility shrank to the storage envelope, AAD binding, the `IFieldEncryptionService` boundary, and DI wiring, which the rewritten fixtures cover.

### Breaking Changes
- **Stored field-encryption frame changed `ENC_V1:` → `ENC2:`** — the canonical AEAD frame is now `[version:1][nonce:12][tag:16][ciphertext]`, wrapped in an `ENC2:` envelope that length-prefixes the producing key version. The field name, key version, and `KeyScope.Global` scope are bound into the AEAD associated data (`AeadContext.ForKey`), so a cross-field or cross-version swap now fails GCM authentication — a cryptographically enforced check that replaces the previous stored-`FieldName` string compare. Ciphertext written by ≤1.9.2 (the `ENC_V1:` + Base64-JSON frame) is not readable; greenfield, so there is no stored ciphertext to honor.
- **HMAC and RSA signature values change** — the signing-key source moved from `AuditOptions`/`SecurityOptions` config to `ISigningKeyProvider`. No stored integrity chains exist (greenfield); tests recompute / round-trip rather than pin literal hashes.
- **New upstream package dependencies** — `MillWorks.AuditCore.Services` references `MillWorks.Cryptography` `0.1.0`; `MillWorks.AuditCore.AspNetCore` references `MillWorks.Cryptography.FileSystem` `0.1.0` and `MillWorks.Cryptography.KeyVault` `0.1.0` (all from the `MillWorksLocal` feed; `MillWorks.Cryptography.Abstractions` arrives transitively). `.Services` drops its now-unused `Azure.Security.KeyVault.Secrets` + `Azure.Identity` references (it keeps `Azure.Storage.Blobs` for archival); `.AspNetCore` gains `Azure.Security.KeyVault.Secrets` `4.11.0` + `Azure.Identity` `1.21.0` for the direct `AzureKeyVaultEncryptionKeyProvider` / `SecretClient` construction.

### Dependencies
- Bumped `StackExchange.Redis` `3.0.7` → `3.0.11` (`MillWorks.AuditCore.Services`) and `Testcontainers.MsSql` `4.12.0` → `4.13.0` (test project only).

## [1.9.2] - 2026-06-28

### Removed
- **BREAKING — security-event `Status` lifecycle** — removed the `Status` property (and the `IX_SecurityEvents_Status` index) from `AuditSecurityEventEntity`, `Status` from `SecurityEventDto`, the `GetOpenEventsAsync` method (from `IAuditSecurityEventService`, `AuditSecurityEventService`, `ISecurityEventRepository`, and `SecurityEventRepository`), and the `SecurityEventStatus` enum. A schema-only migration (`SecurityEventStatusRemoval`) drops the `Status` column and index from the `SecurityEvents` table (no data backfill — greenfield). Security events are immutable facts with no in-AuditCore lifecycle; triage/resolution (`Open → Investigating → Resolved`) is owned by the application security layer (MillWorks.Security). Completes the cleanup begun in 1.9.1 (Scope B in `docs/plans/SecurityEventAppendOnlyCleanup.md`). No AuditCore or MillWorks consumer referenced these members (verified 2026-06-28).

## [1.9.1] - 2026-06-28

### Removed
- **Dead security-event resolution columns** — removed `ResolvedAt`, `ResolvedBy`, and `Resolution` from `AuditSecurityEventEntity`, `SecurityEventDto`, and the entity↔DTO mappings, with a schema-only migration (`SecurityEventAppendOnlyCleanup`) dropping those columns from the `SecurityEvents` table (no data backfill — greenfield). These fields became inert in 1.9.0 when `ResolveEventAsync` was removed: security events are append-only, and triage/resolution is owned by the application security layer (MillWorks.Security), not AuditCore. `Status` and `GetOpenEventsAsync` are intentionally retained. Note: removing public `SecurityEventDto` properties is technically a breaking change, but no AuditCore or MillWorks reader of these fields exists (verified 2026-06-28). A further optional cleanup of the `Status` lifecycle is tracked as Scope B in `docs/plans/SecurityEventAppendOnlyCleanup.md`.

## [1.9.0] - 2026-06-28

### Added
- **Append-only immutability enforcement** — new `IAppendOnlyEntity` marker interface in `MillWorks.AuditCore.Abstractions` (dependency-free; the package still references only `OpenTelemetry.Api`) and `AppendOnlyInterceptor`, a sealed EF Core `SaveChanges` interceptor in `MillWorks.AuditCore.EntityFramework`. A marked entity that enters the `Modified` or `Deleted` state makes `SaveChanges`/`SaveChangesAsync` throw `InvalidOperationException` (the message names the offending entity type). The `AppendOnlyEntity` base class implements the marker, so `AuditLogs` and `AuditIntegrity` are enforced insert-only automatically; the interceptor is wired onto `AuditDbContext` by `UseEntityFramework`. `ExecuteUpdate`/`ExecuteDelete` and raw SQL bypass the change tracker and this guard by design (sanctioned retention pruning / GDPR/HIPAA erasure). Consumer entities can adopt the marker directly without taking an EF Core dependency.
- **`AppendOnlyInterceptorTests`** — insert allowed; modify/delete throw with the entity type name in the message; unmarked entities are unaffected (opt-in); the `ExecuteDelete` change-tracker bypass is verified on a relational (SQLite) provider.

### Changed
- **Security events are now append-only** — `AuditSecurityEventEntity` implements `IAppendOnlyEntity` (directly, since it extends `AuditAggregateRoot`), so a recorded security event is an immutable fact: it can be inserted but never updated or deleted through the change tracker. `RecordEventAsync` is unchanged and remains fail-closed.

### Removed
- **BREAKING — `IAuditSecurityEventService.ResolveEventAsync`** — the in-place resolution mutation (`Status → Resolved` plus `ResolvedAt`/`ResolvedBy`/`Resolution`) was removed from both the interface and `AuditSecurityEventService`. Security-event triage and resolution lifecycle are owned by the application security layer (MillWorks.Security), not AuditCore. The `Status`/`ResolvedAt`/`ResolvedBy`/`Resolution` columns and DTO fields remain for now but are no longer written by AuditCore and may be removed in a future release.

## [1.8.12] - 2026-06-24

### Changed
- **Replaced Mapster with explicit static mappers** — entity↔DTO mapping (`AuditEventEntity`/`AuditEventDto`, `AuditLogEntity`/`AuditLogDto`, `AuditIntegrityEntity`/`AuditIntegrityDto`, `AuditArchiveRecordEntity`→`ArchiveMetadata`, `AuditSecurityEventEntity`/`SecurityEventDto`) is now handled by hand-written static extension methods in `MillWorks.AuditCore.Services.Mapping` (`AuditEventMappings`, `AuditLogMappings`, `AuditIntegrityMappings`, `ArchiveMappings`, `AuditSecurityEventMappings`). The audit services (`AuditService`, `AuditQueryService`, `AuditSearchService`, `AuditSecurityEventService`, `AuditArchivalService`) no longer take an injected `IMapper`; mapping is an internal implementation detail. Output is 1:1 with the former Mapster configuration (including the `Status.ToString()`/`ArchiveHash` rules and the `Details`↔`DetailsJson` handling), verified by `AuditMappingTests` plus the full unit and SQLite/SQL Server integration suites.

### Removed
- **Mapster dependency** — dropped the `Mapster` and `Mapster.DependencyInjection` package references from `MillWorks.AuditCore.Services` (and the test project's `Mapster` reference). `AddMillWorksAudit` no longer registers an `IMapper` or applies `AuditMappingConfiguration` to `TypeAdapterConfig.GlobalSettings`, so AuditCore can no longer interfere with a consumer's own Mapster setup.
- **`AuditEntry` DTO** — removed the unused `MillWorks.AuditCore.EntityFramework.Dto.AuditEntry` type; its only references were the deleted Mapster mapping configuration and its tests (the EF interceptor builds `AuditEventEntity` directly).

### Added
- **Sample project Docker setup** — `samples/MillWorks.AuditCore.SampleProject/docker-compose.yml` brings up SQL Server 2022 for local development (with documented SQL Server 2025 and Azure SQL Edge alternatives, and an Apple-Silicon/Rosetta note), alongside `appsettings.Development.json` (`EnsureDatabaseCreated`) and launch settings so the sample runs end-to-end against a containerized database.

## [1.8.2] - 2026-05-22

### Fixed
- **UTF-8 safe string truncation** — `SensitiveContentSanitizer.TruncateSafe` now checks for high surrogates before truncating, preventing split of multi-byte UTF-8 characters. Applied to `SensitiveContentSanitizer.Sanitize` and `AuditOutboxDrainer.TruncateError`.
- **`AuditEventRedactionHelper` null `SystemFields` handling** — `RedactEvent` now returns `null` for `SystemFields` when the original is null, instead of throwing `ArgumentNullException` from the `Dictionary` constructor.
- **`GetByOffsetAsync` ordering warning** — `Repository<T>.GetByOffsetAsync` now logs a debug warning when called without an `orderBy` parameter, since results may be non-deterministic without explicit ordering.

## [1.7.6] - 2026-05-19

### Added
- **OpenTelemetry distributed tracing** — `AuditActivitySource` (`MillWorks.AuditCore` ActivitySource) emits spans for audit operations: `audit.write`, `audit.write_batch`, `audit.query`, `audit.archive`, `audit.restore`, `outbox.write`, `outbox.drain`, `integrity.write`, `integrity.flush`. Spans include contextual tags (`audit.event.id`, `audit.event.type`, `batch.size`, `outcome`, etc.) and events for retries, DLQ routing, and integrity failures. Zero overhead when no listener is registered.
- **`AddAuditCoreInstrumentation()` extension** — registers the AuditCore ActivitySource with OpenTelemetry's `TracerProviderBuilder` for Jaeger/Zipkin/OTLP export.
- **`AuditActivitySourceTests`** — 13 unit tests verifying span creation, tags, events, trace context propagation, and zero-overhead when no listener.

### Changed
- **README Observability section** — updated to document both metrics and distributed tracing, with combined `WithMetrics()` + `WithTracing()` example.

## [1.7.5] - 2026-05-18

### Changed
- **File-based key provider fail-safe mode** — `FileBasedKeyProvider` now defaults to `allowAutoKeyGeneration: false`. When no encryption keys exist, it throws `KeyProviderException` instead of silently auto-generating keys. Dev/bootstrap scenarios can opt-in with `UseFieldEncryptionWithFileStorage(..., allowAutoKeyGeneration: true)`. Production deployments must pre-provision keys or explicitly enable auto-generation.
- **Query service page size limits** — `AuditQueryService` and `AuditSearchService` now enforce consistent page size limits via `QueryLimits.Clamp()`: requests above `MaxPageSize` (1000) are clamped, requests ≤0 default to `DefaultPageSize` (50).
- **RSA key cache path isolation** — `TamperDetectionService` RSA key caching changed from static nullable fields to path-keyed `ConcurrentDictionary<string, Lazy<RSAParameters>>`. Multiple service instances with different key paths (multi-tenant hosts, test isolation) now correctly load and cache their respective keys instead of sharing a single global cache.
- **Startup jitter for reconciliation** — `IntegrityReconciliationService` adds random jitter (0-5s) to the 10s startup delay to avoid thundering herd when multiple nodes restart simultaneously.

### Fixed
- **`AuditDbContext` rename cleanup** — Updated remaining references from `AuditApplicationDbContext` to `AuditDbContext` in `AuditModelCacheKeyFactory` and `DesignTimeDbContextFactory`.

## [1.8.0] - 2026-05-19

### Added
- **Transactional outbox sink** (Redesign Phase 06) — `TransactionalOutboxSink` and `AuditOutboxDrainer` provide atomic audit+business commit for regulated/zero-loss-durability deployments via a transactional outbox pattern. New `AuditOutboxEntity` row written inside the consumer's transaction, drained to audit DbContext by background `AuditOutboxDrainer`. `SecurityOptions.AuditSinkMode` selects `Immediate` (default, decoupled) or `TransactionalOutbox` (opt-in atomic commit). Drainer uses configurable polling/backoff, distributed lock for leadership, DLQ routing on exhausted retries, and emits `audit.outbox.drainer.failed` System.Diagnostics.Metrics counter. New `IConsumerDbContextAccessor` allows outbox writer to reach consumer DbContext. Migration `AddAuditOutbox` creates `audit.AuditOutbox` table. 7-test `TransactionalOutboxSinkTests` and 4-test `OutboxDrainerIntegrationTests` (SQL Server) cover envelope serialization, consumer rollback atomicity, drainer processing, retry exhaustion with metric capture, and DLQ routing. See `docs/redesign/Phase06-OutboxSink.md`.
- **`IAuditSink` abstraction** (Redesign Phase 01) — new contract `MillWorks.AuditCore.Abstractions.Interfaces.IAuditSink` with a single `PublishAsync(AuditEnvelope, CancellationToken)` method. The accompanying `AuditEnvelope` record (`Models/AuditEnvelope.cs`), `AuditEnvelopePropertyChange` record (`Models/AuditEnvelopePropertyChange.cs`), and `AuditEnvelopeKind` discriminator enum (`Enums/AuditEnvelopeKind.cs`) carry every field a sink needs to persist an audit row — entity-change diffs and explicit-event payloads — without referencing any EF or persistence type. No implementations, callers, or DI registrations land in this phase; new types compile and a 9-test `AuditEnvelopeTests` fixture covers construction, immutability, and record equality. See `docs/redesign/Phase01-AuditSinkAbstraction.md` and the master `docs/RedesignPlan.md` for the full sink-redesign arc.
- **Default `ImmediateSink`** (Redesign Phase 02) — `MillWorks.AuditCore.Services.Sinks.ImmediateSink` (internal sealed) is now the registered `IAuditSink`. `EntityChange` envelopes route through a new internal `IAuditEntityWriter` (default impl `AuditDbContextEntityWriter`) that opens a fresh scoped `AuditApplicationDbContext` per call via `IServiceScopeFactory` and commits the audit row(s) on its own transaction — decoupled from any consumer save in flight, matching the locked `AuditSinkMode.Immediate` posture (Phase 05 formalizes the dedicated `AuditDbContext`; Phase 06 adds the opt-in transactional outbox for fail-closed durability). `ExplicitEvent` envelopes forward to `IAuditLogger.LogAsync` after a straightforward field copy onto `AuditEvent`. The sink path exists end-to-end but nothing yet publishes through it — Phase 03 wires the interceptor. New 10-test `Sinks/ImmediateSinkTests.cs` covers dispatch, mapping, unknown-kind throw, null-envelope guard, DI resolution, and SQLite-backed writer verification for both `PropertyChanges` and `AdditionalData` paths.
- **`IAuditContextSource`** (Redesign Phase 04) — new read-only contract `MillWorks.AuditCore.Abstractions.Interfaces.IAuditContextSource` exposes `CurrentUserId`, `CurrentCorrelationId`, `CurrentIpAddress`, and `CurrentUserAgent`. Any consumer `DbContext` (or other context-bearing object) can implement it to flow request context into `AuditEnvelope` instances published by the interceptor — without referencing the `MillWorks.AuditCore.EntityFramework` package. `AuditApplicationDbContext` declares the interface; its existing settable properties already satisfy the contract, so this is a one-line declaration change with zero behavior shift on the audit-owned context. The interface is deliberately read-only (getters only): how implementations *set* values stays a private concern, keeping the public surface minimal. New 4-test `Abstractions/AuditContextSourceTests.cs` covers a fully-implementing consumer context, a partially-implementing context (only correlation populated), a non-implementing context (all four envelope fields stay null, no exception), and asserts that `AuditApplicationDbContext` itself satisfies the interface. README §174-182 ("Automatic Entity Change Tracking") will gain an `IAuditContextSource` mention in Phase 10.

### Changed
- **Drop `AuditLogEntity` coupling from interceptor** (Redesign Phase 07) — `AuditSaveChangesInterceptor.GetAuditableEntries` no longer checks whether the saving `DbContext`'s model includes `AuditLogEntity`. With the sink owning persistence (Phases 02-06), any `DbContext` with the interceptor registered now produces audit rows regardless of its entity model. Provider dispatch casts (`ScopedServiceProvider`, `IsDispatchingProviders`, `PendingProviderDispatches`) lifted from `context as AuditDbContext` to new `IAuditProviderDispatchSource` interface in Abstractions — consumer DbContexts that want provider dispatch implement the interface; non-implementing contexts silently no-op on dispatch (correct behavior). `AuditDbContext` implements `IAuditProviderDispatchSource`. New 4-test `BareConsumerDbContextTests` covers: bare consumer DbContext (no AuditCore entities) + interceptor produces audit rows; `IAuditContextSource` implementation flows user/correlation to envelopes; `IAuditProviderDispatchSource` implementation enables provider dispatch; non-implementing context gracefully no-ops on dispatch. See `docs/redesign/Phase07-DropEntityCoupling.md`.
- **Interceptor → `IAuditSink` refactor** (Redesign Phase 03) — `AuditSaveChangesInterceptor` no longer touches the saving `DbContext`'s `DbSet<AuditLogEntity>`. It now constructs a single `AuditEnvelope` per change-tracker entry (private `BuildEnvelope(entry, ctx)`) and publishes through `IAuditSink.PublishAsync` resolved per save from a constructor-injected `IServiceScopeFactory`. One envelope per entity entry: Modified entries carry the per-property diff list on `AuditEnvelope.PropertyChanges`; Added/Deleted entries carry the snapshot JSON on `AuditEnvelope.AdditionalData`. The writer (Phase 02 `AuditDbContextEntityWriter`) still emits one `AuditLogEntity` row per changed property for Modified entries, so the storage row contract is unchanged. The fail-closed try/catch (`IAuditFailurePolicy`) and `EnforceConsentRequirements` flow are bit-for-bit identical; the only deliberate semantic shift is Modified-entry `Description` text — formerly `"Updated {Property} on {Entity}"` per row, now `"Updated {Entity}"` for the entity-level envelope (the `PropertyName` column is unchanged). `MillWorksAuditBuilder` now passes `IServiceScopeFactory` into the interceptor factory. New 8-test `EntityFramework/InterceptorSinkRoutingTests.cs` pins the contract: per-entry envelope shape, FERPA description prefix and metadata, no-diff Modified entries skip publish, sink throws propagate as `AuditIntegrityException` under `FailClosedForRegulated` and are swallowed under `Permissive`. The seven pre-existing `EntityFramework/*InterceptorTests.cs` fixtures were forklifted to build a real DI graph (sink + writer + audit DbContext sharing an in-memory database name with the test's saving DbContext) so audit rows written via the writer's fresh scope are visible to assertions in the test context — the unavoidable cost of moving from direct-write tests to interceptor → sink → writer tests.
- **Interceptor reads context via `IAuditContextSource`** (Redesign Phase 04) — `AuditSaveChangesInterceptor` no longer casts `context as AuditApplicationDbContext` to read the four request-context fields. Cast sites in `EnforceConsentRequirements` (consent userId), in the static `AddComplianceSecurityEvent` helper (security-event IpAddress), in `ProcessAuditableEntriesAsync` (correlationId for fail-closed logging), and in `BuildEnvelope` (all four envelope fields) now use `context as IAuditContextSource`. Provider-dispatch casts (`ScopedServiceProvider`, `IsDispatchingProviders`, `PendingProviderDispatches`) are deliberately untouched — they belong to the provider-dispatch concern and lift in Phase 07/08, not here. Behavior is unchanged: a `DbContext` that does not implement `IAuditContextSource` returns null from the cast, and all four context fields end up null on the envelope (matches the prior `AuditApplicationDbContext`-only behavior bit-for-bit). Existing 241-test EF interceptor suite green without modification.

### Fixed
- **`AuditOutboxEntity` ignored configurable schema** (Phase 06 fix) — `AuditOutboxEntity` had `[Table("AuditOutbox", Schema = "audit")]` attribute that overrode `EntityFrameworkOptions.Schema`. Fixed by adding explicit `entity.ToTable("AuditOutbox", _schema)` in `AuditDbContext.OnModelCreating` to respect the configured schema.
- **`AuditDbContextEntityWriter` dropped `AdditionalData` on Modified-entity per-property fan-out** (Phase 02 contract gap). The writer's no-changes path applied `envelope.AdditionalData` to the row, but the per-property fan-out path silently omitted it, so FERPA metadata attached to Modified envelopes would have disappeared once the Phase 03 interceptor wiring landed. The writer now sets `AdditionalData = envelope.AdditionalData` on every row in the fan-out, restoring the existing `FerpaInterceptorTests.ModifiedFerpaEntity_HasFerpaMetadataInAdditionalData` contract. New regression test `AuditDbContextEntityWriterTests.WriteEntityChangeAsync_PropertyChanges_PropagatesAdditionalData`.

### Breaking Changes
- **Marker attributes and `AuditLogDto` lifted to `MillWorks.AuditCore.Abstractions`** (Redesign Phase 04.5) — `[PHI]`, `[FERPA]`, `[SensitiveData]`, `[NoAudit]`, the paired `SensitiveDataType` enum, and `AuditLogDto` move from `MillWorks.AuditCore.EntityFramework.{Attributes,Dto}` to `MillWorks.AuditCore.Abstractions.{Attributes,Dto}`. Consumer libraries that decorate entity properties for audit policy or that consume `AuditLogDto` query results can now depend solely on `MillWorks.AuditCore.Abstractions` — the EF package reference is no longer required for what is fundamentally a metadata or pure-DTO concern. `[EncryptedField]` and `[Auditable]` deliberately stay in `MillWorks.AuditCore.EntityFramework.Attributes` because they are paired with EF value-converter / model-builder plumbing; `ArchiveMetadata`, `ArchiveRecord`, `AuditArchive`, and `AuditEntry` stay in `MillWorks.AuditCore.EntityFramework.Dto` because they are coupled to EF archive entities. **No type forwarders ship** (greenfield posture per the redesign plan): code that imports `using MillWorks.AuditCore.EntityFramework.Attributes;` solely for the four lifted attributes, or `using MillWorks.AuditCore.EntityFramework.Dto;` solely for `AuditLogDto`, will not compile against this release. Required migration: switch the `using` statements to the matching `MillWorks.AuditCore.Abstractions.*` namespaces. Inside this repo, all 22 internal call sites (interceptor, attribute scanner, regulated-failure policy, EF entities, model-builder extension, services, and tests) are updated. Cross-repo: six MillWorks consumer libraries (Compliance, Identity, DataProcessing, Notification, SqlBuilder, Ai) carry `using` statements that reference the old namespaces and will fail to compile until the Phase 09 migrations land — MillWorks pins the previous AuditCore release until that follow-up ships. Version bump: AuditCore goes to `2.0.0-preview` (the redesign's first SemVer-major break to public surface); stable `2.0.0` cuts after Phase 09 closes the consumer-library window. New 7-test `Abstractions/LiftLocationTests.cs` pins each lifted type's namespace and assembly so a regression that re-introduces an EF-package sibling fails at the unit-test level. See `docs/redesign/Phase04-5-AttributesToAbstractions.md`.
- **`AuditApplicationDbContext` renamed to `AuditDbContext`** (Redesign Phase 05) — the EF Core context that owns the `audit` schema is now `MillWorks.AuditCore.EntityFramework.Data.AuditDbContext`; the "Application" suffix was a vestige of the single-DbContext era. The file is renamed (`Data/AuditApplicationDbContext.cs` → `Data/AuditDbContext.cs`); 296 references across 103 .cs files swept (interceptor, sinks, writer, `MillWorksAuditBuilder`, `AuditModelCacheKeyFactory`, `DesignTimeDbContextFactory`, EF migrations, integration tests). Namespace unchanged. **No type forwarders ship** (greenfield posture). The sink writer (Phase 02 `AuditDbContextEntityWriter`) already resolved a fresh scoped `AuditDbContext` per publish via `IServiceScopeFactory.CreateAsyncScope()` — Phase 05's isolation goal was already met by Phase 02's writer design, so no writer-code edit was required. **Behavior change**: by default (`AuditSinkMode.Immediate`) audit rows now commit on the audit-owned context's connection independently of the consumer's saving transaction — a consumer's `SaveChangesAsync` rollback no longer rolls back the audit row. Desirable for forensic completeness (an attempted-and-rolled-back write is still audit-worthy). Strict-mode coupling (audit-and-business share a transaction) becomes opt-in via the `TransactionalOutboxSink` in Phase 06. The `FailClosedForRegulated` posture is unchanged — the interceptor's catch block still rethrows `AuditIntegrityException` on sink-publish failure, propagating through the consumer's outer save (verified by existing FailClosed sqlite integration tests). The `sp_getapplock` chain lock now lives on the audit-owned connection's transaction (`@LockOwner = 'Transaction'`) — correct, no code change. Schema stays `audit`; the rename does NOT regenerate migrations. New 2-test `Sinks/ImmediateSinkIsolationTests.cs` covers success-path isolation (audit row survives consumer rollback) and permissive failure isolation (sink-publish throw under `Permissive` does not roll back consumer save). See `docs/redesign/Phase05-AuditDbContextSeparation.md`.

## [1.6.2] - 2026-04-24

### Fixed
- **Scoped `AuditApplicationDbContext` identity-map conflict on `ResilientAuditLogger` retry** — `ResilientAuditLogger.LogAsync` and `LogBatchAsync` now create a fresh DI scope per retry attempt and resolve a fresh `AuditLogger` (with a fresh `AuditApplicationDbContext`) from it. Any failure inside `AuditLogger`'s atomic event + integrity transaction (applock timeout, digital-signature failure, transient DB blip, future bug elsewhere in the lambda) rolls back but leaves the added `AuditEventEntity` tracked on the scoped `DbContext`. On the pre-fix retry path the decorator's `innerLogger` was the same `AuditLogger` with the same scoped context, so attempt 2's `AddAsync` threw `InvalidOperationException: The instance of entity type 'AuditEventEntity' cannot be tracked because another instance with the same key value for {'EventId'} is already being tracked`. The identity-map throw masked the original failure, drove all four attempts to fail, and dead-lettered the event. Scope-per-retry gives each attempt a clean `ChangeTracker`. The decorated `innerLogger` is retained for `BeginOperationAsync` / `EndOperationAsync` / `CreateScope`, which rely on a single `AuditLogger` instance's `_activeOperations` dictionary for operation-scope continuity. New regression test `ResilientAuditLoggerRetrySqliteTests` asserts retry succeeds, the event commits exactly once, and the DLQ stays empty; verified red on pre-fix code and green with the fix.

### Changed
- `AuditLogger` is unsealed and `LogAsync(AuditEvent, …)` / `LogBatchAsync` marked `virtual`. Minimum API-surface change so the test harness's `ScopeFactoryForwardingAuditLogger` can subclass and forward calls to the shared `Mock<IAuditLogger>` through the new per-retry scope, preserving the Moq-based assertions in `ResilientAuditLoggerTests` without rewriting them as integration tests.
- `AuditLogger` is now registered as its concrete scoped type in both `AddMillWorksAudit` and `UseEntityFramework`; `IAuditLogger` forwards to the same scoped `AuditLogger` instance. Lets `ResilientAuditLogger` resolve `AuditLogger` concretely from each retry scope without recursing through the `IAuditLogger` decorator.

### Breaking Changes
- `ResilientAuditLogger` constructor now takes an `IServiceScopeFactory` (inserted before the `ILogger<ResilientAuditLogger>` parameter). Consumers constructing `ResilientAuditLogger` manually outside `UseResilience` must pass one — typically `sp.GetRequiredService<IServiceScopeFactory>()`. Consumers relying on `UseResilience` (the decoration path) are unaffected; `ActivatorUtilities` fills it in from DI.

## [1.6.1] - 2026-04-23

### Fixed
- **Nested transaction in strict-mode tamper detection** — `TamperDetectionService.CreateIntegrityRecordAsync` and `CreateIntegrityRecordBatchAsync` now detect an outer transaction already active on the shared `DbContext` and join it instead of opening a nested `ExecuteInTransactionAsync`. In v1.6.0 the unconditional inner transaction was rejected by EF ("connection already in a transaction") whenever `AuditLogger.LogAsync` wrapped event+integrity in a single atomic transaction (`EnableTamperDetection = true, EnableBatchedIntegrityWrites = false`). The failed lambda stranded the already-added `AuditEventEntity` in the change tracker and `ResilientAuditLogger`'s retry hit an identity-map conflict on the same `EventId`, cascading through the retry budget. The fix checks `IAuditIntegrityRepository.CurrentTransaction` and binds `sp_getapplock` to the existing transaction when present; when no outer transaction exists (e.g. batched-integrity path, direct callers), the service opens its own as before. Added `AuditLoggerTamperNestedTransactionTests` (SQLite) as a regression canary.

## [1.6.0] - 2026-04-23

### Added
- **Fail-closed EF audit policy** (ProdHardening Phase 4) — `AuditFailureMode`, `AuditOptions.FailureMode`, `AuditIntegrityException`, `IAuditFailurePolicy`, and the default `RegulatedEntityFailurePolicy` let EF `SaveChanges` audit failures stay permissive by default or fail closed for regulated entities / all entities.
- **Request-audit overflow policy** (ProdHardening Phase 5) — `RequestAuditOverflowPolicy` and `AuditMiddlewareOptions.OverflowPolicy` add explicit `Throw`, `DropAndLog`, and `RouteToDeadLetter` modes for bounded request-audit queue saturation.
- **Request-audit DLQ and shutdown-drain coverage** (ProdHardening Phase 5) — `InProcessRequestAuditDispatcher` now accepts an optional `IAuditDeadLetterQueue`, routes configured overflow to DLQ, drains queued events on host stop, and exposes request-dispatcher diagnostics counters for enqueue timeout, DLQ routing, and shutdown drain.
- **SQL Server Testcontainers lane** (ProdHardening Phase 6) — added a dedicated `Integration.SqlServer` test lane using `Testcontainers.MsSql` and `Respawn`, plus the `SQL Integration` GitHub Actions workflow for SQL Server scenario coverage.

### Changed
- **Runtime EF schema selection** (ProdHardening Phase 3) — `EntityFrameworkOptions.Schema` moved into the EntityFramework package and now drives `AuditApplicationDbContext` through `HasDefaultSchema(...)`; entity-level hard-coded `Schema = "audit"` attributes were removed and `AuditModelCacheKeyFactory` keys compiled models by configured schema.
- **Audit interceptor failure handling** (ProdHardening Phase 4) — `AuditSaveChangesInterceptor` now consults `IAuditFailurePolicy`, increments `InterceptorAuditFailureCount`, and rethrows `AuditIntegrityException` when the configured failure mode requires fail-closed behavior.
- **Integrity append serialization** — `TamperDetectionService` now serializes hash-chain appends inside the write transaction with SQL Server `sp_getapplock` (`@LockOwner = 'Transaction'`, resource `audit:integrity:append`) instead of the general-purpose `IAuditDistributedLockService`. The prior distributed lock was either process-local (the in-memory default — ineffective across API replicas) or Redis-leased with a 5 s TTL that could expire mid-critical-section; both allowed concurrent writers to collide on `IX_AuditIntegrity_SequenceNumber`. The applock is bound to the transaction, so it auto-releases on commit / rollback / connection drop and never expires mid-write. Consumers on non-SQL-Server providers (SQLite test harness) are serialized by a process-local semaphore gated on `IAuditIntegrityRepository.SupportsCrossProcessAppendLock`. The retry loop remains as defense-in-depth but should essentially never fire after this change.
- **Integrity sequence assignment** (ProdHardening Phase 6) — `AuditIntegrityEntity.SequenceNumber` is now application-assigned inside the applock-serialized transaction instead of SQL Server identity-generated.
- `IAuditIntegrityRepository.GetNextSequenceNumberAsync` is no longer marked obsolete; explicit sequence assignment is safe when called under the integrity append lock.

### Fixed
- `TamperDetectionService.CreateIntegrityRecordBatchAsync` no longer relies on SQL Server preserving input order when assigning identity values during batched inserts. The SQL Server 10k tamper-chain test exposed that `MERGE ... OUTPUT` identity ordering can differ from writer input order, causing verifier order-by-`SequenceNumber` checks to fail. The service now assigns contiguous `SequenceNumber` values in writer order and caches both the previous hash and max sequence.

### Breaking Changes
- `AuditSaveChangesInterceptor` gained optional `AuditFailureMode` and `IAuditFailurePolicy` constructor parameters. Default behavior remains permissive for existing DI construction.
- `TamperDetectionService` construction no longer accepts an `IAuditDistributedLockService` parameter; the integrity-write path uses SQL Server `sp_getapplock` via `IAuditIntegrityRepository.AcquireAppendLockAsync` instead. The lock service interface is still registered and used by other callers (e.g. `DeadLetterQueueProcessor`). Consumers constructing `TamperDetectionService` manually must drop the lock-service argument.
- `IAuditIntegrityRepository` gained `SupportsCrossProcessAppendLock` and `AcquireAppendLockAsync`. Custom implementations must return `true` from the property on providers where the applock is a real cross-process lock (otherwise the caller takes a process-local semaphore).
- The greenfield EF migration baseline was regenerated as a single `Init` migration after changing `AuditIntegrityEntity.SequenceNumber` to application-assigned. Existing experimental databases created from earlier migrations should be dropped and recreated.
- Custom SQL Server schemas remain fresh-database-only: changing `EntityFrameworkOptions.Schema` does not migrate an existing `audit` schema deployment into another schema.

## [1.5.5] - 2026-04-23

### Fixed
- `IAuditDistributedLockService` now registered as **Singleton** (was Scoped). The in-memory implementation's backing dictionary was an instance field, so under the Scoped registration every DI scope got its own empty lock table and concurrent audit writers within one process could both acquire the same named resource instantly. This defeated the integrity-chain critical section in `TamperDetectionService` and produced a duplicate-key race on `AuditIntegrity.SequenceNumber` whenever DB latency was low enough (localhost Docker; masked by Azure SQL round-trip time). Fix: register as singleton; also moved `InMemoryDistributedLockService._locks` to a `static` field as defense-in-depth so the lock serializes process-wide regardless of how it's registered.
- Removed the process-static chain-head cache (`_cachedPreviousHash` / `_cachedMaxSequenceNumber` / `_previousHashCacheInitialized`) from `TamperDetectionService`. The cache was stale across multiple processes — another instance could advance the chain between lock acquisitions and the stale cache would drive a duplicate-key retry on the next write. Both `CreateIntegrityRecordAsync` and `CreateIntegrityRecordBatchAsync` now read the chain head from the database under the distributed lock on every iteration. Costs one extra DB roundtrip per integrity write; eliminates the cross-instance staleness window.
- Removed `TamperDetectionService.ResetPreviousHashCache` (test-only helper) and all test call sites — no longer needed once the cache is gone.
- `ConfigureMapster` no longer constructs a fresh `TypeAdapterConfig` and registers it via `AddSingleton`. Consumer pipelines register their Mapster configs against `TypeAdapterConfig.GlobalSettings` and expose `IMapper` from that instance; AuditCore's fresh-config registration won last-writer-wins on single-service DI resolution, silently dropping every consumer mapping not defined in AuditCore. Fix: apply `AuditMappingConfiguration` onto `TypeAdapterConfig.GlobalSettings` (the same instance every other library's `IRegister` targets) and register via `TryAddSingleton` so any consumer-owned `TypeAdapterConfig` registration wins. Structurally identical to the 1.5.4 `IConnectionMultiplexer` fix.

### Removed
- `SecurityOptions.RedisConnectionString` and the corresponding `SecurityOptionsValidator` rule that required it when `UseRedisLocking = true`. After 1.5.4 moved `IConnectionMultiplexer` ownership to the consumer, nothing in AuditCore read the options-level connection string anymore. The field became a dead hint that still triggered a validator failure if left unset.

### Changed
- README `UseSecurity` example and `docs/ACEDProductionConfiguration.md` reworked to show consumer-side `services.AddSingleton<IConnectionMultiplexer>(...)` registration instead of the removed `RedisConnectionString` option. The ACED sample configuration JSON no longer includes `"RedisConnectionString"`; the connection string now lives on the consumer side under whatever configuration key the app prefers (e.g. `ConnectionStrings:Redis`).

### Breaking Changes
- Consumers that set `security.RedisConnectionString = "..."` in a `UseSecurity(...)` callback or bound `Audit:RedisConnectionString` from configuration must remove those references. The Redis connection string now lives on the consumer's own `IConnectionMultiplexer` registration.
- `IAuditDistributedLockService` is now a singleton. Consumers that resolved it explicitly from a scope and relied on scoped lifetime semantics (e.g. disposing it per request) must adjust — the implementation doesn't hold per-request state, so singleton is safe for both the in-memory and Redis backings.

## [1.5.4] - 2026-04-23

### Fixed
- `UseSecurity` no longer registers `IConnectionMultiplexer` — that registration is now the consumer's responsibility when `SecurityOptions.UseRedisLocking = true`. The previous factory threw `InvalidOperationException("Redis locking is disabled.")` whenever it was resolved with `UseRedisLocking = false`, which crashed unrelated consumer components (token caches, rate limiters, token blacklists, SSO cache invalidation, login rate limiters) that depend on `IConnectionMultiplexer` directly — the AuditCore registration won last-writer-wins for single-service resolution whenever `AddMillWorksAudit(...)` ran after the consumer's own `services.AddSingleton<IConnectionMultiplexer>(...)`.
- `IAuditDistributedLockService` factory now resolves `IConnectionMultiplexer` optionally via `sp.GetService<>()`. When `UseRedisLocking = true` and no `IConnectionMultiplexer` is registered, it throws a clear `InvalidOperationException` naming the missing registration. When `UseRedisLocking = false`, it falls through to `InMemoryDistributedLockService` without touching `IConnectionMultiplexer` at all.

### Breaking Changes
- Consumers that previously relied on `UseSecurity` auto-registering `IConnectionMultiplexer` from `SecurityOptions.RedisConnectionString` must now register `IConnectionMultiplexer` themselves (e.g. `services.AddSingleton<IConnectionMultiplexer>(_ => ConnectionMultiplexer.Connect("..."))`) before calling `AddMillWorksAudit(...)`. Apps with `UseRedisLocking = false` are unaffected.

## [1.5.0] - 2026-04-17

### Added
- `IAuditEventRepository.StreamByDateAsync(predicate, ct)` — streams audit events matching a predicate in ascending `InsertedDate` order without buffering the full result set; backed by `DbSet.AsNoTracking().AsAsyncEnumerable()` for bulk-export / archival scenarios
- `IAuditIntegrityRepository.StreamByEventIdsAsync(eventIds, ct)` — streams integrity records for a list of event IDs in chunked `IN`-clause queries so the relational parameter limit is respected
- `CountingHashingStream` — write-side pass-through `Stream` that feeds bytes into `IncrementalHash` and tallies the count as they flow; used by the archival pipeline to hash compressed bytes while streaming to blob storage
- `HashingReadStream` — read-side counterpart that feeds bytes into `IncrementalHash` as they flow from blob storage through decompression and JSON parsing on the restore path

### Changed
- **Archival now streams** — `AuditArchivalService.ArchiveAuditEventsAsync` rewritten to pipe events from `StreamByDateAsync` through `Utf8JsonWriter` → `GZipStream` → `CountingHashingStream` → `System.IO.Pipelines.Pipe` → `BlobClient.UploadAsync`. Back-pressure at 4 MiB keeps the pipe buffer small; peak managed allocation is now independent of archive size. The perf test's memory guardrail tightened from `< 6× raw` to `< 1.5× raw` and passes. Event deletion after upload switched from `DeleteRangeAsync` on loaded entities to `ExecuteDeleteWhereAsync(e => ids.Contains(e.EventId))`, so the delete transaction no longer carries the payload
- **Restore now streams** — `AuditArchivalService.RestoreArchivedEventsAsync` rewritten to pipe blob bytes from `BlobClient.OpenReadAsync` through `HashingReadStream` → `GZipStream` → a hand-rolled `Utf8JsonReader` state machine that deserializes one event / integrity record at a time and persists them via `AddRangeAsync` in 500-record batches with `ClearChangeTrackerAsync` between batches, all inside one `ExecuteInTransactionAsync`. Hash verified incrementally on the compressed bytes; mismatch throws to roll back the transaction and mark the archive `Corrupted`. Previous shape held the full compressed bytes, decompressed bytes, UTF-8 string, and object graph in memory simultaneously (~4× decompressed size)
- Archive JSON restore now rejects malformed top-level payloads (null, array, scalar) explicitly rather than silently restoring zero events
- `RowVersion` on `AuditAggregateRoot` is now registered as an EF concurrency token so `Repository<T>.ExecuteOptimisticUpdateAsync`'s retry path is actually exercised under real provider semantics (Phase 1)
- `IntegrityReconciliationService` now acquires a distributed lease before scanning stale pending work, so multi-instance deployments can't reconcile the same rows in parallel (Phase 1)
- Background services inject timing providers, validate required scoped dependencies in `StartAsync`, and log cycle timing explicitly — replacing the hard-coded startup delays and placeholder tests (Phase 2)
- `DeadLetterQueueProcessor` acquires a distributed reprocessing lock before draining failed events, eliminating duplicate-replay races across instances (Phase 2)
- `IntegrityHealthCheck` propagates cancellation as a first-class path and returns sanitized unhealthy results instead of raw exception objects that leaked connection detail through health endpoints (Phase 3)
- `AuditContextMiddleware` validates incoming correlation IDs, warns on malformed values, and falls back to a guaranteed non-empty trace identifier when the header is empty or injected (Phase 3)

### Fixed
- `SensitiveContentSanitizer` now matches `values\s*\(…\)` alongside `key value is\s*\(…\)` in SQL error strings; previously the regex missed the `Cannot insert values ('…')` shape and let PHI through (Phase 4)
- `SensitiveContentSanitizer` now detects hyphen-free SSNs (`123456789`), US + international phone numbers, and Luhn-valid credit card prefixes — closing PHI/PII coverage gaps called out in the Phase 4 plan (Phase 4)
- `SensitiveContentSanitizer` truncation now stays within the caller-specified `maxLength`; previously the `"...[truncated]"` suffix caused up to 14 bytes of overflow past the documented cap (Phase 4)
- Pin `Azure.Identity` to 1.21.0 to resolve the `Azure.Core` 1.53 / `Azure.Identity` 1.14.x `DefaultAzureCredential` ambiguous-reference compile error that otherwise blocks the solution build (Phase 5)

### Breaking Changes
- `IAuditEventRepository` and `IAuditIntegrityRepository` gain new abstract methods (`StreamByDateAsync`, `StreamByEventIdsAsync`). Consumers who implement these interfaces directly (rather than depending on the shipped `Repository<T>` via DI) must add the new methods. Apps that wire up repositories through `UseEntityFramework(...)` are unaffected.
- Restore now rejects a top-level `null` / array / scalar JSON archive as a failure instead of silently restoring zero events. Archives written by 1.4.x are valid objects and restore unchanged; only hand-crafted or corrupted payloads are affected.

## [1.4.2] - 2026-04-12

### Fixed
- `UseRequestAuditDispatcher<TDispatcher>()` now registers custom dispatchers as `Scoped` instead of `Singleton`
- Consumer integrations that inject scoped job infrastructure such as `IBackgroundJobClient` no longer fail DI validation at application startup

## [1.4.1] - 2026-04-12

### Fixed
- `UseRequestAuditDispatcher<TDispatcher>()` now removes the default in-process request-audit worker registrations when a consuming app supplies its own dispatcher
- Consumer-owned dispatcher scenarios (for example, bridging to `MillWorks.BackgroundJobs`) no longer keep the default in-process hosted worker running unnecessarily

## [1.4.0] - 2026-04-12

### Added
- `AuditMiddlewareOptions` for request-audit middleware behavior:
  - `ExcludedReadPaths`
  - `AuditWritesOnly`
  - `QueueCapacity`
  - `EnqueueTimeout`
  - `DrainTimeout`
- `IRequestAuditDispatcher` as the public extension point for deferred HTTP request-audit dispatch
- `IRequestAuditProcessor` as the public processing contract for consumer-owned background job systems
- `InProcessRequestAuditDispatcher` as the default bounded in-memory queue + hosted worker implementation
- `RequestAuditProcessor` as the default scoped persistence handler for deferred request audits
- `MillWorksAuditBuilder.UseMiddleware(...)` to configure request-audit middleware options
- `MillWorksAuditBuilder.UseRequestAuditDispatcher<TDispatcher>()` to let consuming apps replace the default in-process dispatcher with their own job bridge

### Changed
- `AuditContextMiddleware` no longer persists HTTP request audit events inline via request-scope `ICustomAuditScope.DisposeAsync()`
- Request-level HTTP audit events are now dispatched off the request thread as completed `AuditEvent` instances
- The default request-audit path now uses a hosted worker that creates a fresh DI scope per deferred event before resolving scoped services such as `IAuditLogger`
- README and incident documentation updated to describe deferred request auditing and consumer-owned dispatcher integration

### Fixed
- Eliminated the request teardown coupling that could block HTTP responses on best-effort request-audit persistence
- Replaced the earlier hard-coded guidance for fire-and-forget scope disposal with a scoped-safe deferred processing model
- Preserved a clean consumer extension point for external job systems such as `MillWorks.BackgroundJobs` without taking a hard dependency on them

## [1.3.1] - 2026-04-02

### Added
- 176 new unit tests covering previously untested code paths (1,621 → 1,797 total; 4 skipped)
  - TamperDetectionService: digital signature create/verify round-trips, RSA key loading errors, constructor validation, `LogTamperAlertAsync` structure, cancellation propagation (17 tests)
  - AuditArchivalService: compression/decompression round-trips, hash verification in restore and validate paths, blob upload/download failures, corrupted GZip handling, deserialization failure, audit event emission failure (13 tests)
  - FieldEncryptionService: `ReEncryptFieldAsync` error paths, key provider failures during decrypt, invalid Base64/JSON payloads, sync `CryptographicException` handling, field name edge cases (18 tests)
  - PciDssValidator: all 12 requirement branches (pass and fail), keyword-specific filters, `GenerateRecommendations` high/medium severity sections (46 tests)
  - Iso27001Validator: all 7 validation rules (pass and fail), `GenerateRecommendations` all severity sections (24 tests)
  - HipaaValidator: false paths for activity review, automatic logoff, login monitoring, authorization tracking; emergency access keywords; `GenerateRecommendations` high/medium/low sections (25 tests)
  - StigValidator: 3-4 category severity ternary, `BuildMissingCategoryRecommendations` helper, `GenerateRecommendations` low severity section (6 tests)
  - DuplicateKeyDetector: all 3 database provider branches (SQL Server, SQLite, PostgreSQL) plus default path (9 tests)
  - FieldKeyDerivation: determinism, uniqueness per field/version, output size for both overloads (9 tests)
  - AuditQueryServiceWithMetaTracking: all 6 query methods with delegation and count verification (9 tests)
- Un-skipped 2 flaky DLQ statistics tests that now pass reliably (skipped count 6 → 4)

### Fixed
- `AuditIntegrityDto.Id` had `[JsonPropertyName("event_id")]` colliding with `EventId` — changed to `[JsonPropertyName("id")]`. This caused `JsonSerializer.Deserialize<AuditArchive>` to throw on .NET 10 during archive restore. The `Id` property is unused in the codebase.

### Changed
- Adjusted line coverage (excluding migrations) from 86.5% to ~90%+; Services assembly from 86.7% to 91.1% line / 79.9% to 84.0% branch

## [1.3.0] - 2026-04-01

### Added
- `SensitiveContentSanitizer` — internal utility that scrubs known sensitive patterns (connection strings, bearer tokens, emails, SSNs, SQL key values) from free-text fields via regex; used by `DefaultAuditFieldRedactor` and `ExceptionDiagnosticHelper`
- `IAuditFieldRedactor.RedactPropertyNames()` — default interface method that filters changed property names against a sensitive-name denylist (healthcare/PHI, auth/secrets, financial/PII, FERPA)
- `IAuditFieldRedactor.RedactKeyValues()` — default interface method that redacts string-typed entity key values (natural keys) while preserving numeric and GUID surrogate keys
- `InterceptorRedactionBoundaryTests` — integration test verifying that fields marked sensitive via `[SensitiveData]`/`[EncryptedField]` attributes are not in `DefaultAuditFieldRedactor.SafeFields`
- In-memory index for file-based DLQ — `ConcurrentDictionary` built lazily on first access; statistics, lookups, and capacity checks are now O(1) instead of O(n) directory scans

### Changed
- `ErrorMessage` removed from `DefaultAuditFieldRedactor.SafeFields` — now routed through `SensitiveContentSanitizer` instead of passing through unredacted; safe diagnostic content (e.g., "Timeout expired") is preserved
- `AuditEventRedactionHelper.RedactEvent` now redacts `ChangedProperties` (via `RedactPropertyNames`), `KeyValues` (via `RedactKeyValues`), and `SystemFields` (via `RedactFields`)
- `ExceptionDiagnosticHelper.GetTruncatedMessage` now sanitizes sensitive patterns before truncation
- `IntegrityWriteBatcher` drain loop replaced `Task.Delay(1)` polling with `Channel.Reader.WaitToReadAsync` — zero-polling, event-driven batching
- File DLQ read operations no longer hold `SemaphoreSlim` — reads use `ConcurrentDictionary` index; only writes acquire the lock
- `AuditSaveChangesInterceptor.MaskOrRedact` XML documentation updated to reference the interceptor/redactor boundary

### Breaking Changes
- `ResilienceOptions.ProcessedRetention` default changed from 7 days to 24 hours to minimize sensitive payload retention. Set `ProcessedRetention = TimeSpan.FromDays(7)` to restore previous behavior.
- `ErrorMessage` field values are now sanitized (not passed through) by `DefaultAuditFieldRedactor`. Audit consumers that relied on raw error messages in the audit store will see `[SANITIZED]` replacing connection strings, tokens, and other sensitive patterns.

## [1.2.0] - 2026-04-01

### Added
- `ArchiveCreationBackgroundService` — scheduled archive creation driven by `ArchivalOptions.RetentionDays` and `ArchivalOptions.ArchivalIntervalHours`; registered alongside verification when `EnableBackgroundArchival` is true
- JSON and CSV export formats in `GenerateAuditReportAsync`; unsupported formats now throw `NotSupportedException` instead of silently returning placeholder text
- Integrity-chain fields on `AuditIntegrityDto`: `EventHash`, `PreviousEventHash`, `HmacSignature`, `Checksum`, `AlgorithmVersion`, `DigitalSignature`, `TrustedTimestamp`, `SequenceNumber`, `Parameters`

### Changed
- `UseSecurity()` now registers `IAuditDistributedLockService` — `RedisDistributedLockService` when Redis is configured, `InMemoryDistributedLockService` otherwise; `TamperDetectionService` no longer silently falls back to `NullDistributedLockService`
- Archive restore (`RestoreArchivedEventsAsync`) now maps all integrity-chain fields via Mapster instead of only `EventId`, preserving hash chain, HMAC, checksum, and digital signature data through archive/restore cycles
- `ArchiveVerificationBackgroundService` now reads scheduling config from injected `ArchivalOptions` instead of ad-hoc `IConfiguration` keys
- `GenerateAuditReportAsync` default format changed from `"pdf"` to `"json"`

### Breaking Changes
- Default `IAuditFieldRedactor` is now `DefaultAuditFieldRedactor` (safe-by-default: masks all non-structural fields). Previously `PassThroughAuditFieldRedactor` which performed no redaction. Consumers who need unredacted audit storage must either register a custom `IAuditFieldRedactor` or set `AllowPassThroughRedactor = true`.
- `PassThroughAuditFieldRedactor` is now rejected in **all** environments (not just Production) unless `AllowPassThroughRedactor = true`. Previously, non-Production environments allowed it silently.

### Fixed
- CSV export guards against formula injection (cells starting with `=`, `+`, `-`, `@`)
- README: replaced "IRB" with "NIST" in the compliance list to match implemented standards
- README: clarified that encrypted fields are redacted in audit snapshots (not stored encrypted)
- README: changed "full-text search" to "multi-field text search"
- README: clarified that background archival now includes both creation and verification
- README: noted JSON/CSV export support in query and reporting section

## [1.1.0] - 2026-03-31

### Added
- `AuditEventRedactionHelper` — shared helper that applies `IAuditFieldRedactor` to `AuditEvent` before DLQ/emergency storage, closing the failure-path redaction bypass (F2/F8)
- `ExceptionDiagnosticHelper` — replaces raw stack trace persistence with truncated message + exception type; full traces gated behind `ResilienceOptions.IncludeStackTraces` (default: off) (F3)
- `ResilienceOptions.ProcessedRetention` — configurable retention period for processed DLQ artifacts (default: 7 days)
- `ResilienceOptions.FileBasedMaxQueueSize` — maximum event count for file DLQ with warning on overflow (default: 1000); documents file DLQ as explicitly small-volume
- Startup validation for file DLQ: write probe verifies directory is writable at construction time, fails fast instead of silently (F10)
- Startup validation for Redis DLQ: logs error if `IConnectionMultiplexer` is not connected at construction time (F10)
- Diagnostic logging in `AuditSearchService.GetFieldValue<T>()`, `AuditComplianceService.AnonymizeJsonData()`, and `AuditSaveChangesInterceptor.BuildFerpaAdditionalData()` — bare `catch` blocks now log warnings instead of silently swallowing exceptions (F9)
- Redis DLQ replay: `ReprocessEventAsync` now calls `IAuditLogger.LogAsync()` via `IServiceScopeFactory` and only marks processed after replay succeeds (F4)
- `InternalsVisibleTo` from Services project to Tests project for `TamperDetectionService.ResetPreviousHashCache()` test isolation

### Changed
- **DLQ redaction** — both file and Redis DLQ implementations now apply `IAuditFieldRedactor` to `AuditEvent` before storage, ensuring failure-path data is redacted consistently with the success path (F2)
- **Synthetic event redaction** — `ResilientAuditLogger` operation failure handlers redact `metadata`, `result`, and `ex.Message` before DLQ storage (F8)
- **Tamper detection performance** — `TamperDetectionService` caches the previous event hash in a static field, eliminating the `GetLatestBySequenceAsync` DB query from the critical section in steady state; only the first call or a duplicate-key retry reads from the database (F5, Step 10)
- **Redis DLQ storage model** — restructured from full JSON payloads as sorted set members (O(n) scans) to a hash+index model: sorted set stores event IDs as time-ordered index, hash stores payloads by ID; `GetEventByIdAsync` and `RemoveEventByIdAsync` are now O(1), batch retrieval uses single `HMGET` round-trip (F6, Step 11)
- **File DLQ indexing** — simplified filename convention from `dlq_{id}_{timestamp}.json` to `dlq_{id}.json`; `GetFilePathForEvent` and `SaveDeadLetterEventAsync` construct paths directly instead of scanning directories; `ReadFailedEventsInternalAsync` sorts then slices before reading files (F6, Step 12)
- `DeadLetterAuditEvent.ExceptionStackTrace` is now null by default instead of containing the full stack trace

### Fixed
- Redis DLQ `ReprocessEventAsync` previously marked events as processed and removed them without replaying through `IAuditLogger` — reprocessing now actually replays the event (F4)
- Redis DLQ `UpdateDeadLetterEventAsync` previously did a remove+re-store (two O(n) scans) — now a single O(1) hash set

### Breaking Changes
- Redis DLQ storage format changed from sorted-set-member payloads to hash+index. Existing Redis DLQ data stored under the old model will not be readable. Drain the queue before upgrading or accept data loss for in-flight DLQ entries.
- File DLQ filename convention changed from `dlq_{id}_{timestamp}.json` to `dlq_{id}.json`. Existing files with the old naming pattern will still be found by `ReadFailedEventsInternalAsync` (glob is `dlq_*.json`) but `GetFilePathForEvent` will not locate them by ID. Reprocess or purge existing events before upgrading.

## [1.0.4] - 2026-03-23

### Added
- `IAuditFieldRedactor` interface for redacting PHI/PII/credentials before audit persistence, with `RedactFields()`, `RedactValue()`, and `RedactTarget()` methods
- `PassThroughAuditFieldRedactor` default no-op implementation registered automatically
- `LogBatchAsync()` on `IAuditLogger` for atomic batch audit logging with `BatchAuditResult` return type
- `DuplicateKeyDetector` for provider-agnostic duplicate key detection across SQL Server, SQLite, and PostgreSQL
- Batch integrity record creation (`CreateIntegrityRecordBatchAsync`) on `ITamperDetectionService`
- Generic `IRepository<T>` interface extensions for the repository layer

### Changed
- Tamper detection now pre-computes event hashes, HMAC signatures, checksums, and digital signatures **outside** the distributed lock, reducing lock hold time from ~5–20 ms to ~1–3 ms
- `ResilientAuditLogger` applies field redaction to emergency fallback files and no longer serializes full event objects (potential PHI) into structured log messages
- `AuditLogger` redacts `AuditTarget` before JsonData serialization to prevent entity snapshot PHI leaks
- `AuditLogger` propagates `OperationCanceledException` without logging it as an error
- `AuditLogger.SanitizeString` uses zero-allocation loop scan instead of LINQ `Any()` for control character detection
- `AuditEventFactory` caches `Environment.MachineName`, `UserDomainName`, and `Culture` as static fields; uses compiled expression delegates for entity ID extraction instead of per-event reflection
- `AuditSaveChangesInterceptor` static fields renamed to `_camelCase` convention
- Refactored `AuditArchivalService` and `AuditComplianceService` for clarity and reduced complexity
- Refactored `Repository<T>` with expanded generic interface methods

### Fixed
- Removed `MaxLength` constraint on `AuditEventEntity.JsonData` column that caused truncation of large audit payloads (EF migration `RemoveJsonDataMaxLength`)
- Fixed tamper detection retry logic to use `Random.Shared` instead of allocating a new `Random` per call

### Removed
- `ValidationSeverityExtensions` (unused)
- `AuditConfigurationSettings` (superseded by options pattern)
- `FIELD_ENCRYPTION_GUIDE.md` and `RefactorPlan.md` from source tree
- Unused `UserAuditProvider` property-mapping overrides

## [1.0.0] - 2026-03-15

### Added
- Automatic entity change auditing via EF Core SaveChanges interceptor
- Fluent configuration API with `AddMillWorksAudit()` builder pattern
- Tamper-evident audit trail with cryptographic hash chaining
- Field-level AES-256-GCM encryption with Azure Key Vault or file-based key storage
- Multi-standard compliance validation (GDPR, SOC2, HIPAA, ISO 27001, FERPA, PCI-DSS, STIG)
- FERPA consent verification with distributed cache support
- Dead letter queue with automatic retry for failed audit events
- Distributed locking via Redis for multi-instance deployments
- Audit event archival to Azure Blob Storage with integrity verification
- Custom audit providers per entity type with property-level masking
- Comprehensive query, search, and reporting services
- Security event tracking and alerting
- Background maintenance services for cleanup and archive verification
- SQLite-based integration test suite (1000+ tests)

[Unreleased]: https://github.com/jesserules/millworks.auditcore/compare/v1.9.3...HEAD
[1.9.3]: https://github.com/jesserules/millworks.auditcore/compare/v1.9.2...v1.9.3
[1.9.2]: https://github.com/jesserules/millworks.auditcore/compare/v1.9.1...v1.9.2
[1.9.1]: https://github.com/jesserules/millworks.auditcore/compare/v1.9.0...v1.9.1
[1.9.0]: https://github.com/jesserules/millworks.auditcore/compare/v1.8.12...v1.9.0
[1.8.12]: https://github.com/jesserules/millworks.auditcore/compare/v1.8.2...v1.8.12
[1.8.2]: https://github.com/jesserules/millworks.auditcore/compare/v1.8.0...v1.8.2
[1.8.0]: https://github.com/jesserules/millworks.auditcore/compare/v1.7.6...v1.8.0
[1.7.6]: https://github.com/jesserules/millworks.auditcore/compare/v1.7.5...v1.7.6
[1.7.5]: https://github.com/jesserules/millworks.auditcore/compare/v1.6.2...v1.7.5
[1.6.2]: https://github.com/jesserules/millworks.auditcore/compare/v1.6.1...v1.6.2
[1.6.1]: https://github.com/jesserules/millworks.auditcore/compare/v1.6.0...v1.6.1
[1.6.0]: https://github.com/jesserules/millworks.auditcore/compare/v1.5.5...v1.6.0
[1.5.5]: https://github.com/jesserules/millworks.auditcore/compare/v1.5.4...v1.5.5
[1.5.4]: https://github.com/jesserules/millworks.auditcore/compare/v1.5.0...v1.5.4
[1.5.0]: https://github.com/jesserules/millworks.auditcore/compare/v1.4.2...v1.5.0
[1.3.1]: https://github.com/jesserules/millworks.auditcore/compare/v1.3.0...v1.3.1
[1.3.0]: https://github.com/jesserules/millworks.auditcore/compare/v1.2.0...v1.3.0
[1.2.0]: https://github.com/jesserules/millworks.auditcore/compare/v1.1.0...v1.2.0
[1.1.0]: https://github.com/jesserules/millworks.auditcore/compare/v1.0.4...v1.1.0
[1.0.4]: https://github.com/jesserules/millworks.auditcore/compare/v1.0.0...v1.0.4
[1.0.0]: https://github.com/jesserules/millworks.auditcore/releases/tag/v1.0.0
