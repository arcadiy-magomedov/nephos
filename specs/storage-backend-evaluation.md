# Open-source object storage evaluation

Status: SeaweedFS selected and integrated after local qualification, 2026-12-20.
It is pinned to 4.58 by image digest. The comparison below records the original
selection evidence; it is not a comparative throughput or RAM benchmark.

## Goal

Use an existing object store where it removes bespoke storage machinery without
losing Nephos's upload, ownership, deduplication, and retention guarantees.
The deployment baseline is one home server with existing storage, accessed over
Tailscale. S3 is an API here, not a requirement to use Amazon or a public endpoint.
See the [decoupling plan](storage-catalog-decoupling.md) for service ownership.

## Candidates

These are upstream-documented capabilities, not Nephos qualification results.

| Candidate | Fit | Caveats and recommendation |
|---|---|---|
| **SeaweedFS** (Apache-2.0) | Maintained, broad documented S3 API; current `weed mini` documentation explicitly supports single-node production. One process can host its master, volume server, filer, and S3 gateway. | More internal components than the single process suggests; preserve filer metadata as well as volume data. Configure storage growth and disable unused listeners/features. **First qualification candidate for the current one-host setup.** |
| **Garage** (AGPLv3) | Self-contained Rust binary aimed at modest self-hosted deployments; documented multipart uploads, presigned URLs, and block-level deduplication. | Its single-node quick start warns against production use without redundancy. The compatibility page documents missing bucket versioning and ACL/policy features. **Second candidate**, especially if a small footprint or later multi-site replication matters; explicitly accept the one-node durability limitation rather than claiming replication on one host. |
| **RustFS** (Apache-2.0) | Active Rust implementation with standalone single-node mode and documented multipart, presigned requests, range reads, and versioning. Upstream's latest stable release at review was 1.1.0. | Shorter stable-release history; the compatibility matrix lists unsupported/partial behaviors. A single-node/single-drive deployment cannot expand in place into a multi-drive pool. **Alternative candidate**, not a memory-efficiency winner merely because it uses Rust. |
| **MinIO community** (AGPLv3) | Historically a common self-hosted S3 choice. | The upstream repository is archived and its README explicitly says it is no longer maintained. **Do not start a new deployment on that basis.** Evaluate AIStor's separate license/support terms separately; a free tier is not evidence of an open-source replacement. |
| **Ceph RGW** | Established S3 gateway backed by a full storage cluster. | Monitors, OSDs, placement/recovery, and gateway operations are disproportionate for this one-host goal. **Not shortlisted unless a real storage-cluster requirement emerges.** |
| **Existing volume adapter** | No extra storage daemon or data-format migration. | Useful control/fallback for comparison, but Nephos keeps owning chunk durability, assembly, recovery, and filesystem mechanics. Decouple it regardless of the eventual provider choice. |

Garage's physical block deduplication is a useful optimization, but it is not an
S3-wide guarantee and does not implement Nephos's ownership or reference model.
Do not assume other backends deduplicate distinct keys containing identical bytes.
Likewise, replication, a RAID mirror, and object versioning are not independent
backups. Do not run multiple replicas on the same disk and call them independent.

## How much custom Storage should remain?

| Approach | What it removes | What Nephos still owns |
|---|---|---|
| Catalog calls S3 directly | The custom Storage service and its HTTP hop | Catalog must own upload orchestration, object mapping, checksums, references/holds, and GC. Simple if it remains the only domain; future domains need an explicit shared reference owner or isolated objects. |
| **Thin generic Storage coordinator over S3** | Custom disk/chunk engine for new native multipart transfers | Only generic session orchestration, verified blob identity, independent references, holds, safe GC, and storage completion facts. Catalog alone owns media policy. |
| Swap files for S3 underneath the current service | Some persistence mechanics | Existing catalog coupling and much duplicate upload machinery remain. **Insufficient as the architectural fix.** |

**Selected: Catalog calls S3 through a small adapter.** The user explicitly chose
to remove the custom Storage API/worker and put logical references and upload state
in Catalog. Do not retain a separate generic coordinator. This replaces native
filesystem/multipart machinery and eliminates cross-database publication recovery.

S3 handles object operations, not user sharing, logical trash, media publication,
or exactly-once cross-service workflows. Replacing the storage engine alone does
not remove those responsibilities.

## Compatibility issues that determine the design

1. **Part size and numbering.** Current Nephos v1 uses fixed 4 MiB chunks and
   zero-based indices. Portable S3 multipart uses one-based part numbers and a
   5 MiB minimum except for the last part. The iOS client rejects a different
   v1 chunk size (`UploadChunk.swift`, `UploadResourceStatus.swift`).
   The accepted contract negotiates server-selected parts, defaulting to 5 MiB.
   `/v1/uploads` is retained with an explicitly approved breaking development
   upgrade; no compatibility engine remains. Never reinterpret an existing session's parts.
2. **Immutable retries.** S3 permits replacing an uploaded part at the same
   number. Catalog preserves immutable part hashes and forwards bytes into native
   S3 multipart. The iOS client needs no S3 SDK or presigned credentials.
3. **Verification and deduplication.** An ETag or multipart composite checksum is
   not the expected whole-file SHA-256. Use a tested provider-verified full-file
   checksum or stream and hash the completed object. Client-supplied metadata is
   not verification. Upload to session-private staging, then promote verified
   content to a canonical reference. Catalog adopts the verified opaque object key
   without copying the file to a hash-named key. Only authorized existing references
   may enable a shortcut; never expose a global hash-existence oracle.
4. **Promotion and capacity.** Completing multipart does not atomically commit
   the Nephos database or create a catalog asset. Persist recovery state around
   complete/verify/commit. Adopting the existing immutable key avoids promotion
   copies; concurrent duplicate uploads remain temporary until GC. Qualify the current 8 GiB
   file limit, not only tiny PUTs. Keep a committed reference until an explicit
   release, even if a worker is unavailable. No broker participates in publication.
5. **Optional future direct transfers.** Presign for the actual HTTPS origin the phone
   reaches over Tailscale, not Docker DNS. Preserve signed host/path/query/headers
   through the proxy. Keep the existing same-origin client restriction unless a
   versioned, narrowly validated endpoint contract changes it. Never give bucket
   credentials to the phone or log signed URLs. Expiry/renewal must work with
   background URLSession, process restart, and already queued requests.
6. **Revocation.** A presigned request would be usable until its expiry or an effective
   provider-side cancellation; it is not a live membership check. Catalog
   authorizes issuance/renewal and rechecks before publication. State the allowed
   revocation window explicitly before adding that optimization. Current
   transfers stay behind Catalog's live authentication/authorization checks.
7. **Consistency and deletion.** Test HEAD/range GET immediately after complete,
   concurrent deduplication, and delete-versus-new-reference races under the
   selected provider configuration. Do not use bucket age-based expiration to
   delete committed originals: it cannot know about Nephos references or holds.
   Scope incomplete-upload cleanup to reconciled sessions; distinguish provider
   versioning/Object Lock from logical trash and application retention.
8. **Operations.** Use provider-supported backups or a verified object export
   alongside Nephos metadata. The current `scripts/backup.py` archives the media
   volume's blob paths and cannot simply be pointed at an object-store data
   directory. Account for provider metadata, versions if enabled, restores,
   upgrades, physical space reclamation, and checksum verification.

The current `IVolumeStore` returns filesystem paths and mixes preview generation
with persistence. It is not an S3-ready abstraction. Replace it with streaming
object/range and multipart operations; temporary codec files belong inside the
media-worker boundary, not in domain contracts.

## Bounded qualification before choosing a backend

SeaweedFS passed the implemented disposable S3 and Catalog contract tests and
real Compose upload/restore acceptance. Garage and RustFS remain documented
alternatives, not tested or shipped backends.
No live media, production volumes, or broad cleanup commands belong in this test.

| Gate | Required evidence |
|---|---|
| Upload correctness | Small objects, out-of-order parts, identical/conflicting retries, restart/resume, expiry, abort races, completion retries, paginated part listings, and exact final SHA-256. |
| Serving | Range/HEAD, conditional reads, large videos, verified read-after-complete, and actual signed requests through the planned Tailscale-facing HTTPS route. |
| Nephos lifecycle | Two users sharing physical bytes without implicit access, rejected publication, duplicate/delayed events, holds, reference release, and GC racing with new uploads. |
| Native compatibility | Negotiated-part persistence and background transfer recovery under `/v1/uploads`; no fixed-size compatibility stack. |
| Recovery | Failures around provider completion and database commit; provider restart, disk-full behavior, safe upgrade, and restoration of originals plus metadata. |
| Resources | Whole-stack idle/peak memory, bounded concurrent uploads, CPU, HDD throughput, temporary disk usage, and eventual reclaimed space on comparable hardware. |

Record versions/configuration and measured results before selection. Do not
promise RAM savings from language choice or quote vendor benchmarks as Nephos
measurements. A new object-store daemon can increase idle RAM even while reducing
custom code.

## Primary sources

Checked on 2026-12-19; recheck versions and maintenance status before deployment.

- [SeaweedFS README, deployment modes, and license](https://github.com/seaweedfs/seaweedfs)
- [SeaweedFS S3 implementation](https://github.com/seaweedfs/seaweedfs/wiki/Amazon-S3-API)
- [Garage goals](https://garagehq.deuxfleurs.fr/documentation/design/goals/),
  [features](https://garagehq.deuxfleurs.fr/documentation/reference-manual/features/),
  [single-node warning](https://garagehq.deuxfleurs.fr/documentation/quick-start/),
  [S3 compatibility](https://garagehq.deuxfleurs.fr/documentation/reference-manual/s3-compatibility/),
  and [license](https://git.deuxfleurs.fr/Deuxfleurs/garage/src/branch/main-v2/LICENSE)
- [RustFS deployment constraints and license](https://github.com/rustfs/rustfs),
  [1.1.0 release](https://github.com/rustfs/rustfs/releases/tag/1.1.0),
  and [compatibility matrix](https://github.com/rustfs/rustfs/blob/main/docs/architecture/s3-compatibility-matrix.md)
- [MinIO community maintenance notice](https://github.com/minio/minio)
- [Ceph architecture](https://docs.ceph.com/en/latest/architecture/)
- [S3 multipart limits](https://docs.aws.amazon.com/AmazonS3/latest/userguide/qfacts.html)
  and [multipart behavior](https://docs.aws.amazon.com/AmazonS3/latest/userguide/mpuoverview.html)
