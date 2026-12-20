# Storage/Catalog boundary and S3 cutover

Accepted 2026-12-19; implemented on the storage refactor branch. "Catalog" means
the existing `Nephos.Library.Api`, not another service.

## Decisions

- Use **SeaweedFS as the Storage microservice**. Remove the custom Storage API,
  worker, filesystem chunk engine and its separate publication database.
- Catalog owns logical assets, permissions, upload state, blob references,
  retention holds, GC eligibility and publication. It depends on the small
  `Nephos.ObjectStorage` interface; provider SDK types do not enter its contracts.
- Storage never calls Catalog or receives library/resource-set/user-policy
  metadata. The object adapter has no dependency on other Nephos projects.
- Adoption must remove substantial executable code, not move the old engine
  behind an S3 wrapper. Native S3 multipart owns part persistence and assembly.
- Server-owned chunk sizing is negotiated and persisted per session. The
  default is 5 MiB, with client bounds and a smaller final part. Neither a retry
  nor a configuration change can change an existing session's offsets.
- The user explicitly permits a coordinated breaking development upgrade with
  no active users. Keep `/v1/uploads` and replace the fixed-size contract in place,
  without a v2 route or compatibility stack. This does not authorize deleting old
  volumes or silently importing data.

The [backend evaluation](storage-backend-evaluation.md) records the alternatives.

## Implemented responsibilities

| Component | Responsibility |
|---|---|
| Catalog API | User authorization, negotiated upload sessions, multipart coordination, gallery/sharing/trash, authorized object streams. |
| Catalog workers | Durable verification leases, full SHA-256/length checks, atomic publication, independent previews and face outbox delivery. |
| Object adapter | S3 bucket checks, native multipart, object/range reads, writes and idempotent deletion. No business models or callbacks. |
| SeaweedFS | Object bytes, multipart persistence, provider metadata and disk management. |
| Cleanup job | Domain cleanup hooks followed by Catalog reference release and fenced S3 GC. |

The direction is **client -> Catalog -> S3**. Current uploads are streamed through
Catalog, preserving live authorization and immutable part-retry semantics without
exposing bucket credentials. Presigned direct transfers are not needed for this
change and would require a separate revocation decision.

## Upload contract

`POST /v1/uploads` authorizes the destination and reserves quota. It returns the
authoritative session ID and `chunkSize`, selected from server policy and optional
client `maxChunkSize`. The server supports 5-64 MiB and at most 10,000 parts.
Clients persist that size before scheduling file-backed background transfers.

Parts are zero-based in the Nephos API and mapped to S3's one-based numbering by
the adapter. Checksums and ETags are persisted server-side; the iOS generic file
transport does not need an S3 SDK. First-seen part hashes are immutable, identical
retries are idempotent, and the full original is verified independently of ETags.

The worker can recover when S3 completed an object but its response or Catalog
commit was interrupted. Only after current ownership and exact bytes are verified
does a single Catalog transaction commit the asset, reference, upload readiness,
and gallery journal. There is no Storage-to-Library readiness callback or RabbitMQ
projection hop.

## Reference and deletion safety

Different users can reference one verified canonical object without sharing
permissions. An unknown user's hash cannot bypass uploading bytes. Approved
same-owner reuse remains a fast path.

Catalog retains original references through logical trash and independent
retention holds. GC commits a deletion fence before S3 calls. Reuploads use new
opaque object keys, so old delete retries cannot erase replacements. A reupload
does not prevent completing an already-fenced old object's deletion.
See [cleanup](cleanup.md) for lease and recovery behavior.

## Cutover

Use a fresh development deployment and update backend/iOS together. Historical
filesystem media, database rows and backup formats are not automatically
converted. Keep old volumes and use the matching old release to recover/export
them before an explicit import. Existing volumes are never reset by this change.

The new deployment removes Storage API/worker, RabbitMQ, broker initialization
and active storage-database provisioning. Historical applied SQL migrations remain
as history; new Catalog state uses append-only migrations.

Format-3 backups cover PostgreSQL and SeaweedFS data/metadata, or verified online
S3 exports. Cold restoration preserves pending multipart sessions; online
restoration makes interrupted uploads explicitly retryable. Both preserve
optional Faces data when active. See [operations](operations.md).

## Regression gates

- Native S3: checksummed out-of-order parts, repeated parts, exact completion,
  range/HEAD reads, provider restart and explicit failures.
- Catalog: low-privilege persistence, frozen negotiation, quota/cancellation,
  cross-owner isolation/deduplication, holds, last-reference GC and reupload races.
- iOS: persistence before enqueue, exact negotiated offsets, rejection of a
  changed session size, process recreation, generic file transport and Live Photos.
- Integration: real authenticated HTTP, resource sets, sharing/revocation,
  thumbnails, traces/metrics and isolated cold/online restores.
- Boundaries: no application-service dependency in the object adapter and no
  retired Storage authorization/readiness endpoints.

Local implementation qualification covers these gates. Required CI remains
model-free; full face-model benchmarking is unrelated to this storage change.
