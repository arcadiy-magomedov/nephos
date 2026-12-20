namespace Nephos.Faces.Api;

public sealed record PersonPrototype(float[] Vector, int MemberCount);

public static class Clustering
{
    public static double Similarity(float[] left, float[] right)
    {
        if (left.Length != Pipeline.EmbeddingDim || right.Length != Pipeline.EmbeddingDim) return -1;
        double dot = 0, a = 0, b = 0;
        for (var i = 0; i < left.Length; i++)
        {
            if (!float.IsFinite(left[i]) || !float.IsFinite(right[i])) return -1;
            dot += left[i] * right[i]; a += left[i] * left[i]; b += right[i] * right[i];
        }
        return a > 0 && b > 0 ? dot / Math.Sqrt(a * b) : -1;
    }

    public static double Intersection(double x, double y, double w, double h, Detection face)
    {
        var area = Math.Max(0, Math.Min(x + w, face.X + face.Width) - Math.Max(x, face.X)) *
                   Math.Max(0, Math.Min(y + h, face.Y + face.Height) - Math.Max(y, face.Y));
        return area / (w * h + face.Width * face.Height - area);
    }

    public static void Validate(InferenceResult result, FaceJob job)
    {
        if (job.PipelineVersion != Pipeline.Version || result.ModelVersion != Pipeline.Model ||
            result.PreprocessVersion != Pipeline.Preprocess || result.SourceSha256 != job.SourceSha256 ||
            result.CoordinateSpace != "exif-normalized" || result.Width <= 0 || result.Height <= 0 ||
            (long)result.Width * result.Height > 64_000_000 || result.Faces.Length > 64)
            throw new InvalidDataException("invalid_provenance");
        foreach (var face in result.Faces)
        {
            var hasEmbedding = face.Quality is "anchor" or "usable";
            if (!double.IsFinite(face.X + face.Y + face.Width + face.Height + face.Confidence + face.QualityScore) ||
                face.X < 0 || face.Y < 0 || face.Width <= 0 || face.Height <= 0 ||
                face.X + face.Width > 1.00001 || face.Y + face.Height > 1.00001 ||
                face.Confidence is < 0.50 or > 1 ||
                face.QualityScore is < 0 or > 1 ||
                face.Quality is not ("anchor" or "usable" or "low_quality" or "too_small") ||
                hasEmbedding != (face.Embedding is not null) ||
                (face.EmbeddingNorm is { } n && (!double.IsFinite(n) || n <= 0)) ||
                (face.PoseScore is { } p && (!double.IsFinite(p) || p is < 0 or > 1)) ||
                (face.Embedding is { } e && Similarity(e, e) < 0.999))
                throw new InvalidDataException("invalid_detection");
        }
    }

    /// <summary>
    /// Builds up to <paramref name="maxPrototypes"/> distinct unit-normalized sub-centroids
    /// from quality-ordered embeddings so multiple age/pose/lighting appearances survive without
    /// averaging into one degraded vector.
    /// </summary>
    public static IReadOnlyList<PersonPrototype> BuildPrototypes(
        IReadOnlyList<(float[] Vector, double Weight)> items,
        int maxPrototypes = Pipeline.MaxPrototypesPerPerson,
        double seedSplitThreshold = 0.68)
    {
        var valid = items.Where(x => x.Vector.Length == Pipeline.EmbeddingDim).ToArray();
        if (valid.Length == 0 || maxPrototypes < 1) return [];

        var centers = new List<float[]> { (float[])valid[0].Vector.Clone() };
        // Farthest-distinct seeding: add a new prototype whenever an observation diverges from all current eras.
        while (centers.Count < maxPrototypes)
        {
            var bestIndex = -1;
            var lowestMaxSim = double.PositiveInfinity;
            for (var i = 0; i < valid.Length; i++)
            {
                var maxSim = double.NegativeInfinity;
                foreach (var center in centers)
                {
                    var sim = Similarity(valid[i].Vector, center);
                    if (sim > maxSim) maxSim = sim;
                }
                if (maxSim < seedSplitThreshold && maxSim < lowestMaxSim)
                {
                    lowestMaxSim = maxSim;
                    bestIndex = i;
                }
            }
            if (bestIndex < 0) break;
            centers.Add((float[])valid[bestIndex].Vector.Clone());
        }

        // Three deterministic spherical K-means refinement passes weighted by observation quality.
        var assignments = new int[valid.Length];
        for (var iteration = 0; iteration < 3; iteration++)
        {
            for (var i = 0; i < valid.Length; i++)
            {
                var bestCluster = 0;
                var bestSim = double.NegativeInfinity;
                for (var c = 0; c < centers.Count; c++)
                {
                    var sim = Similarity(valid[i].Vector, centers[c]);
                    if (sim > bestSim) { bestSim = sim; bestCluster = c; }
                }
                assignments[i] = bestCluster;
            }
            var sums = new double[centers.Count][];
            for (var c = 0; c < centers.Count; c++) sums[c] = new double[Pipeline.EmbeddingDim];
            var counts = new int[centers.Count];
            for (var i = 0; i < valid.Length; i++)
            {
                var cluster = assignments[i];
                counts[cluster]++;
                var weight = Math.Max(0.1, valid[i].Weight);
                var vec = valid[i].Vector;
                var sum = sums[cluster];
                for (var d = 0; d < Pipeline.EmbeddingDim; d++) sum[d] += vec[d] * weight;
            }
            for (var c = 0; c < centers.Count; c++)
            {
                if (counts[c] == 0) continue;
                var normalized = Normalize(sums[c]);
                if (normalized is not null) centers[c] = normalized;
            }
        }

        var finalCounts = new int[centers.Count];
        for (var i = 0; i < valid.Length; i++) finalCounts[assignments[i]]++;
        var result = new List<PersonPrototype>();
        for (var c = 0; c < centers.Count; c++)
            if (finalCounts[c] > 0) result.Add(new(centers[c], finalCounts[c]));
        return result.OrderByDescending(p => p.MemberCount).ToArray();
    }

    public static float[]? Normalize(double[] sum)
    {
        if (sum.Length != Pipeline.EmbeddingDim) return null;
        double normSq = 0;
        for (var i = 0; i < sum.Length; i++) normSq += sum[i] * sum[i];
        var norm = Math.Sqrt(normSq);
        if (norm <= 0 || !double.IsFinite(norm)) return null;
        var unit = new float[sum.Length];
        for (var i = 0; i < sum.Length; i++) unit[i] = (float)(sum[i] / norm);
        return unit;
    }
}
