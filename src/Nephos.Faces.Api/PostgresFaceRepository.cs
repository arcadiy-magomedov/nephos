using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

namespace Nephos.Faces.Api;

public sealed class PostgresFaceRepository(NpgsqlDataSource data, IFaceVectorIndex? vectorIndex = null) : IFaceRepository
{
    private readonly IFaceVectorIndex index = vectorIndex ?? new PostgresCentroidVectorIndex();
    private static NpgsqlCommand Command(NpgsqlConnection connection, string sql, params object?[] values)
    {
        var command = new NpgsqlCommand(sql, connection);
        foreach (var value in values)
            command.Parameters.Add(value is null
                ? new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Unknown, Value = DBNull.Value }
                : new NpgsqlParameter { Value = value });
        return command;
    }

    private static async Task Lock(NpgsqlConnection connection, string owner, CancellationToken ct)
    {
        await using var command = Command(connection, "SELECT pg_advisory_xact_lock(hashtextextended($1, 84701))", owner);
        await command.ExecuteNonQueryAsync(ct);
    }

    private static async Task<int> Execute(NpgsqlConnection c, string sql, CancellationToken ct, params object?[] args)
    {
        await using var command = Command(c, sql, args);
        return await command.ExecuteNonQueryAsync(ct);
    }

    private static async Task<Guid?> ScalarId(NpgsqlConnection c, string sql, CancellationToken ct, params object?[] args)
    {
        await using var command = Command(c, sql, args);
        return await command.ExecuteScalarAsync(ct) is Guid id ? id : null;
    }

    private static FaceJob ReadJob(NpgsqlDataReader r) => new(r.GetGuid(0), r.GetString(1), r.GetGuid(2), r.GetString(3),
        r.GetString(4), r.GetString(5), r.GetInt32(6), r.IsDBNull(7) ? null : r.GetString(7), r.IsDBNull(8) ? null : r.GetGuid(8));
    private const string JobColumns = "id,owner,asset_id,source_sha256,pipeline_version,status,attempts,error,lease_token";

    public async Task DeleteAssetAsync(string owner, Guid assetId, CancellationToken ct)
    {
        await using var c = await data.OpenConnectionAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        await Lock(c, owner, ct);
        await using (var tombstone = new NpgsqlCommand("""
            INSERT INTO deleted_assets(owner,asset_id) VALUES($1,$2) ON CONFLICT(owner,asset_id) DO NOTHING
            """, c, tx))
        {
            tombstone.Parameters.AddWithValue(owner);
            tombstone.Parameters.AddWithValue(assetId);
            await tombstone.ExecuteNonQueryAsync(ct);
        }
        var tracks = new List<Guid>();
        var affectedPeople = new HashSet<Guid>();
        await using (var query = Command(c, """
            SELECT t.id, t.manual_override, t.manual_person_id,
                   CASE WHEN a.observation_id IS NOT NULL THEN a.person_id ELSE o.generated_person_id END
            FROM face_tracks t
            LEFT JOIN observations o ON o.track_id=t.id AND o.owner=t.owner
            LEFT JOIN auto_cluster_assignments a ON a.observation_id=o.id
            WHERE t.owner=$1 AND t.asset_id=$2
            """, owner, assetId))
        await using (var reader = await query.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct))
            {
                var trackId = reader.GetGuid(0);
                if (!tracks.Contains(trackId)) tracks.Add(trackId);
                var person = reader.GetBoolean(1)
                    ? (reader.IsDBNull(2) ? (Guid?)null : reader.GetGuid(2))
                    : (reader.IsDBNull(3) ? (Guid?)null : reader.GetGuid(3));
                if (person is Guid personId) affectedPeople.Add(personId);
            }
        if (tracks.Count > 0)
        {
            await Execute(c, "DELETE FROM corrections WHERE owner=$1 AND subject_id=ANY($2)", ct, owner, tracks.ToArray());
            await Execute(c, "DELETE FROM track_exclusions WHERE owner=$1 AND track_id=ANY($2)", ct, owner, tracks.ToArray());
            await Execute(c, """
                DELETE FROM auto_cluster_assignments WHERE owner=$1
                  AND observation_id IN (SELECT id FROM observations WHERE owner=$1 AND track_id=ANY($2))
                """, ct, owner, tracks.ToArray());
            await Execute(c, "DELETE FROM observations WHERE owner=$1 AND track_id=ANY($2)", ct, owner, tracks.ToArray());
            await Execute(c, "DELETE FROM face_tracks WHERE owner=$1 AND id=ANY($2)", ct, owner, tracks.ToArray());
            foreach (var personId in affectedPeople)
                await index.RecomputePersonAsync(c, owner, Pipeline.Version, personId, ct);
        }
        await Execute(c, "DELETE FROM jobs WHERE owner=$1 AND asset_id=$2", ct, owner, assetId);
        await tx.CommitAsync(ct);
    }

    public async Task<FaceJob> EnqueueAsync(string owner, AnalysisSource source, CancellationToken ct)
    {
        await using var c = await data.OpenConnectionAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        await Lock(c, owner, ct);
        if (await ScalarId(c, "SELECT asset_id FROM deleted_assets WHERE owner=$1 AND asset_id=$2", ct, owner, source.Id) is not null)
            throw new FaceAssetDeletedException();
        await using var command = new NpgsqlCommand($"""
            INSERT INTO jobs(id,owner,asset_id,source_sha256,pipeline_version) VALUES($1,$2,$3,$4,$5)
            ON CONFLICT(owner,asset_id,source_sha256,pipeline_version) DO UPDATE SET owner=EXCLUDED.owner,
                status=CASE WHEN jobs.status='denied' THEN 'queued' ELSE jobs.status END,
                attempts=CASE WHEN jobs.status='denied' THEN 0 ELSE jobs.attempts END,
                error=CASE WHEN jobs.status='denied' THEN NULL ELSE jobs.error END,
                available_at=CASE WHEN jobs.status='denied' THEN now() ELSE jobs.available_at END
            RETURNING {JobColumns}
            """, c, tx);
        command.Parameters.AddWithValue(Guid.NewGuid());
        command.Parameters.AddWithValue(owner);
        command.Parameters.AddWithValue(source.Id);
        command.Parameters.AddWithValue(source.Sha256.ToLowerInvariant());
        command.Parameters.AddWithValue(Pipeline.Version);
        FaceJob result;
        await using (var reader = await command.ExecuteReaderAsync(ct))
        {
            await reader.ReadAsync(ct);
            result = ReadJob(reader);
        }
        await tx.CommitAsync(ct);
        return result;
    }

    public async Task<FaceJob?> ClaimAsync(CancellationToken ct)
    {
        await using var c = await data.OpenConnectionAsync(ct);
        await Execute(c, """
            UPDATE jobs SET status='error',error='retry_exhausted',lease_token=NULL,lease_until=NULL
            WHERE status='running' AND lease_until<now() AND attempts>=5
            """, ct);
        await using var command = Command(c, $"""
            UPDATE jobs SET status='running',attempts=attempts+1,lease_token=$1,lease_until=now()+interval '3 minutes',error=NULL
            WHERE id=(SELECT id FROM jobs WHERE pipeline_version=$2 AND attempts<5 AND
              NOT EXISTS(SELECT 1 FROM deleted_assets d WHERE d.owner=jobs.owner AND d.asset_id=jobs.asset_id) AND
              ((status='queued' AND available_at<=now()) OR (status='running' AND lease_until<now()))
              ORDER BY available_at,id FOR UPDATE SKIP LOCKED LIMIT 1)
            RETURNING {JobColumns}
            """, Guid.NewGuid(), Pipeline.Version);
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? ReadJob(reader) : null;
    }

    public async Task FailAsync(FaceJob job, string errorCode, bool permanent, CancellationToken ct)
    {
        await using var c = await data.OpenConnectionAsync(ct);
        await Execute(c, """
            UPDATE jobs SET status=$1,error=$2,lease_token=NULL,lease_until=NULL,
                available_at=now()+make_interval(secs=>least(300,attempts*attempts*5))
            WHERE id=$3 AND lease_token=$4 AND status='running'
            """, ct, permanent ? (errorCode == "access_denied" ? "denied" : "error") : job.Attempts >= 5 ? "error" : "queued",
            errorCode, job.Id, job.LeaseToken);
    }

    private sealed record Track(Guid Id, double X, double Y, double Width, double Height, bool Manual, Guid? Person);

    public async Task<bool> CompleteAsync(FaceJob job, InferenceResult result, CancellationToken ct)
    {
        Clustering.Validate(result, job);
        await using var c = await data.OpenConnectionAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        await Lock(c, job.Owner, ct);
        if (await ScalarId(c, "SELECT id FROM jobs WHERE id=$1 AND lease_token=$2 AND status='running' AND lease_until>now() FOR UPDATE",
                ct, job.Id, job.LeaseToken) is null) return false;
        var tracks = new List<Track>();
        await using (var command = Command(c, """
            SELECT t.id,t.x,t.y,t.width,t.height,t.manual_override,
              CASE WHEN t.manual_override THEN t.manual_person_id ELSE
                (SELECT CASE WHEN a.observation_id IS NOT NULL THEN a.person_id ELSE o.generated_person_id END
                 FROM observations o JOIN jobs j ON j.id=o.job_id
                 LEFT JOIN auto_cluster_assignments a ON a.observation_id=o.id
                 WHERE o.track_id=t.id ORDER BY j.created_at DESC LIMIT 1) END
            FROM face_tracks t WHERE t.owner=$1 AND t.asset_id=$2 AND t.source_sha256=$3 LIMIT 128
            """, job.Owner, job.AssetId, job.SourceSha256))
        await using (var reader = await command.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct))
                tracks.Add(new(reader.GetGuid(0), reader.GetDouble(1), reader.GetDouble(2), reader.GetDouble(3), reader.GetDouble(4),
                    reader.GetBoolean(5), reader.IsDBNull(6) ? null : reader.GetGuid(6)));

        var used = new HashSet<Guid>();
        var usedRootsInAsset = new HashSet<Guid>();
        var touchedPeople = new HashSet<Guid>();
        var hasUnclusteredAnchor = false;
        foreach (var face in result.Faces)
        {
            var track = tracks.Where(t => !used.Contains(t.Id))
                .OrderByDescending(t => Clustering.Intersection(t.X, t.Y, t.Width, t.Height, face))
                .FirstOrDefault(t => Clustering.Intersection(t.X, t.Y, t.Width, t.Height, face) >= 0.6);
            var trackId = track?.Id ?? Guid.NewGuid();
            used.Add(trackId);
            if (track is null)
                await Execute(c, """
                    INSERT INTO face_tracks(id,owner,asset_id,source_sha256,x,y,width,height) VALUES($1,$2,$3,$4,$5,$6,$7,$8)
                    """, ct, trackId, job.Owner, job.AssetId, job.SourceSha256, face.X, face.Y, face.Width, face.Height);
            Guid? person = track?.Person;
            if (person is Guid existingPerson)
            {
                var existingRoot = await ScalarId(c, "SELECT resolve_person($1,$2)", ct, job.Owner, existingPerson) ?? existingPerson;
                usedRootsInAsset.Add(existingRoot);
            }
            else if (face.Embedding is { } vector && track?.Manual != true)
            {
                var threshold = face.Quality == "anchor" ? Pipeline.Threshold : Pipeline.UsableThreshold;
                var candidates = await index.SearchCandidatesAsync(c, job.Owner, Pipeline.Version, vector, ct);
                var scores = candidates.GroupBy(r => r.RootId)
                    .Where(g => !usedRootsInAsset.Contains(g.Key))
                    .Select(g =>
                    {
                        var best = g.OrderByDescending(r => Clustering.Similarity(vector, r.Vector)).First();
                        return (Person: best.PersonId, Root: g.Key, Score: Clustering.Similarity(vector, best.Vector));
                    })
                    .Where(s => s.Score >= threshold).OrderByDescending(s => s.Score).ToArray();
                foreach (var candidate in scores)
                {
                    if (scores.Any(s => s.Root != candidate.Root && s.Score >= candidate.Score - Pipeline.AmbiguityMargin)) break;
                    if (await ScalarId(c, """
                        SELECT person_id FROM track_exclusions WHERE owner=$1 AND track_id=$2
                        AND resolve_person(owner,person_id)=$3 LIMIT 1
                        """, ct, job.Owner, trackId, candidate.Root) is null)
                    {
                        person = candidate.Person;
                        usedRootsInAsset.Add(candidate.Root);
                        break;
                    }
                }
                if (person is null && face.Quality == "anchor") hasUnclusteredAnchor = true;
            }
            if (person is Guid matchedPerson && face.Embedding is not null && (face.Quality == "anchor" || track?.Manual == true))
                touchedPeople.Add(matchedPerson);
            Guid? cluster = null;
            if (person is not null)
                cluster = await ScalarId(c, """
                    INSERT INTO generated_clusters(id,owner,pipeline_version,person_id) VALUES($1,$2,$3,$4)
                    ON CONFLICT(owner,pipeline_version,person_id) DO UPDATE SET person_id=EXCLUDED.person_id RETURNING id
                    """, ct, Guid.NewGuid(), job.Owner, job.PipelineVersion, person);
            await Execute(c, """
                INSERT INTO observations(id,job_id,track_id,owner,generated_person_id,embedding,quality,confidence,
                    x,y,width,height,image_width,image_height,model_version,preprocess_version,cluster_id,
                    quality_score,embedding_norm,pose_score)
                VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12,$13,$14,$15,$16,$17,$18,$19,$20)
                """, ct, Guid.NewGuid(), job.Id, trackId, job.Owner, person, face.Embedding, face.Quality, face.Confidence,
                face.X, face.Y, face.Width, face.Height, result.Width, result.Height, result.ModelVersion, result.PreprocessVersion, cluster,
                face.QualityScore, face.EmbeddingNorm, face.PoseScore);
        }
        await Execute(c, "UPDATE jobs SET status=$1,lease_token=NULL,lease_until=NULL WHERE id=$2", ct,
            result.Faces.Length == 0 ? "no_faces" : "complete", job.Id);
        foreach (var personId in touchedPeople)
            await index.RecomputePersonAsync(c, job.Owner, job.PipelineVersion, personId, ct);
        await tx.CommitAsync(ct);
        return hasUnclusteredAnchor;
    }

    public async Task<ClusterSummary> ReclusterOwnerAsync(string owner, CancellationToken ct)
    {
        await using var c = await data.OpenConnectionAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        await Lock(c, owner, ct);

        // Identify people that are user-anchored (named, aliased, or part of a merge redirect).
        var pinnedPeople = new HashSet<Guid>();
        var resolvedRoots = new Dictionary<Guid, Guid>();
        await using (var pq = Command(c, """
            SELECT p.id, resolve_person(p.owner, p.id),
                   (p.name IS NOT NULL OR cardinality(p.aliases) > 0 OR p.redirect_id IS NOT NULL
                    OR EXISTS(SELECT 1 FROM people s WHERE s.owner=p.owner AND s.redirect_id=p.id))
            FROM people p WHERE p.owner=$1
            """, owner))
        await using (var reader = await pq.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct))
            {
                var id = reader.GetGuid(0);
                var root = reader.IsDBNull(1) ? id : reader.GetGuid(1);
                resolvedRoots[id] = root;
                if (reader.GetBoolean(2)) pinnedPeople.Add(id);
            }

        var negativePairs = new HashSet<(Guid Left, Guid Right)>();
        await using (var nq = Command(c, """
            SELECT resolve_person(owner, person_id), resolve_person(owner, other_id)
            FROM negative_matches WHERE owner=$1
            """, owner))
        await using (var reader = await nq.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct))
                if (!reader.IsDBNull(0) && !reader.IsDBNull(1))
                    negativePairs.Add((reader.GetGuid(0), reader.GetGuid(1)));

        var exclusionsByTrack = new Dictionary<Guid, HashSet<Guid>>();
        await using (var eq = Command(c, """
            SELECT track_id, resolve_person(owner, person_id) FROM track_exclusions WHERE owner=$1
            """, owner))
        await using (var reader = await eq.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct))
            {
                if (reader.IsDBNull(1)) continue;
                var trackId = reader.GetGuid(0);
                if (!exclusionsByTrack.TryGetValue(trackId, out var set)) exclusionsByTrack[trackId] = set = [];
                set.Add(reader.GetGuid(1));
            }

        var nodes = new List<ClusterNode>();
        var previousPersonByObs = new Dictionary<Guid, Guid?>();
        var manualTrackObs = new HashSet<Guid>();
        await using (var oq = Command(c, """
            SELECT o.id, o.track_id, t.asset_id, o.embedding, o.quality, o.quality_score,
                   t.manual_override, t.manual_person_id,
                   CASE WHEN a.observation_id IS NOT NULL THEN a.person_id ELSE o.generated_person_id END
            FROM observations o
            JOIN jobs j ON j.id=o.job_id
            JOIN face_tracks t ON t.id=o.track_id
            LEFT JOIN auto_cluster_assignments a ON a.observation_id=o.id
            WHERE o.owner=$1 AND j.pipeline_version=$2 AND j.status='complete' AND o.embedding IS NOT NULL
              AND NOT EXISTS(SELECT 1 FROM deleted_assets d WHERE d.owner=o.owner AND d.asset_id=t.asset_id)
            ORDER BY o.id
            """, owner, Pipeline.Version))
        await using (var reader = await oq.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct))
            {
                var obsId = reader.GetGuid(0);
                var trackId = reader.GetGuid(1);
                var assetId = reader.GetGuid(2);
                var embedding = reader.GetFieldValue<float[]>(3);
                if (embedding.Length != Pipeline.EmbeddingDim) continue;
                var quality = reader.GetString(4);
                var qualityScore = reader.GetDouble(5);
                var manualOverride = reader.GetBoolean(6);
                var manualPerson = reader.IsDBNull(7) ? (Guid?)null : reader.GetGuid(7);
                var generatedPerson = reader.IsDBNull(8) ? (Guid?)null : reader.GetGuid(8);

                // Tracks explicitly marked unknown by the user stay excluded from clustering.
                if (manualOverride && manualPerson is null) continue;

                Guid? pinnedPerson = null;
                Guid? pinnedRoot = null;
                Guid? autoPerson = null;
                if (manualOverride && manualPerson is Guid mp)
                {
                    pinnedPerson = mp;
                    pinnedRoot = resolvedRoots.GetValueOrDefault(mp, mp);
                    manualTrackObs.Add(obsId);
                }
                else if (generatedPerson is Guid gp && pinnedPeople.Contains(gp))
                {
                    pinnedPerson = gp;
                    pinnedRoot = resolvedRoots.GetValueOrDefault(gp, gp);
                }
                else
                {
                    autoPerson = generatedPerson;
                }

                previousPersonByObs[obsId] = generatedPerson;
                var excluded = exclusionsByTrack.TryGetValue(trackId, out var set) ? (IReadOnlySet<Guid>)set : new HashSet<Guid>();
                nodes.Add(new(obsId, trackId, assetId, embedding, quality == "anchor", qualityScore,
                    pinnedPerson, pinnedRoot, autoPerson, excluded));
            }

        var plan = ConstrainedGraphClusterer.Cluster(nodes, negativePairs, Pipeline.MinClusterAssets);
        var createdPeople = new HashSet<Guid>();
        var touchedPeople = new HashSet<Guid>();
        var assignedCount = 0;

        foreach (var assignment in plan.Assignments)
        {
            if (manualTrackObs.Contains(assignment.ObservationId)) continue;
            var prev = previousPersonByObs.GetValueOrDefault(assignment.ObservationId);
            if (assignment.AssignedPersonId is Guid assigned) assignedCount++;
            if (prev == assignment.AssignedPersonId) continue;

            if (prev is Guid oldPerson) touchedPeople.Add(oldPerson);
            if (assignment.AssignedPersonId is Guid newPerson)
            {
                if (assignment.IsNewPerson && createdPeople.Add(newPerson))
                    await Execute(c, "INSERT INTO people(id,owner) VALUES($1,$2) ON CONFLICT DO NOTHING", ct, newPerson, owner);
                var clusterId = await ScalarId(c, """
                    INSERT INTO generated_clusters(id,owner,pipeline_version,person_id) VALUES($1,$2,$3,$4)
                    ON CONFLICT(owner,pipeline_version,person_id) DO UPDATE SET person_id=EXCLUDED.person_id RETURNING id
                    """, ct, Guid.NewGuid(), owner, Pipeline.Version, newPerson);
                await Execute(c, """
                    INSERT INTO auto_cluster_assignments(observation_id,owner,pipeline_version,person_id,cluster_id,updated_at)
                    VALUES($1,$2,$3,$4,$5,now())
                    ON CONFLICT(observation_id) DO UPDATE
                    SET person_id=EXCLUDED.person_id, cluster_id=EXCLUDED.cluster_id, updated_at=now()
                    """, ct, assignment.ObservationId, owner, Pipeline.Version, newPerson, clusterId);
                touchedPeople.Add(newPerson);
            }
            else
            {
                await Execute(c, """
                    INSERT INTO auto_cluster_assignments(observation_id,owner,pipeline_version,person_id,cluster_id,updated_at)
                    VALUES($1,$2,$3,NULL,NULL,now())
                    ON CONFLICT(observation_id) DO UPDATE
                    SET person_id=NULL, cluster_id=NULL, updated_at=now()
                    """, ct, assignment.ObservationId, owner, Pipeline.Version);
            }
        }

        // Remove empty unnamed, unmerged, unreferenced auto-clusters left behind by re-clustering.
        foreach (var personId in touchedPeople.ToArray())
        {
            await Execute(c, """
                DELETE FROM generated_clusters gc
                WHERE gc.owner=$1 AND gc.person_id=$2
                  AND NOT EXISTS(SELECT 1 FROM observations o WHERE o.cluster_id=gc.id)
                  AND NOT EXISTS(SELECT 1 FROM auto_cluster_assignments a WHERE a.cluster_id=gc.id)
                """, ct, owner, personId);
            var removed = await Execute(c, """
                DELETE FROM people p
                WHERE p.owner=$1 AND p.id=$2
                  AND p.name IS NULL AND cardinality(p.aliases)=0 AND p.redirect_id IS NULL
                  AND NOT EXISTS(SELECT 1 FROM people s WHERE s.owner=p.owner AND s.redirect_id=p.id)
                  AND NOT EXISTS(SELECT 1 FROM generated_clusters gc WHERE gc.owner=p.owner AND gc.person_id=p.id)
                  AND NOT EXISTS(SELECT 1 FROM observations o WHERE o.owner=p.owner AND o.generated_person_id=p.id)
                  AND NOT EXISTS(SELECT 1 FROM auto_cluster_assignments a WHERE a.owner=p.owner AND a.person_id=p.id)
                  AND NOT EXISTS(SELECT 1 FROM face_tracks t WHERE t.owner=p.owner AND t.manual_person_id=p.id)
                  AND NOT EXISTS(SELECT 1 FROM negative_matches n WHERE n.owner=p.owner AND (n.person_id=p.id OR n.other_id=p.id))
                  AND NOT EXISTS(SELECT 1 FROM track_exclusions e WHERE e.owner=p.owner AND e.person_id=p.id)
                """, ct, owner, personId);
            if (removed > 0) touchedPeople.Remove(personId);
        }

        foreach (var personId in touchedPeople)
            await index.RecomputePersonAsync(c, owner, Pipeline.Version, personId, ct);

        await tx.CommitAsync(ct);
        return new(createdPeople.Count, assignedCount, plan.UnclusteredCount);
    }

    public async Task<IReadOnlyList<FaceJob>> JobsAsync(string owner, Guid? after, int limit, CancellationToken ct)
    {
        await using var c = await data.OpenConnectionAsync(ct);
        await using var command = Command(c, $"""
            SELECT {JobColumns} FROM jobs j WHERE owner=$1 AND ($2::uuid IS NULL OR id>$2)
              AND NOT EXISTS(SELECT 1 FROM deleted_assets d WHERE d.owner=j.owner AND d.asset_id=j.asset_id)
            ORDER BY id LIMIT $3
            """, owner, after, limit);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var rows = new List<FaceJob>();
        while (await reader.ReadAsync(ct)) rows.Add(ReadJob(reader));
        return rows;
    }

    public async Task<bool> RetryAsync(string owner, Guid id, CancellationToken ct)
    {
        await using var c = await data.OpenConnectionAsync(ct);
        return await Execute(c, """
            UPDATE jobs SET status='queued',attempts=0,error=NULL,available_at=now()
            WHERE owner=$1 AND id=$2 AND pipeline_version=$3 AND status IN ('error','denied')
              AND NOT EXISTS(SELECT 1 FROM deleted_assets d WHERE d.owner=jobs.owner AND d.asset_id=jobs.asset_id)
            """, ct, owner, id, Pipeline.Version) == 1;
    }

    public async Task<FaceJob?> JobAsync(string owner, Guid id, CancellationToken ct)
    {
        await using var c = await data.OpenConnectionAsync(ct);
        await using var command = Command(c, $"""
            SELECT {JobColumns} FROM jobs j WHERE owner=$1 AND id=$2
              AND NOT EXISTS(SELECT 1 FROM deleted_assets d WHERE d.owner=j.owner AND d.asset_id=j.asset_id)
            """, owner, id);
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? ReadJob(reader) : null;
    }

    private static Person ReadPerson(NpgsqlDataReader r) => new(r.GetGuid(0), r.IsDBNull(1) ? null : r.GetString(1),
        r.GetFieldValue<string[]>(2), r.IsDBNull(3) ? null : r.GetGuid(3));

    public async Task<IReadOnlyList<Person>> PeopleAsync(string owner, Guid? after, int limit, string? name, CancellationToken ct)
    {
        await using var c = await data.OpenConnectionAsync(ct);
        await using var command = Command(c, """
            SELECT id,name,aliases,redirect_id FROM people WHERE owner=$1 AND ($2::uuid IS NULL OR id>$2)
            AND redirect_id IS NULL
            AND ($4::text IS NULL OR EXISTS(
                SELECT 1 FROM people labels WHERE labels.owner=$1 AND resolve_person(labels.owner,labels.id)=people.id
                AND (strpos(lower(labels.name),lower($4))>0
                    OR EXISTS(SELECT 1 FROM unnest(labels.aliases) a WHERE strpos(lower(a),lower($4))>0))))
            ORDER BY id LIMIT $3
            """, owner, after, limit, name);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var rows = new List<Person>();
        while (await reader.ReadAsync(ct)) rows.Add(ReadPerson(reader));
        return rows;
    }

    public async Task<Person?> PersonAsync(string owner, Guid id, CancellationToken ct)
    {
        await using var c = await data.OpenConnectionAsync(ct);
        await using var command = Command(c, "SELECT id,name,aliases,redirect_id FROM people WHERE owner=$1 AND id=$2", owner, id);
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? ReadPerson(reader) : null;
    }

    private static Task<int> Audit(NpgsqlConnection c, string owner, string kind, Guid subject, Guid? target, CancellationToken ct, object? details = null) =>
        Execute(c, "INSERT INTO corrections(id,owner,kind,subject_id,target_id,details) VALUES($1,$2,$3,$4,$5,$6::jsonb)",
            ct, Guid.NewGuid(), owner, kind, subject, target, JsonSerializer.Serialize(details ?? new { }));

    public async Task<bool> NameAsync(string owner, Guid id, NameRequest request, CancellationToken ct)
    {
        await using var c = await data.OpenConnectionAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        await Lock(c, owner, ct);
        if (await Execute(c, "UPDATE people SET name=$1,aliases=$2 WHERE owner=$3 AND id=$4", ct,
            request.Name, request.Aliases ?? [], owner, id) != 1) return false;
        await Audit(c, owner, "name", id, null, ct, request);
        await tx.CommitAsync(ct);
        return true;
    }

    public async Task<bool> MergeAsync(string owner, Guid source, Guid? target, CancellationToken ct)
    {
        await using var c = await data.OpenConnectionAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        await Lock(c, owner, ct);
        var root = target is null ? null : await ScalarId(c, "SELECT resolve_person($1,$2)", ct, owner, target);
        if (target is not null && (root is null || root == source)) return false;
        if (root is not null && await ScalarId(c, """
            WITH RECURSIVE incoming AS (
              SELECT id,0 depth FROM people WHERE owner=$1 AND id=$2
              UNION ALL SELECT p.id,i.depth+1 FROM people p JOIN incoming i ON p.redirect_id=i.id
              WHERE p.owner=$1 AND i.depth<32)
            SELECT id FROM incoming WHERE depth=32 LIMIT 1
            """, ct, owner, source) is not null) return false;
        if (root is not null && await ScalarId(c, """
            SELECT person_id FROM negative_matches WHERE owner=$1 AND
             ((resolve_person(owner,person_id)=$2 AND resolve_person(owner,other_id)=$3) OR
              (resolve_person(owner,person_id)=$3 AND resolve_person(owner,other_id)=$2)) LIMIT 1
            """, ct, owner, source, root) is not null) return false;
        if (await Execute(c, """
            UPDATE people SET redirect_id=$1 WHERE owner=$2 AND id=$3
            AND (($1::uuid IS NULL AND redirect_id IS NOT NULL) OR ($1::uuid IS NOT NULL AND redirect_id IS NULL))
            """, ct, root, owner, source) != 1) return false;
        if (root is not null)
            await Execute(c, """
                UPDATE people target SET name=source.name
                FROM people source WHERE target.owner=$1 AND target.id=$2
                AND source.owner=target.owner AND source.id=$3 AND target.name IS NULL AND source.name IS NOT NULL
                """, ct, owner, root, source);
        await Audit(c, owner, target is null ? "unmerge" : "merge", source, root, ct);
        await tx.CommitAsync(ct);
        return true;
    }

    public async Task<bool> AssignAsync(string owner, Guid faceId, AssignmentRequest request, CancellationToken ct)
    {
        await using var c = await data.OpenConnectionAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        await Lock(c, owner, ct);
        if (await ScalarId(c, "SELECT id FROM face_tracks WHERE owner=$1 AND id=$2", ct, owner, faceId) is null) return false;
        Guid? target = request.PersonId;
        if (request.NewPerson)
        {
            target = Guid.NewGuid();
            await Execute(c, "INSERT INTO people(id,owner) VALUES($1,$2)", ct, target, owner);
        }
        else if (target is not null)
        {
            target = await ScalarId(c, "SELECT resolve_person($1,$2)", ct, owner, target);
            if (target is null) return false;
        }
        var previousPeople = new HashSet<Guid>();
        var excludedPeople = new HashSet<Guid>();
        await using (var prev = Command(c, """
            SELECT t.manual_override, t.manual_person_id,
                   CASE WHEN a.observation_id IS NOT NULL THEN a.person_id ELSE o.generated_person_id END
            FROM face_tracks t
            LEFT JOIN observations o ON o.track_id=t.id AND o.owner=t.owner
            LEFT JOIN auto_cluster_assignments a ON a.observation_id=o.id
            WHERE t.owner=$1 AND t.id=$2
            """, owner, faceId))
        await using (var reader = await prev.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct))
            {
                var manual = reader.IsDBNull(1) ? (Guid?)null : reader.GetGuid(1);
                var generated = reader.IsDBNull(2) ? (Guid?)null : reader.GetGuid(2);
                var current = reader.GetBoolean(0) ? manual : generated;
                if (current is Guid pid) previousPeople.Add(pid);
                if (generated is Guid gid && gid != target) excludedPeople.Add(gid);
                if (reader.GetBoolean(0) && manual is Guid mid && mid != target) excludedPeople.Add(mid);
            }
        foreach (var excluded in excludedPeople)
            await Execute(c, """
                INSERT INTO track_exclusions(owner,track_id,person_id) VALUES($1,$2,$3)
                ON CONFLICT DO NOTHING
                """, ct, owner, faceId, excluded);
        if (target is Guid assigned)
            await Execute(c, """
                DELETE FROM track_exclusions WHERE owner=$1 AND track_id=$2
                AND resolve_person(owner,person_id)=$3
                """, ct, owner, faceId, assigned);
        await Execute(c, "UPDATE face_tracks SET manual_override=true,manual_person_id=$1 WHERE owner=$2 AND id=$3", ct, target, owner, faceId);
        if (target is Guid targetPerson) previousPeople.Add(targetPerson);
        foreach (var personId in previousPeople)
            await index.RecomputePersonAsync(c, owner, Pipeline.Version, personId, ct);
        await Audit(c, owner, request.NewPerson ? "split" : "assign", faceId, target, ct);
        await tx.CommitAsync(ct);
        return true;
    }

    public async Task<bool> NegativeAsync(string owner, Guid personId, Guid otherId, CancellationToken ct)
    {
        await using var c = await data.OpenConnectionAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        await Lock(c, owner, ct);
        var first = await ScalarId(c, "SELECT resolve_person($1,$2)", ct, owner, personId);
        var second = await ScalarId(c, "SELECT resolve_person($1,$2)", ct, owner, otherId);
        if (first is null || second is null || first == second) return false;
        await Execute(c, """
            INSERT INTO negative_matches(owner,person_id,other_id) VALUES($1,$2,$3),($1,$3,$2) ON CONFLICT DO NOTHING
            """, ct, owner, personId, otherId);
        await Audit(c, owner, "negative", personId, otherId, ct);
        await tx.CommitAsync(ct);
        return true;
    }

    public async Task<bool> RemoveNegativeAsync(string owner, Guid personId, Guid otherId, CancellationToken ct)
    {
        await using var c = await data.OpenConnectionAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        await Lock(c, owner, ct);
        if (await Execute(c, """
            DELETE FROM negative_matches WHERE owner=$1 AND
              ((person_id=$2 AND other_id=$3) OR (person_id=$3 AND other_id=$2))
            """, ct, owner, personId, otherId) == 0) return false;
        await Audit(c, owner, "negative_removed", personId, otherId, ct);
        await tx.CommitAsync(ct);
        return true;
    }

    private const string VisibleFaces = """
        SELECT t.id,t.asset_id,
          resolve_person(o.owner,
            CASE WHEN t.manual_override THEN t.manual_person_id
                 WHEN a.observation_id IS NOT NULL THEN a.person_id
                 ELSE o.generated_person_id END) person,
          o.x,o.y,o.width,o.height,o.quality,j.source_sha256,o.model_version,o.preprocess_version,o.image_width,o.image_height,
          o.quality_score,o.embedding_norm,o.pose_score
        FROM observations o
        JOIN face_tracks t ON t.id=o.track_id
        JOIN jobs j ON j.id=o.job_id
        LEFT JOIN auto_cluster_assignments a ON a.observation_id=o.id
        WHERE o.owner=$1 AND j.pipeline_version=$2 AND j.status='complete'
        """;

    public async Task<IReadOnlyList<Face>> FacesAsync(string owner, Guid? assetId, Guid? personId, Guid? after, int limit,
        CancellationToken ct, bool? unclustered = null)
    {
        await using var c = await data.OpenConnectionAsync(ct);
        await using var command = Command(c, $"""
            WITH visible AS ({VisibleFaces}) SELECT * FROM visible
            WHERE ($3::uuid IS NULL OR asset_id=$3) AND ($4::uuid IS NULL OR person=resolve_person($1,$4))
              AND ($7::boolean IS NULL OR ($7 AND person IS NULL) OR (NOT $7 AND person IS NOT NULL))
              AND ($5::uuid IS NULL OR id>$5) ORDER BY id LIMIT $6
            """, owner, Pipeline.Version, assetId, personId, after, limit, unclustered);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var rows = new List<Face>();
        while (await reader.ReadAsync(ct))
            rows.Add(new(reader.GetGuid(0), reader.GetGuid(1), reader.IsDBNull(2) ? null : reader.GetGuid(2),
                reader.GetDouble(3), reader.GetDouble(4), reader.GetDouble(5), reader.GetDouble(6), reader.GetString(7),
                reader.GetString(8), reader.GetString(9), reader.GetString(10), reader.GetInt32(11), reader.GetInt32(12),
                reader.GetDouble(13), reader.IsDBNull(14) ? null : reader.GetDouble(14),
                reader.IsDBNull(15) ? null : reader.GetDouble(15)));
        return rows;
    }

    public async Task<IReadOnlyList<Guid>> AssetsAsync(string owner, Guid personId, Guid? after, int limit, CancellationToken ct)
    {
        await using var c = await data.OpenConnectionAsync(ct);
        await using var command = Command(c, $"""
            WITH visible AS ({VisibleFaces}) SELECT DISTINCT asset_id FROM visible
            WHERE person=resolve_person($1,$3) AND ($4::uuid IS NULL OR asset_id>$4) ORDER BY asset_id LIMIT $5
            """, owner, Pipeline.Version, personId, after, limit);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var rows = new List<Guid>();
        while (await reader.ReadAsync(ct)) rows.Add(reader.GetGuid(0));
        return rows;
    }

    public async Task<IReadOnlyList<Correction>> CorrectionsAsync(string owner, Guid? after, int limit, CancellationToken ct)
    {
        await using var c = await data.OpenConnectionAsync(ct);
        await using var command = Command(c, """
            SELECT id,kind,subject_id,target_id,created_at FROM corrections
            WHERE owner=$1 AND ($2::uuid IS NULL OR id>$2) ORDER BY id LIMIT $3
            """, owner, after, limit);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var rows = new List<Correction>();
        while (await reader.ReadAsync(ct))
            rows.Add(new(reader.GetGuid(0), reader.GetString(1), reader.GetGuid(2), reader.IsDBNull(3) ? null : reader.GetGuid(3),
                reader.GetFieldValue<DateTimeOffset>(4)));
        return rows;
    }
}
