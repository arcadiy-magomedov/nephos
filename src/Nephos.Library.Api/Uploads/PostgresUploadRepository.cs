using System.Diagnostics;
using Nephos.Library.Api.Assets;
using Nephos.ObjectStorage;
using Npgsql;
using static Nephos.Library.Api.Assets.PostgresGalleryJournal;

namespace Nephos.Library.Api.Uploads;

public interface IUploadRepository
{
    Task<UploadSession?> FindAsync(Guid id, CancellationToken token);
    Task<UploadSession> CreateAsync(UploadIntent intent, string subject, CancellationToken token);
    Task<bool> AssignMultipartAsync(UploadSession upload, string multipartId, CancellationToken token);
    Task<PartLease> BeginPartAsync(UploadSession upload, int part, string hash, CancellationToken token);
    Task FinishPartAsync(Guid id, int part, Guid lease, string? etag, CancellationToken token);
    Task<IReadOnlyList<ObjectPart>> PartsAsync(Guid id, CancellationToken token);
    Task SealAsync(UploadSession upload, CancellationToken token);
    Task<UploadSession?> ClaimAsync(CancellationToken token);
    Task FailAsync(UploadSession upload, string errorCode, bool permanent, CancellationToken token);
    Task RetryAsync(Guid id, CancellationToken token);
    Task CancelAsync(Guid id, CancellationToken token);
    Task<CatalogBlob?> ReusableAsync(UploadSession upload, CancellationToken token);
    Task<bool> PublishAsync(UploadSession upload, CatalogBlob? reuse, CancellationToken token);
    Task ExpireAsync(CancellationToken token);
    Task<bool> IsActiveMultipartAsync(string key, string multipartId, CancellationToken token);
}

public sealed class PostgresUploadRepository(NpgsqlDataSource source, UploadSizing sizing) : IUploadRepository
{
    private const string Columns = """
        id,subject,library_id,file_name,media_type,size,sha256,captured_at,resource_set_id,
        chunk_size,object_key,multipart_id,state,error,verify_lease_id,trace_parent
        """;

    private static UploadSession Read(NpgsqlDataReader row) => new(row.GetGuid(0), row.GetString(1), row.GetGuid(2),
        row.GetString(3), row.GetString(4), row.GetInt64(5), row.GetString(6), row.GetFieldValue<DateTimeOffset>(7),
        row.IsDBNull(8) ? null : row.GetGuid(8), row.GetInt32(9), row.GetString(10),
        row.IsDBNull(11) ? null : row.GetString(11), row.GetString(12),
        row.IsDBNull(13) ? null : row.GetString(13), row.IsDBNull(14) ? null : row.GetGuid(14),
        row.IsDBNull(15) ? null : row.GetString(15));

    public async Task<UploadSession?> FindAsync(Guid id, CancellationToken token)
    {
        await using var query = source.CreateCommand($"SELECT {Columns} FROM catalog_uploads WHERE id=$1");
        query.Parameters.AddWithValue(id);
        await using var row = await query.ExecuteReaderAsync(token);
        return await row.ReadAsync(token) ? Read(row) : null;
    }

    public async Task<UploadSession> CreateAsync(UploadIntent intent, string subject, CancellationToken token)
    {
        await using var connection = await source.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await using (var gate = Command(connection, transaction, "SELECT pg_advisory_xact_lock(48465010)"))
            await gate.ExecuteNonQueryAsync(token);
        UploadSession? previous;
        await using (var query = Command(connection, transaction, $"SELECT {Columns} FROM catalog_uploads WHERE id=$1", intent.Id))
        await using (var row = await query.ExecuteReaderAsync(token))
            previous = await row.ReadAsync(token) ? Read(row) : null;
        if (previous is not null)
        {
            if (intent.MaxChunkSize is int maximum && previous.ChunkSize > maximum)
                throw new UploadConflictException("This client cannot resume the negotiated part size.");
            if (previous.Subject != subject || previous.LibraryId != intent.LibraryId || previous.Sha256 != intent.Sha256 ||
                previous.Size != intent.Size || previous.FileName != intent.FileName || previous.MediaType != intent.MediaType ||
                previous.ResourceSetId != intent.ResourceSetId ||
                intent.CapturedAt is not null && previous.CapturedAt.UtcTicks / 10 != intent.CapturedAt.Value.UtcTicks / 10)
                throw new UploadConflictException("The upload ID belongs to a different intent.");
            return previous;
        }
        if (intent.ResourceSetId is null)
        {
            await using var duplicate = Command(connection, transaction, $"""
                SELECT {Columns} FROM catalog_uploads u
                WHERE u.subject=$1 AND u.library_id=$2 AND u.sha256=$3 AND u.size=$4
                    AND u.state='ready' AND u.resource_set_id IS NULL AND u.chunk_size<=$5
                    AND EXISTS(SELECT 1 FROM assets a JOIN catalog_blobs b ON b.id=a.blob_id
                        WHERE a.id=u.id AND a.deleted_at IS NULL AND a.purged_at IS NULL
                            AND a.resource_set_id IS NULL AND NOT b.deleting)
                ORDER BY u.created_at,u.id LIMIT 1
                """, subject, intent.LibraryId, intent.Sha256, intent.Size, intent.MaxChunkSize ?? UploadSizing.MaximumPartBytes);
            await using var row = await duplicate.ExecuteReaderAsync(token);
            if (await row.ReadAsync(token)) return Read(row);
        }
        await using (var quota = Command(connection, transaction, """
            SELECT count(*) FILTER(WHERE subject=$1),coalesce(sum(size),0)
            FROM catalog_uploads WHERE state IN ('creating','uploading','verifying')
            """, subject))
        await using (var row = await quota.ExecuteReaderAsync(token))
        {
            await row.ReadAsync(token);
            if (row.GetInt64(0) >= 16 || row.GetFieldValue<decimal>(1) + intent.Size > 64L * 1024 * 1024 * 1024)
                throw new UploadQuotaException("Pending upload budget exhausted. Complete existing uploads first.");
        }
        await using (var reserved = Command(connection, transaction, "SELECT EXISTS(SELECT 1 FROM assets WHERE id=$1)", intent.Id))
            if ((bool)(await reserved.ExecuteScalarAsync(token))!)
                throw new UploadConflictException("An existing asset already reserves this upload ID.");
        await using var insert = Command(connection, transaction, $"""
            INSERT INTO catalog_uploads(id,subject,library_id,file_name,media_type,size,sha256,captured_at,
                resource_set_id,chunk_size,object_key,trace_parent,state)
            VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9::uuid,$10,$11,$12::text,'creating') RETURNING {Columns}
            """, intent.Id, subject, intent.LibraryId, intent.FileName, intent.MediaType, intent.Size, intent.Sha256,
            (intent.CapturedAt ?? DateTimeOffset.UtcNow).ToUniversalTime(), (object?)intent.ResourceSetId ?? DBNull.Value,
            sizing.Select(intent.Size, intent.MaxChunkSize), "objects/" + Guid.NewGuid().ToString("N"),
            (object?)Activity.Current?.Id ?? DBNull.Value);
        UploadSession result;
        await using (var row = await insert.ExecuteReaderAsync(token))
        {
            await row.ReadAsync(token);
            result = Read(row);
        }
        await transaction.CommitAsync(token);
        return result;
    }

    public async Task<bool> AssignMultipartAsync(UploadSession upload, string multipartId, CancellationToken token)
    {
        await using var query = source.CreateCommand("""
            UPDATE catalog_uploads SET multipart_id=$2,state='uploading',updated_at=now()
            WHERE id=$1 AND state='creating' AND object_key=$3 AND multipart_id IS NULL
            """);
        foreach (var value in new object[] { upload.Id, multipartId, upload.ObjectKey }) query.Parameters.AddWithValue(value);
        return await query.ExecuteNonQueryAsync(token) == 1;
    }

    public async Task<PartLease> BeginPartAsync(UploadSession upload, int part, string hash, CancellationToken token)
    {
        await using var connection = await source.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        string? currentState;
        await using (var state = Command(connection, transaction,
            "SELECT state FROM catalog_uploads WHERE id=$1 AND multipart_id=$2 FOR UPDATE", upload.Id, upload.MultipartId!))
        {
            currentState = (string?)await state.ExecuteScalarAsync(token);
            if (currentState is not ("uploading" or "verifying" or "ready"))
                throw new UploadConflictException("Upload is not accepting parts.");
        }
        await using (var insert = Command(connection, transaction, """
            INSERT INTO catalog_upload_parts(upload_id,part,sha256) VALUES($1,$2,$3) ON CONFLICT DO NOTHING
            """, upload.Id, part, hash))
            await insert.ExecuteNonQueryAsync(token);
        var lease = Guid.NewGuid();
        await using (var query = Command(connection, transaction, """
            SELECT sha256,etag,lease_until>now() FROM catalog_upload_parts WHERE upload_id=$1 AND part=$2 FOR UPDATE
            """, upload.Id, part))
        await using (var row = await query.ExecuteReaderAsync(token))
        {
            await row.ReadAsync(token);
            if (row.GetString(0) != hash) throw new UploadConflictException("An immutable part already contains different bytes.");
            if (!row.IsDBNull(1)) return new(null, row.GetString(1));
            if (currentState != "uploading") throw new UploadConflictException("Upload is no longer accepting new parts.");
            if (!row.IsDBNull(2) && row.GetBoolean(2)) throw new UploadBusyException("Part upload is already in progress.");
        }
        await using (var claim = Command(connection, transaction, """
            WITH claimed AS (
                UPDATE catalog_upload_parts SET lease_id=$3,lease_until=now()+interval '2 minutes'
                WHERE upload_id=$1 AND part=$2 RETURNING upload_id
            )
            UPDATE catalog_uploads SET updated_at=now() WHERE id IN (SELECT upload_id FROM claimed)
            """, upload.Id, part, lease))
            await claim.ExecuteNonQueryAsync(token);
        await transaction.CommitAsync(token);
        return new(lease, null);
    }

    public async Task FinishPartAsync(Guid id, int part, Guid lease, string? etag, CancellationToken token)
    {
        await using var query = source.CreateCommand("""
            UPDATE catalog_upload_parts SET etag=$4::text,lease_id=NULL,lease_until=NULL
            WHERE upload_id=$1 AND part=$2 AND lease_id=$3
            """);
        foreach (var value in new object[] { id, part, lease, (object?)etag ?? DBNull.Value }) query.Parameters.AddWithValue(value);
        if (await query.ExecuteNonQueryAsync(token) != 1)
            throw new UploadBusyException("Part lease changed; reconcile the upload before retrying.");
    }

    public async Task<IReadOnlyList<ObjectPart>> PartsAsync(Guid id, CancellationToken token)
    {
        await using var query = source.CreateCommand("""
            SELECT part,etag,sha256 FROM catalog_upload_parts WHERE upload_id=$1 AND etag IS NOT NULL ORDER BY part
            """);
        query.Parameters.AddWithValue(id);
        var result = new List<ObjectPart>();
        await using var row = await query.ExecuteReaderAsync(token);
        while (await row.ReadAsync(token)) result.Add(new(row.GetInt32(0) + 1, row.GetString(1), row.GetString(2)));
        return result;
    }

    public async Task SealAsync(UploadSession upload, CancellationToken token)
    {
        await using var connection = await source.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await using (var state = Command(connection, transaction,
            "SELECT state FROM catalog_uploads WHERE id=$1 FOR UPDATE", upload.Id))
        {
            var value = (string?)await state.ExecuteScalarAsync(token);
            if (value is "verifying" or "ready") return;
            if (value != "uploading") throw new UploadConflictException("Upload cannot be finalized in this state.");
        }
        await using (var complete = Command(connection, transaction, """
            SELECT count(*) FROM catalog_upload_parts WHERE upload_id=$1 AND etag IS NOT NULL AND lease_id IS NULL
            """, upload.Id))
            if ((long)(await complete.ExecuteScalarAsync(token))! != UploadSizing.Count(upload.Size, upload.ChunkSize))
                throw new UploadConflictException("Upload still has missing or active parts.");
        await using (var update = Command(connection, transaction, """
            UPDATE catalog_uploads SET state='verifying',updated_at=now(),next_attempt_at=now(),
                trace_parent=coalesce($2::text,trace_parent) WHERE id=$1
            """, upload.Id, (object?)Activity.Current?.Id ?? DBNull.Value))
            await update.ExecuteNonQueryAsync(token);
        await transaction.CommitAsync(token);
    }

    public async Task<UploadSession?> ClaimAsync(CancellationToken token)
    {
        await using var query = source.CreateCommand($"""
            UPDATE catalog_uploads SET verify_lease_id=$1,verify_lease_until=now()+interval '20 minutes',attempts=attempts+1
            WHERE id=(SELECT id FROM catalog_uploads WHERE state='verifying' AND next_attempt_at<=now()
                AND (verify_lease_until IS NULL OR verify_lease_until<now())
                ORDER BY next_attempt_at,id FOR UPDATE SKIP LOCKED LIMIT 1)
            RETURNING {Columns}
            """);
        query.Parameters.AddWithValue(Guid.NewGuid());
        await using var row = await query.ExecuteReaderAsync(token);
        return await row.ReadAsync(token) ? Read(row) : null;
    }

    public async Task FailAsync(UploadSession upload, string errorCode, bool permanent, CancellationToken token)
    {
        await using var query = source.CreateCommand("""
            WITH changed AS (
                UPDATE catalog_uploads SET state=CASE WHEN $3 THEN 'failed' ELSE 'verifying' END,error=$2,
                    verify_lease_id=NULL,verify_lease_until=NULL,updated_at=now(),
                    next_attempt_at=now()+least(300,5*attempts)*interval '1 second'
                WHERE id=$1 AND state='verifying' AND verify_lease_id=$4 RETURNING object_key
            )
            INSERT INTO catalog_object_garbage(object_key) SELECT object_key FROM changed WHERE $3
            ON CONFLICT DO NOTHING
            """);
        foreach (var value in new object[] { upload.Id, errorCode, permanent, upload.LeaseId!.Value }) query.Parameters.AddWithValue(value);
        await query.ExecuteNonQueryAsync(token);
    }

    public async Task RetryAsync(Guid id, CancellationToken token)
    {
        await using var connection = await source.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await using (var gate = Command(connection, transaction, "SELECT pg_advisory_xact_lock(48465010)"))
            await gate.ExecuteNonQueryAsync(token);
        await using (var quota = Command(connection, transaction, """
            SELECT (SELECT count(*) FROM catalog_uploads p WHERE p.subject=u.subject
                    AND p.state IN ('creating','uploading','verifying')),
                (SELECT coalesce(sum(size),0) FROM catalog_uploads WHERE state IN ('creating','uploading','verifying'))+u.size
            FROM catalog_uploads u WHERE u.id=$1
            """, id))
        await using (var row = await quota.ExecuteReaderAsync(token))
            if (await row.ReadAsync(token) && (row.GetInt64(0) >= 16 || row.GetFieldValue<decimal>(1) > 64L * 1024 * 1024 * 1024))
                throw new UploadQuotaException("Pending upload budget exhausted. Complete existing uploads first.");
        await using var state = Command(connection, transaction,
            "SELECT object_key FROM catalog_uploads WHERE id=$1 AND state IN ('failed','cancelled') FOR UPDATE", id);
        if (await state.ExecuteScalarAsync(token) is not string oldKey)
            throw new UploadConflictException("Only failed or cancelled uploads can be retried.");
        await QueueGarbageAsync(connection, transaction, oldKey, token);
        await using var reset = Command(connection, transaction, """
            WITH cleared AS (DELETE FROM catalog_upload_parts WHERE upload_id=$1)
            UPDATE catalog_uploads SET state='creating',object_key=$2,multipart_id=NULL,error=NULL,
                verify_lease_id=NULL,verify_lease_until=NULL,attempts=0,updated_at=now() WHERE id=$1
            """, id, "objects/" + Guid.NewGuid().ToString("N"));
        await reset.ExecuteNonQueryAsync(token);
        await transaction.CommitAsync(token);
    }

    public async Task CancelAsync(Guid id, CancellationToken token)
    {
        await using var query = source.CreateCommand("""
            UPDATE catalog_uploads SET state='cancelled',updated_at=now()
            WHERE id=$1 AND state IN ('creating','uploading','cancelled')
            """);
        query.Parameters.AddWithValue(id);
        if (await query.ExecuteNonQueryAsync(token) != 1)
            throw new UploadConflictException("A sealed upload cannot be cancelled.");
    }

    public async Task<CatalogBlob?> ReusableAsync(UploadSession upload, CancellationToken token)
    {
        await using var query = source.CreateCommand("""
            SELECT b.id,b.sha256,b.object_key,b.size FROM catalog_blobs b
            WHERE b.sha256=$1 AND b.size=$2 AND NOT b.deleting AND EXISTS(
                SELECT 1 FROM assets a WHERE a.blob_id=b.id AND a.uploaded_by=$3 AND a.library_id=$4
                    AND a.deleted_at IS NULL AND a.purged_at IS NULL)
            """);
        foreach (var value in new object[] { upload.Sha256, upload.Size, upload.Subject, upload.LibraryId }) query.Parameters.AddWithValue(value);
        await using var row = await query.ExecuteReaderAsync(token);
        return await row.ReadAsync(token) ? new(row.GetGuid(0), row.GetString(1), row.GetString(2), row.GetInt64(3)) : null;
    }

    public async Task<bool> PublishAsync(UploadSession upload, CatalogBlob? reuse, CancellationToken token)
    {
        await using var connection = await source.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await using (var state = Command(connection, transaction, """
            SELECT state,verify_lease_id FROM catalog_uploads WHERE id=$1 AND object_key=$2 FOR UPDATE
            """, upload.Id, upload.ObjectKey))
        await using (var row = await state.ExecuteReaderAsync(token))
        {
            if (!await row.ReadAsync(token)) return false;
            if (row.GetString(0) == "ready") return true;
            if (reuse is null && (row.GetString(0) != "verifying" || row.IsDBNull(1) || row.GetGuid(1) != upload.LeaseId) ||
                reuse is not null && row.GetString(0) != "creating") return false;
        }
        await using (var membership = Command(connection, transaction, """
            SELECT lock_library_uploader($1,$2)
            """, upload.Subject, upload.LibraryId))
            if (await membership.ExecuteScalarAsync(token) is not true)
                throw new GalleryAccessException();
        if (reuse is null)
        {
            await using var insert = Command(connection, transaction, """
                INSERT INTO catalog_blobs(id,sha256,object_key,size) VALUES($1,$2,$3,$4)
                ON CONFLICT(sha256) DO NOTHING
                """, Guid.NewGuid(), upload.Sha256, upload.ObjectKey, upload.Size);
            await insert.ExecuteNonQueryAsync(token);
        }
        CatalogBlob blob;
        await using (var find = Command(connection, transaction, """
            SELECT id,sha256,object_key,size,deleting FROM catalog_blobs WHERE sha256=$1 FOR UPDATE
            """, upload.Sha256))
        await using (var row = await find.ExecuteReaderAsync(token))
        {
            if (!await row.ReadAsync(token) || row.GetBoolean(4))
                throw new UploadBusyException("Blob cleanup is pending. Retry with the same intent later.");
            blob = new(row.GetGuid(0), row.GetString(1), row.GetString(2), row.GetInt64(3));
            if (blob.Size != upload.Size || reuse is not null && blob.Id != reuse.Id)
                throw new UploadConflictException("Verified content changed before publication.");
        }
        var message = new AssetMessage(upload.Id, upload.LibraryId, upload.Subject, upload.FileName,
            upload.MediaType, upload.Size, upload.Sha256, false, upload.CapturedAt, null, upload.ResourceSetId);
        if (!await PostgresAssetRepository.ProjectAsync(connection, transaction, message, token))
            throw new GalleryAccessException();
        await using (var publish = Command(connection, transaction, """
            WITH attached AS (UPDATE assets SET blob_id=$2 WHERE id=$1 RETURNING id)
            UPDATE catalog_uploads SET state='ready',error=NULL,verify_lease_id=NULL,verify_lease_until=NULL,updated_at=now()
            WHERE id IN (SELECT id FROM attached)
            """, upload.Id, blob.Id))
            await publish.ExecuteNonQueryAsync(token);
        if (blob.ObjectKey != upload.ObjectKey)
            await QueueGarbageAsync(connection, transaction, upload.ObjectKey, token);
        await transaction.CommitAsync(token);
        return true;
    }

    private static async Task QueueGarbageAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, string key, CancellationToken token)
    {
        await using var query = Command(connection, transaction,
            "INSERT INTO catalog_object_garbage(object_key) VALUES($1) ON CONFLICT DO NOTHING", key);
        await query.ExecuteNonQueryAsync(token);
    }

    public async Task ExpireAsync(CancellationToken token)
    {
        await using var query = source.CreateCommand("""
            UPDATE catalog_uploads SET state='cancelled',error='session_expired'
            WHERE state IN ('creating','uploading') AND updated_at<now()-interval '24 hours'
            """);
        await query.ExecuteNonQueryAsync(token);
    }

    public async Task<bool> IsActiveMultipartAsync(string key, string multipartId, CancellationToken token)
    {
        await using var query = source.CreateCommand("""
            SELECT EXISTS(SELECT 1 FROM catalog_uploads
                WHERE object_key=$1 AND multipart_id=$2 AND state IN ('uploading','verifying'))
            """);
        query.Parameters.AddWithValue(key);
        query.Parameters.AddWithValue(multipartId);
        return (bool)(await query.ExecuteScalarAsync(token))!;
    }
}
