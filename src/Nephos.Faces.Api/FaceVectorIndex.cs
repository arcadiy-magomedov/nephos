using Npgsql;

namespace Nephos.Faces.Api;

public sealed record FaceMatchCandidate(Guid PersonId, Guid RootId, float[] Vector);

/// <summary>
/// Vector-retrieval boundary for face clustering. Backed by multi-prototype sub-centroids
/// in PostgreSQL (up to K=6 512-D prototypes per unmerged person); swappable for
/// pgvector/VectorChord or an external vector service.
/// </summary>
public interface IFaceVectorIndex
{
    Task<IReadOnlyList<FaceMatchCandidate>> SearchCandidatesAsync(
        NpgsqlConnection connection, string owner, string pipelineVersion, float[] query, CancellationToken ct);
    Task RecomputePersonAsync(
        NpgsqlConnection connection, string owner, string pipelineVersion, Guid personId, CancellationToken ct);
}

public sealed class PostgresCentroidVectorIndex : IFaceVectorIndex
{
    private const int CandidateLimit = 64;
    private const int RepresentativesPerPerson = 12;

    public async Task<IReadOnlyList<FaceMatchCandidate>> SearchCandidatesAsync(
        NpgsqlConnection connection, string owner, string pipelineVersion, float[] query, CancellationToken ct)
    {
        var bestByPerson = await ReadPrototypeScoresAsync(connection, owner, pipelineVersion, query, ct);

        // Self-heal once if prototypes have not yet been populated for pre-existing people of this owner.
        if (bestByPerson.Count == 0)
        {
            await BackfillOwnerAsync(connection, owner, pipelineVersion, ct);
            bestByPerson = await ReadPrototypeScoresAsync(connection, owner, pipelineVersion, query, ct);
            if (bestByPerson.Count == 0) return [];
        }

        var topPeople = bestByPerson
            .OrderByDescending(kv => kv.Value)
            .Take(CandidateLimit)
            .Select(kv => kv.Key)
            .ToArray();
        if (topPeople.Length == 0) return [];

        var results = new List<FaceMatchCandidate>();
        // Expand merged groups so all unmerged source clusters under a top candidate root are evaluated accurately.
        await using (var cmd = new NpgsqlCommand("""
            WITH top_roots AS (
                SELECT DISTINCT resolve_person($1, p) AS root FROM unnest($3::uuid[]) AS p
            ),
            group_people AS (
                SELECT id AS person_id, resolve_person($1, id) AS root
                FROM people WHERE owner=$1 AND resolve_person($1, id) IN (SELECT root FROM top_roots)
            ),
            candidates AS (
                SELECT CASE WHEN t.manual_override THEN t.manual_person_id
                            WHEN a.observation_id IS NOT NULL THEN a.person_id
                            ELSE o.generated_person_id END AS person,
                       o.embedding, o.quality, o.quality_score, o.confidence, j.created_at, o.id
                FROM observations o
                JOIN jobs j ON j.id=o.job_id
                JOIN face_tracks t ON t.id=o.track_id
                LEFT JOIN auto_cluster_assignments a ON a.observation_id=o.id
                WHERE o.owner=$1 AND j.pipeline_version=$2 AND j.status='complete' AND o.embedding IS NOT NULL
                  AND (o.quality='anchor' OR t.manual_override)
            ),
            scoped AS (
                SELECT c.person, gp.root, c.embedding,
                       row_number() OVER (
                           PARTITION BY c.person
                           ORDER BY c.quality_score DESC, c.confidence DESC, c.created_at DESC, c.id DESC
                       ) AS pos
                FROM candidates c JOIN group_people gp ON gp.person_id=c.person
            )
            SELECT person, root, embedding FROM scoped WHERE pos <= $4
            """, connection))
        {
            cmd.Parameters.AddWithValue(owner);
            cmd.Parameters.AddWithValue(pipelineVersion);
            cmd.Parameters.AddWithValue(topPeople);
            cmd.Parameters.AddWithValue(RepresentativesPerPerson);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                results.Add(new(reader.GetGuid(0), reader.GetGuid(1), reader.GetFieldValue<float[]>(2)));
        }
        return results;
    }

    private static async Task<Dictionary<Guid, double>> ReadPrototypeScoresAsync(
        NpgsqlConnection connection, string owner, string pipelineVersion, float[] query, CancellationToken ct)
    {
        var bestByPerson = new Dictionary<Guid, double>();
        await using var cmd = new NpgsqlCommand("""
            SELECT person_id, vector FROM person_prototypes
            WHERE owner=$1 AND pipeline_version=$2
            """, connection);
        cmd.Parameters.AddWithValue(owner);
        cmd.Parameters.AddWithValue(pipelineVersion);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var personId = reader.GetGuid(0);
            var score = Clustering.Similarity(query, reader.GetFieldValue<float[]>(1));
            if (!bestByPerson.TryGetValue(personId, out var existing) || score > existing)
                bestByPerson[personId] = score;
        }
        return bestByPerson;
    }

    public async Task RecomputePersonAsync(
        NpgsqlConnection connection, string owner, string pipelineVersion, Guid personId, CancellationToken ct)
    {
        var anchors = new List<(float[] Vector, double Weight)>();
        var fallbacks = new List<(float[] Vector, double Weight)>();
        await using (var cmd = new NpgsqlCommand("""
            SELECT o.embedding, o.quality, o.quality_score, t.manual_override
            FROM observations o
            JOIN jobs j ON j.id=o.job_id
            JOIN face_tracks t ON t.id=o.track_id
            LEFT JOIN auto_cluster_assignments a ON a.observation_id=o.id
            WHERE o.owner=$1 AND j.pipeline_version=$2 AND j.status='complete' AND o.embedding IS NOT NULL
              AND (CASE WHEN t.manual_override THEN t.manual_person_id
                        WHEN a.observation_id IS NOT NULL THEN a.person_id
                        ELSE o.generated_person_id END) = $3
            ORDER BY (o.quality='anchor' OR t.manual_override) DESC,
                     o.quality_score DESC, o.confidence DESC, j.created_at DESC, o.id DESC
            LIMIT 512
            """, connection))
        {
            cmd.Parameters.AddWithValue(owner);
            cmd.Parameters.AddWithValue(pipelineVersion);
            cmd.Parameters.AddWithValue(personId);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var vec = reader.GetFieldValue<float[]>(0);
                if (vec.Length != Pipeline.EmbeddingDim) continue;
                var quality = reader.GetString(1);
                var score = Math.Max(0.1, reader.GetDouble(2));
                var manual = reader.GetBoolean(3);
                if (quality == "anchor" || manual) anchors.Add((vec, score));
                else fallbacks.Add((vec, score));
            }
        }

        var source = anchors.Count > 0 ? anchors : fallbacks;
        await using (var delete = new NpgsqlCommand("""
            DELETE FROM person_prototypes WHERE owner=$1 AND pipeline_version=$2 AND person_id=$3
            """, connection))
        {
            delete.Parameters.AddWithValue(owner);
            delete.Parameters.AddWithValue(pipelineVersion);
            delete.Parameters.AddWithValue(personId);
            await delete.ExecuteNonQueryAsync(ct);
        }

        if (source.Count == 0) return;

        var prototypes = Clustering.BuildPrototypes(source, Pipeline.MaxPrototypesPerPerson);
        for (var i = 0; i < prototypes.Count; i++)
        {
            await using var insert = new NpgsqlCommand("""
                INSERT INTO person_prototypes(owner, pipeline_version, person_id, prototype_index, vector, member_count, updated_at)
                VALUES($1, $2, $3, $4, $5, $6, now())
                """, connection);
            insert.Parameters.AddWithValue(owner);
            insert.Parameters.AddWithValue(pipelineVersion);
            insert.Parameters.AddWithValue(personId);
            insert.Parameters.AddWithValue(i);
            insert.Parameters.AddWithValue(prototypes[i].Vector);
            insert.Parameters.AddWithValue(prototypes[i].MemberCount);
            await insert.ExecuteNonQueryAsync(ct);
        }
    }

    private async Task BackfillOwnerAsync(
        NpgsqlConnection connection, string owner, string pipelineVersion, CancellationToken ct)
    {
        var people = new List<Guid>();
        await using (var cmd = new NpgsqlCommand("""
            SELECT DISTINCT CASE WHEN t.manual_override THEN t.manual_person_id
                                 WHEN a.observation_id IS NOT NULL THEN a.person_id
                                 ELSE o.generated_person_id END AS person_id
            FROM observations o
            JOIN jobs j ON j.id=o.job_id
            JOIN face_tracks t ON t.id=o.track_id
            LEFT JOIN auto_cluster_assignments a ON a.observation_id=o.id
            WHERE o.owner=$1 AND j.pipeline_version=$2 AND j.status='complete' AND o.embedding IS NOT NULL
            """, connection))
        {
            cmd.Parameters.AddWithValue(owner);
            cmd.Parameters.AddWithValue(pipelineVersion);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                if (!reader.IsDBNull(0)) people.Add(reader.GetGuid(0));
        }
        foreach (var personId in people)
            await RecomputePersonAsync(connection, owner, pipelineVersion, personId, ct);
    }
}
