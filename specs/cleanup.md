# Deleted resource cleanup

Catalog owns logical references, retention holds, and deletion eligibility.
SeaweedFS is a generic S3 service: it does not know assets, users, libraries,
resource sets, or the reason an object is retained.

`Nephos.Cleanup` is a scheduled orchestrator without database credentials or media
mounts. Compose runs it immediately and every 24 hours by default:

```sh
docker compose stop cleanup
docker compose run --rm --no-deps cleanup Nephos.Cleanup.dll --once
```

Use either the daemon or a host scheduler, not both. `--once` exits nonzero on
failure. Required settings are `Services__Library` and `Services__Key`. Keep
`Services__Faces` configured while Faces data exists, even if new analysis is
disabled. Other domain hooks use `Cleanup__AssetHooks`. The retired Storage
service has no endpoint or configuration dependency.

## Logical deletion and release

Owner deletion hides the whole resource immediately and starts a 30-day recovery
period; it does not delete S3 bytes. Restore preserves asset IDs and annotations.

Internal calls use `X-Nephos-Service-Key`:

- Catalog `POST /internal/v1/cleanup/claim`: atomically claims an expired asset,
  returning `{assetId,subject,leaseId}` or 204. The 10-minute lease is recoverable.
  Once claimed, restore is denied even if downstream cleanup must retry.
- Optional Faces/domain hooks remove annotations idempotently.
- Catalog `POST /internal/v1/cleanup/{assetId}/complete`: verifies the lease,
  sets `purged_at`, and clears that asset's blob reference. A stale lease returns
  409. Hooks must succeed before the reference is released.
- Catalog `POST /internal/v1/cleanup/gc`: removes up to 100 eligible canonical or
  abandoned objects. It runs even if there are no new logical cleanup claims.
- Catalog history compaction remains independently bounded by retained snapshots.

Resource-set constituents release their own references. Other owners' assets
and the 30-day renewable retention holds continue to protect the same original.

## Object deletion and crash recovery

`PostgresBlobRepository` claims a canonical blob only when no asset references,
unexpired retention holds, or active preview-processing lease remain. It commits
`deleting=true` under a row lock before making any S3 calls. New publication
cannot attach that deleting row. GC then deletes its original/preview objects
and removes the blob row; a failure leaves the durable fence for retry.

An in-progress reupload has a different immutable S3 object key. It must not
block deletion of an already-fenced old object with the same hash. Once that
deletion finishes, publication can establish a new canonical object. Object keys
are never reused across attempts/generations, so a delayed delete cannot erase
the replacement.

Verified duplicates and failed/retried attempts have durable orphan-cleanup
records. Only keys with no canonical or active-upload reference are collected.
Abandoned native multipart uploads are reconciled separately; a hash alone never
authorizes reuse or reference release.

S3 deletion removes object access; actual disk reclamation is managed by the
provider's compaction. Rebuildable previews are not original-data backups.
No runtime cleanup component reads or writes another service's database.

## Verification

```sh
python3.12 tests/run_backend_integration.py
```

This uses fresh databases and S3, including least-privilege Catalog tests for
cross-owner deduplication, holds, last-reference release, and reupload racing with
a deletion fence. The real Compose smoke tests also exercise cold/online restores
and provider outages. Never point destructive fixture tests at a live deployment.
