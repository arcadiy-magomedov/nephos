using Nephos.Faces.Api;

namespace Nephos.Faces.Tests;

public sealed class ClusteringTests
{
    [Fact]
    public void CosineRequiresFinite512DimensionalVectors()
    {
        var a = new float[Pipeline.EmbeddingDim]; a[0] = 1;
        var b = new float[Pipeline.EmbeddingDim]; b[1] = 1;
        Assert.Equal(1, Clustering.Similarity(a, a), 8);
        Assert.Equal(0, Clustering.Similarity(a, b), 8);
        Assert.Equal(-1, Clustering.Similarity(new float[128], a));
        Assert.Equal(-1, Clustering.Similarity([], a));
        b[0] = float.NaN;
        Assert.Equal(-1, Clustering.Similarity(a, b));
    }

    [Fact]
    public void RejectsWrongVersionsHashesCoordinatesAndMalformedVectors()
    {
        var job = new FaceJob(Guid.NewGuid(), "owner", Guid.NewGuid(), new string('a', 64), Pipeline.Version, "running", 1, null, Guid.NewGuid());
        var vector = new float[Pipeline.EmbeddingDim]; vector[0] = 1;
        var face = new Detection(0.1, 0.1, 0.4, 0.4, 0.92, "anchor", vector, 0.85, 23.5, 0.91);
        var result = new InferenceResult(Pipeline.Model, Pipeline.Preprocess, job.SourceSha256, 200, 300, "exif-normalized", [face]);
        Clustering.Validate(result, job);
        Clustering.Validate(result with { Width = 6048, Height = 8064 }, job);
        Clustering.Validate(result with { Faces = [face with { Quality = "usable", Confidence = 0.55 }] }, job);
        Clustering.Validate(result with { Faces = [face with { Quality = "low_quality", Embedding = null }] }, job);
        Clustering.Validate(result with { Faces = [face with { Quality = "too_small", Embedding = null }] }, job);
        Assert.Throws<InvalidDataException>(() => Clustering.Validate(result with { Width = 9000, Height = 8000 }, job));
        Assert.Throws<InvalidDataException>(() => Clustering.Validate(result with { ModelVersion = "other" }, job));
        Assert.Throws<InvalidDataException>(() => Clustering.Validate(result with { SourceSha256 = new string('b', 64) }, job));
        Assert.Throws<InvalidDataException>(() => Clustering.Validate(result with { Faces = [face with { X = 0.9 }] }, job));
        Assert.Throws<InvalidDataException>(() => Clustering.Validate(result with { Faces = [face with { Embedding = [1] }] }, job));
        Assert.Throws<InvalidDataException>(() => Clustering.Validate(result with { Faces = [face with { Confidence = 0.49 }] }, job));
        Assert.Throws<InvalidDataException>(() => Clustering.Validate(result with { Faces = [face with { Quality = "anchor", Embedding = null }] }, job));
        Assert.Throws<InvalidDataException>(() => Clustering.Validate(result with { Faces = [face with { Quality = "too_small", Embedding = vector }] }, job));
        Assert.Throws<InvalidDataException>(() => Clustering.Validate(result with { Faces = [face with { QualityScore = 1.5 }] }, job));
        Assert.Throws<InvalidDataException>(() => Clustering.Validate(result with { CoordinateSpace = "raw" }, job));
    }

    [Fact]
    public void MultiPrototypeBuilderPreservesDistinctAgingErasUpToCap()
    {
        var eraA = new float[Pipeline.EmbeddingDim]; eraA[0] = 1;
        var eraB = new float[Pipeline.EmbeddingDim]; eraB[1] = 1;
        var items = new List<(float[], double)>
        {
            (eraA, 0.9), (eraA, 0.85), (eraB, 0.88), (eraB, 0.82)
        };
        var prototypes = Clustering.BuildPrototypes(items, maxPrototypes: 6);
        Assert.Equal(2, prototypes.Count);
        Assert.Contains(prototypes, p => Clustering.Similarity(p.Vector, eraA) > 0.99);
        Assert.Contains(prototypes, p => Clustering.Similarity(p.Vector, eraB) > 0.99);
    }
}
