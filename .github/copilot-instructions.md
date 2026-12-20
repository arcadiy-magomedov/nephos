# Nephos repository instructions

## Scope and simplicity

- Nephos is a self-hosted intranet system accessed over Tailscale. Do not assume
  public-internet exposure or introduce public-SaaS, multi-host HA, service-mesh,
  or Kubernetes requirements without an explicit request. Preserve HTTPS, known
  users, ownership checks, and private administration.
- Keep independently deployable microservices, but justify each process and
  dependency against the home-server use case. Prefer established maintained
  components and small adapters over building infrastructure from scratch.

## Architectural invariants

1. **Catalog owns domain policy.** "Catalog" means the existing
   `Nephos.Library.Api`, not a new service or a required rename. It owns logical
   assets, libraries, membership, sharing, capture metadata, resource sets,
   logical trash, upload sessions, object references/holds, GC eligibility, and
   the decision that an asset is published/ready.
2. **Storage must know nothing about Catalog.** Its contracts and runtime state
   are the object store's S3 operations. Use the maintained S3 service directly,
   not a custom Storage API/worker or a second generic coordinator. Do not add
   catalog/library/album/resource-set IDs, user membership
   rules, capture dates, or catalog-shaped events to Storage. Opaque request and
   caller identifiers are allowed; Storage must not interpret domain meaning.
3. **Commands go from domains to Storage, never back.** Storage must not call
   Catalog for authorization, upload readiness, health, or reconciliation.
   Keep `Nephos.ObjectStorage` a small, domain-free adapter with no references to
   other Nephos projects. Do not hide a callback behind a repository or helper.
4. **Each service owns its data.** No runtime cross-service SQL, foreign-table
   access, shared domain tables, or imports of another service's implementation.
   Keep shared transport contracts generic; do not turn `ServiceDefaults` into a
   container for business models. Repository interfaces alone do not establish
   database portability.
5. **Authorization precedes storage work.** Catalog authorizes a domain
   operation and coordinates a bounded upload session. S3 validates service
   credentials, not catalog membership. Current clients transfer through Catalog;
   direct presigned uploads are an optional future protocol, not a requirement.
   Define expiry, cancellation, and publication rechecks explicitly; do not
   silently weaken existing revocation behavior. Tailscale access is not an
   asset-access grant.
6. **Physical storage is not logical ownership.** A hash, object key, or
   successful upload never grants access to another user's media. Preserve
   authorized reuse, independent references, retention holds, and GC fences.
   Only Catalog decides to release a logical asset or request S3 object deletion,
   after checking all references, holds, processing leases, and GC fences.
7. **Storage is file-type agnostic.** Domain workers own previews, decoding,
   face analysis, and supported-media policy. Store derivatives as ordinary
   objects. Keep provider SDKs and local filesystem paths behind Storage's
   adapter; Catalog depends on the adapter's interface, never filesystem paths
   or vendor types. Codec workers may use bounded, private temporary files.
8. **Adoption must remove code.** Replace, do not wrap and retain, the bespoke
   server chunk/filesystem engine. Measure net executable-code reduction rather
   than counting moved files or deleted tests. "S3-compatible" is
   not proof of checksum, retry, consistency, or retention behavior. Do not
   equate an ETag with a whole-file SHA-256 or provider lifecycle with Nephos GC.
9. **The server owns chunk sizing.** Negotiate the size at session creation,
   respecting client bounds; persist it on both sides before scheduling transfers.
   Clients have no default part size. Do not change offsets/part boundaries during
   retries, restarts, or server configuration changes. A new session may differ.
10. **Failures are part of the contract.** Cross-service work needs idempotent
   commands, durable local state/outboxes, bounded retries, and reconciliation.
   Do not hold database transactions open across network calls, pretend there is
   a distributed transaction, or report stored bytes as a published asset.

## Working on this repository

- Existing violations are migration work, not patterns to copy. Follow
  [the decoupling plan](../specs/storage-catalog-decoupling.md); do not remove
  data before its migration gates are met. This development-only migration has
  explicit approval to replace the fixed-size upload contract in place under
  `/v1/uploads` and retire the legacy Storage service. Do not add a v2 route or
  compatibility stack for this development cutover; do not delete existing volumes. The
  [backend evaluation](../specs/storage-backend-evaluation.md) records selection.
- Keep specifications and plans under `specs/`. Keep current implementation
  descriptions distinct from proposed architecture and update conflicting
  requirements when a decision changes.
- Preserve [versioned API contracts](../specs/005-api-compatibility.md), resumable
  uploads, native background transfers, and user corrections. Append migrations;
  never rewrite applied migrations or discard originals to simplify a refactor.
- Follow [development checks](../specs/development.md), existing lint presets,
  repository interfaces, and focused regression tests. Add architectural
  boundary tests when implementing the decoupling; instructions alone are not
  enforcement. Required ML tests use fixtures, not downloaded model weights.
- Preserve unrelated worktree changes. No deployment, bulk migration, production
  cleanup, or destructive reset is implied by a documentation/planning task.
