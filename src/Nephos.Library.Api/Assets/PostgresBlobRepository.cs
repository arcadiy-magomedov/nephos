using Nephos.Library.Api.Uploads;
using Npgsql;
using static Nephos.Library.Api.Assets.PostgresGalleryJournal;

namespace Nephos.Library.Api.Assets;

public interface IBlobRepository
{
    Task<CatalogStorageSummary> SummaryAsync(CancellationToken token);
    Task<PreviewCandidate?> PendingPreviewAsync(CancellationToken token);
    Task<CatalogBlob?> ForAssetAsync(Guid assetId, CancellationToken token);
    Task<RetainedResource?> RetainAsync(string subject, Guid assetId, CatalogBlob blob, CancellationToken token);
    Task<CatalogBlob?> ClaimGarbageAsync(CancellationToken token);
    Task ForgetAsync(Guid id, CancellationToken token);
    Task<string?> OrphanAsync(CancellationToken token);
    Task ForgetOrphanAsync(string key, CancellationToken token);
    Task<Guid?> ClaimPreviewAsync(Guid id, CancellationToken token);
    Task FinishPreviewAsync(Guid id, Guid lease, CancellationToken token);
    Task MarkPreviewAsync(Guid id, CancellationToken token);
}

public sealed record PreviewCandidate(CatalogBlob Blob, string MediaType);
public sealed record CatalogStorageSummary(DateTimeOffset CheckedAt, long BlobCount, long BlobBytes,
    long Uploading, long Verifying, long FailedLastDay, double VerificationAgeSeconds);

public sealed class PostgresBlobRepository(NpgsqlDataSource source) : IBlobRepository
{
    public async Task<CatalogStorageSummary> SummaryAsync(CancellationToken token)
    {
        await using var query = source.CreateCommand("""
            SELECT (SELECT count(*) FROM catalog_blobs),
                (SELECT coalesce(sum(size),0)::bigint FROM catalog_blobs),
                count(*) FILTER(WHERE state IN ('creating','uploading')),
                count(*) FILTER(WHERE state='verifying'),
                count(*) FILTER(WHERE state='failed' AND updated_at>now()-interval '1 day'),
                coalesce(extract(epoch FROM now()-min(updated_at) FILTER(WHERE state='verifying')),0)::double precision
            FROM catalog_uploads
            """);
        query.CommandTimeout = 10;
        await using var row = await query.ExecuteReaderAsync(token);
        await row.ReadAsync(token);
        return new(DateTimeOffset.UtcNow, row.GetInt64(0), row.GetInt64(1), row.GetInt64(2),
            row.GetInt64(3), row.GetInt64(4), row.GetDouble(5));
    }

    public async Task<PreviewCandidate?> PendingPreviewAsync(CancellationToken token)
    {
        await using var query = source.CreateCommand("""
            SELECT b.id,b.sha256,b.object_key,b.size,a.media_type FROM catalog_blobs b
            JOIN LATERAL (
                SELECT media_type FROM assets WHERE blob_id=b.id AND NOT has_preview AND deleted_at IS NULL
                    AND (media_type LIKE 'image/%' OR media_type LIKE 'video/%') LIMIT 1
            ) a ON true
            WHERE NOT b.deleting AND b.preview_attempts<5 AND b.preview_next_attempt_at<=now()
                AND (b.preview_lease_until IS NULL OR b.preview_lease_until<now())
            ORDER BY b.preview_next_attempt_at,b.id LIMIT 1
            """);
        await using var row = await query.ExecuteReaderAsync(token);
        return await row.ReadAsync(token) ? new(Read(row), row.GetString(4)) : null;
    }

    public async Task<CatalogBlob?> ForAssetAsync(Guid assetId, CancellationToken token)
    {
        await using var query = source.CreateCommand("""
            SELECT b.id,b.sha256,b.object_key,b.size FROM assets a JOIN catalog_blobs b ON b.id=a.blob_id
            WHERE a.id=$1 AND a.purged_at IS NULL AND NOT b.deleting
            """);
        query.Parameters.AddWithValue(assetId);
        await using var row = await query.ExecuteReaderAsync(token);
        return await row.ReadAsync(token) ? Read(row) : null;
    }

    public async Task<RetainedResource?> RetainAsync(string subject, Guid assetId, CatalogBlob blob, CancellationToken token)
    {
        await using var connection = await source.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await using (var authorize = Command(connection, transaction, "SELECT lock_asset_owner($1,$2)", subject, assetId))
            if (await authorize.ExecuteScalarAsync(token) is not Guid) return null;
        await using (var check = Command(connection, transaction, """
            SELECT blob_id=$2 AND deleted_at IS NULL AND purge_started_at IS NULL AND purged_at IS NULL
            FROM assets WHERE id=$1 FOR UPDATE
            """, assetId, blob.Id))
            if (await check.ExecuteScalarAsync(token) is not true) return null;
        var hold = Guid.NewGuid();
        await using var insert = Command(connection, transaction, """
            INSERT INTO catalog_retention_holds(asset_id,blob_id,hold_id,retained_until)
            VALUES($1,$2,$3,now()+interval '30 days')
            ON CONFLICT(asset_id) DO UPDATE SET blob_id=excluded.blob_id,
                hold_id=excluded.hold_id,retained_until=excluded.retained_until
            RETURNING retained_until
            """, assetId, blob.Id, hold);
        var until = (DateTime)(await insert.ExecuteScalarAsync(token))!;
        await transaction.CommitAsync(token);
        return new(assetId, blob.Sha256, blob.Size, true, hold, new DateTimeOffset(until), "single-volume-no-independent-backup");
    }

    public async Task<CatalogBlob?> ClaimGarbageAsync(CancellationToken token)
    {
        await using var connection = await source.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await using (var expired = Command(connection, transaction,
            "DELETE FROM catalog_retention_holds WHERE retained_until<=now()"))
            await expired.ExecuteNonQueryAsync(token);
        await using var query = Command(connection, transaction, """
            UPDATE catalog_blobs SET deleting=true WHERE id=(
                SELECT b.id FROM catalog_blobs b
                WHERE NOT EXISTS(SELECT 1 FROM assets a WHERE a.blob_id=b.id)
                    AND NOT EXISTS(SELECT 1 FROM catalog_retention_holds h WHERE h.blob_id=b.id)
                    AND (b.preview_lease_until IS NULL OR b.preview_lease_until<now())
                ORDER BY b.deleting DESC,b.created_at,b.id FOR UPDATE SKIP LOCKED LIMIT 1)
            RETURNING id,sha256,object_key,size
            """);
        CatalogBlob? result;
        await using (var row = await query.ExecuteReaderAsync(token))
            result = await row.ReadAsync(token) ? Read(row) : null;
        await transaction.CommitAsync(token);
        return result;
    }

    public async Task ForgetAsync(Guid id, CancellationToken token)
    {
        await using var query = source.CreateCommand("DELETE FROM catalog_blobs WHERE id=$1 AND deleting");
        query.Parameters.AddWithValue(id);
        await query.ExecuteNonQueryAsync(token);
    }

    public async Task<string?> OrphanAsync(CancellationToken token)
    {
        await using var query = source.CreateCommand("""
            SELECT g.object_key FROM catalog_object_garbage g
            WHERE NOT EXISTS(SELECT 1 FROM catalog_blobs b WHERE b.object_key=g.object_key)
                AND NOT EXISTS(SELECT 1 FROM catalog_uploads u WHERE u.object_key=g.object_key
                    AND u.state IN ('creating','uploading','verifying'))
            ORDER BY g.created_at,g.object_key LIMIT 1
            """);
        return (string?)await query.ExecuteScalarAsync(token);
    }

    public async Task ForgetOrphanAsync(string key, CancellationToken token)
    {
        await using var query = source.CreateCommand("DELETE FROM catalog_object_garbage WHERE object_key=$1");
        query.Parameters.AddWithValue(key);
        await query.ExecuteNonQueryAsync(token);
    }

    public async Task<Guid?> ClaimPreviewAsync(Guid id, CancellationToken token)
    {
        await using var query = source.CreateCommand("""
            UPDATE catalog_blobs SET preview_lease_id=$2,preview_lease_until=now()+interval '20 minutes',
                preview_attempts=preview_attempts+1
            WHERE id=$1 AND NOT deleting AND (preview_lease_until IS NULL OR preview_lease_until<now())
            RETURNING preview_lease_id
            """);
        query.Parameters.AddWithValue(id);
        query.Parameters.AddWithValue(Guid.NewGuid());
        return await query.ExecuteScalarAsync(token) is Guid lease ? lease : null;
    }

    public async Task FinishPreviewAsync(Guid id, Guid lease, CancellationToken token)
    {
        await using var query = source.CreateCommand("""
            UPDATE catalog_blobs SET preview_lease_id=NULL,preview_lease_until=NULL,
                preview_next_attempt_at=now()+least(600,preview_attempts*60)*interval '1 second'
            WHERE id=$1 AND preview_lease_id=$2
            """);
        query.Parameters.AddWithValue(id);
        query.Parameters.AddWithValue(lease);
        await query.ExecuteNonQueryAsync(token);
    }

    public async Task MarkPreviewAsync(Guid id, CancellationToken token)
    {
        await using var connection = await source.OpenConnectionAsync(token);
        var libraries = new List<Guid>();
        await using (var query = Command(connection, null,
            "SELECT DISTINCT library_id FROM assets WHERE blob_id=$1 AND NOT has_preview", id))
        await using (var rows = await query.ExecuteReaderAsync(token))
            while (await rows.ReadAsync(token)) libraries.Add(rows.GetGuid(0));
        foreach (var library in libraries)
        {
            await using var transaction = await connection.BeginTransactionAsync(token);
            var revision = await LockAsync(connection, transaction, library, token);
            var changes = new List<(Asset, bool)>();
            await using (var update = Command(connection, transaction, """
                UPDATE assets SET has_preview=true WHERE blob_id=$1 AND library_id=$2 AND NOT has_preview
                RETURNING id,library_id,file_name,media_type,size,sha256,created_at,resource_set_id,hidden,deleted_at IS NULL
                """, id, library))
            await using (var rows = await update.ExecuteReaderAsync(token))
                while (await rows.ReadAsync(token))
                    changes.Add((new(rows.GetGuid(0), rows.GetGuid(1), rows.GetString(2), rows.GetString(3), rows.GetInt64(4),
                        rows.GetString(5), true, rows.GetFieldValue<DateTimeOffset>(6), rows.IsDBNull(7) ? null : rows.GetGuid(7)),
                        !rows.GetBoolean(8) && rows.GetBoolean(9)));
            if (changes.Count != 0) await AppendAsync(connection, transaction, library, revision + 1, changes, token);
            await transaction.CommitAsync(token);
        }
    }

    private static CatalogBlob Read(NpgsqlDataReader row) => new(row.GetGuid(0), row.GetString(1), row.GetString(2), row.GetInt64(3));
}
