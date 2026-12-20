using Nephos.Faces.Api;

namespace Nephos.Faces.Tests;

public sealed class ConstrainedGraphClustererTests
{
    private static float[] UnitAxis(int axis)
    {
        var vec = new float[Pipeline.EmbeddingDim];
        vec[axis] = 1f;
        return vec;
    }

    private static float[] Blend(int axisA, double weightA, int axisB, double weightB)
    {
        var vec = new float[Pipeline.EmbeddingDim];
        var norm = Math.Sqrt(weightA * weightA + weightB * weightB);
        vec[axisA] = (float)(weightA / norm);
        vec[axisB] = (float)(weightB / norm);
        return vec;
    }

    private static ClusterNode Node(
        float[] embedding,
        Guid? assetId = null,
        bool isAnchor = true,
        Guid? pinnedPersonId = null,
        Guid? pinnedRootId = null,
        Guid? currentAutoPersonId = null,
        HashSet<Guid>? excludedRoots = null) => new(
            Guid.NewGuid(),
            Guid.NewGuid(),
            assetId ?? Guid.NewGuid(),
            embedding,
            isAnchor,
            isAnchor ? 0.9 : 0.4,
            pinnedPersonId,
            pinnedRootId ?? pinnedPersonId,
            currentAutoPersonId,
            excludedRoots ?? []);

    [Fact]
    public void SuppressesIsolatedStrangersWhileClusteringRecurringPeople()
    {
        var a1 = Node(UnitAxis(0));
        var a2 = Node(Blend(0, 0.95, 1, 0.31));
        var stranger = Node(UnitAxis(5));

        var plan = ConstrainedGraphClusterer.Cluster([a1, a2, stranger], new HashSet<(Guid, Guid)>());

        Assert.Equal(1, plan.NewPeopleCount);
        Assert.Equal(1, plan.UnclusteredCount);
        var byObs = plan.Assignments.ToDictionary(x => x.ObservationId, x => x.AssignedPersonId);
        Assert.NotNull(byObs[a1.ObservationId]);
        Assert.Equal(byObs[a1.ObservationId], byObs[a2.ObservationId]);
        Assert.Null(byObs[stranger.ObservationId]);
    }

    [Fact]
    public void SamePhotoDetectionsNeverClusterTogetherEvenWhenIdentical()
    {
        var sharedPhoto = Guid.NewGuid();
        var twinLeft = Node(UnitAxis(0), assetId: sharedPhoto);
        var twinRight = Node(UnitAxis(0), assetId: sharedPhoto);

        var plan = ConstrainedGraphClusterer.Cluster([twinLeft, twinRight], new HashSet<(Guid, Guid)>());

        Assert.Equal(0, plan.NewPeopleCount);
        Assert.Equal(2, plan.UnclusteredCount);
        Assert.All(plan.Assignments, a => Assert.Null(a.AssignedPersonId));
    }

    [Fact]
    public void HonorsPinnedMustLinkNegativeCannotLinkAndTrackExclusions()
    {
        var rootA = Guid.NewGuid();
        var rootB = Guid.NewGuid();
        var pinnedA = Node(UnitAxis(0), pinnedPersonId: rootA, pinnedRootId: rootA);
        var pinnedB = Node(UnitAxis(0), pinnedPersonId: rootB, pinnedRootId: rootB);
        var excludedFromA = Node(UnitAxis(0), excludedRoots: [rootA]);

        var negatives = new HashSet<(Guid, Guid)> { (rootA, rootB) };
        var plan = ConstrainedGraphClusterer.Cluster([pinnedA, pinnedB, excludedFromA], negatives);

        var byObs = plan.Assignments.ToDictionary(x => x.ObservationId, x => x.AssignedPersonId);
        Assert.Equal(rootA, byObs[pinnedA.ObservationId]);
        Assert.Equal(rootB, byObs[pinnedB.ObservationId]);
        Assert.Equal(rootB, byObs[excludedFromA.ObservationId]);
    }

    [Fact]
    public void UsableFacesAttachToMatchingAnchorsButCannotSeedStrangerClusters()
    {
        var u1 = Node(UnitAxis(3), isAnchor: false);
        var u2 = Node(UnitAxis(3), isAnchor: false);
        var a1 = Node(UnitAxis(4), isAnchor: true);
        var a2 = Node(UnitAxis(4), isAnchor: true);
        var uMatch = Node(Blend(4, 0.9, 5, 0.43), isAnchor: false); // cos ~0.90 >= 0.48

        var plan = ConstrainedGraphClusterer.Cluster([u1, u2, a1, a2, uMatch], new HashSet<(Guid, Guid)>());
        var byObs = plan.Assignments.ToDictionary(x => x.ObservationId, x => x.AssignedPersonId);

        Assert.Null(byObs[u1.ObservationId]);
        Assert.Null(byObs[u2.ObservationId]);
        Assert.NotNull(byObs[a1.ObservationId]);
        Assert.Equal(byObs[a1.ObservationId], byObs[a2.ObservationId]);
        Assert.Equal(byObs[a1.ObservationId], byObs[uMatch.ObservationId]);
    }

    [Fact]
    public void ReusesExistingAutoClusterIdForStabilityAcrossReclustering()
    {
        var existingId = Guid.NewGuid();
        var a1 = Node(UnitAxis(0), currentAutoPersonId: existingId);
        var a2 = Node(UnitAxis(0), currentAutoPersonId: existingId);
        var a3 = Node(Blend(0, 0.96, 1, 0.28));

        var plan = ConstrainedGraphClusterer.Cluster([a1, a2, a3], new HashSet<(Guid, Guid)>());

        Assert.Equal(0, plan.NewPeopleCount);
        Assert.All(plan.Assignments, a => Assert.Equal(existingId, a.AssignedPersonId));
    }

    [Fact]
    public void MutualTopOnePairAcrossLargeAgeGapClustersViaAroWithoutFalseMergingOthers()
    {
        // Two photos 8 years apart with cos ~0.45 plus an unrelated person on axis 2.
        var aged1 = Node(UnitAxis(0));
        var aged2 = Node(Blend(0, 0.45, 1, Math.Sqrt(1.0 - 0.45 * 0.45)));
        var other1 = Node(UnitAxis(2));
        var other2 = Node(UnitAxis(2));

        var plan = ConstrainedGraphClusterer.Cluster([aged1, aged2, other1, other2], new HashSet<(Guid, Guid)>());
        var byObs = plan.Assignments.ToDictionary(x => x.ObservationId, x => x.AssignedPersonId);

        Assert.Equal(2, plan.NewPeopleCount);
        Assert.Equal(0, plan.UnclusteredCount);
        Assert.NotNull(byObs[aged1.ObservationId]);
        Assert.Equal(byObs[aged1.ObservationId], byObs[aged2.ObservationId]);
        Assert.NotEqual(byObs[aged1.ObservationId], byObs[other1.ObservationId]);
    }

    [Fact]
    public void SplitCommunitiesNeverReuseSameAutoPersonIdOrViolateSamePhotoCannotLink()
    {
        var formerAutoId = Guid.NewGuid();
        var sharedAsset = Guid.NewGuid();
        var a1 = Node(UnitAxis(0), currentAutoPersonId: formerAutoId);
        var a2 = Node(UnitAxis(0), currentAutoPersonId: formerAutoId);
        var a3 = Node(UnitAxis(0), assetId: sharedAsset, currentAutoPersonId: formerAutoId);
        var b1 = Node(UnitAxis(1), currentAutoPersonId: formerAutoId);
        var b2 = Node(UnitAxis(1), currentAutoPersonId: formerAutoId);
        var b3 = Node(UnitAxis(1), assetId: sharedAsset, currentAutoPersonId: formerAutoId);

        var plan = ConstrainedGraphClusterer.Cluster([a1, a2, a3, b1, b2, b3], new HashSet<(Guid, Guid)>());
        var byObs = plan.Assignments.ToDictionary(x => x.ObservationId, x => x.AssignedPersonId);

        Assert.Equal(1, plan.NewPeopleCount);
        Assert.NotNull(byObs[a3.ObservationId]);
        Assert.NotNull(byObs[b3.ObservationId]);
        Assert.NotEqual(byObs[a3.ObservationId], byObs[b3.ObservationId]);
        Assert.Equal(byObs[a1.ObservationId], byObs[a3.ObservationId]);
        Assert.Equal(byObs[b1.ObservationId], byObs[b3.ObservationId]);
    }

    [Fact]
    public void TrackExclusionAgainstUnnamedAutoClusterPreventsReclusteringFromUndoingSplit()
    {
        var autoClusterId = Guid.NewGuid();
        var splitPersonId = Guid.NewGuid();
        var t1 = Node(UnitAxis(0), currentAutoPersonId: autoClusterId);
        var t2 = Node(UnitAxis(0), currentAutoPersonId: autoClusterId);
        var t3 = Node(UnitAxis(0), pinnedPersonId: splitPersonId, pinnedRootId: splitPersonId, excludedRoots: [autoClusterId]);

        var plan = ConstrainedGraphClusterer.Cluster([t1, t2, t3], new HashSet<(Guid, Guid)>());
        var byObs = plan.Assignments.ToDictionary(x => x.ObservationId, x => x.AssignedPersonId);

        Assert.Equal(autoClusterId, byObs[t1.ObservationId]);
        Assert.Equal(autoClusterId, byObs[t2.ObservationId]);
        Assert.Equal(splitPersonId, byObs[t3.ObservationId]);
    }

    [Fact]
    public void UsableFaceAttachesRegardlessOfGuidSortOrderBeyondTopKAnchors()
    {
        var nodes = new List<ClusterNode>();
        for (var i = 1; i <= 35; i++)
            nodes.Add(new(
                new Guid($"00000000-0000-0000-0000-{i:x12}"),
                Guid.NewGuid(),
                Guid.NewGuid(),
                UnitAxis(0),
                IsAnchor: true,
                QualityScore: 0.9,
                PinnedPersonId: null,
                PinnedRootId: null,
                CurrentAutoPersonId: null,
                ExcludedRoots: new HashSet<Guid>()));
        var usableHighGuid = new ClusterNode(
            new Guid("ffffffff-ffff-ffff-ffff-ffffffffffff"),
            Guid.NewGuid(),
            Guid.NewGuid(),
            Blend(0, 0.72, 1, Math.Sqrt(1.0 - 0.72 * 0.72)),
            IsAnchor: false,
            QualityScore: 0.4,
            PinnedPersonId: null,
            PinnedRootId: null,
            CurrentAutoPersonId: null,
            ExcludedRoots: new HashSet<Guid>());
        nodes.Add(usableHighGuid);

        var plan = ConstrainedGraphClusterer.Cluster(nodes, new HashSet<(Guid, Guid)>());
        var byObs = plan.Assignments.ToDictionary(x => x.ObservationId, x => x.AssignedPersonId);

        Assert.Equal(0, plan.UnclusteredCount);
        Assert.NotNull(byObs[usableHighGuid.ObservationId]);
        Assert.Equal(byObs[nodes[0].ObservationId], byObs[usableHighGuid.ObservationId]);
    }
}
