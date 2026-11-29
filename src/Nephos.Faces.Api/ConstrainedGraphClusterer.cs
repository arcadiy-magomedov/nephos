namespace Nephos.Faces.Api;

public sealed record ClusterNode(
    Guid ObservationId,
    Guid TrackId,
    Guid AssetId,
    float[] Embedding,
    bool IsAnchor,
    double QualityScore,
    Guid? PinnedPersonId,
    Guid? PinnedRootId,
    Guid? CurrentAutoPersonId,
    IReadOnlySet<Guid> ExcludedRoots);

public sealed record ClusterAssignment(Guid ObservationId, Guid? AssignedPersonId, bool IsNewPerson);

public sealed record ClusterPlan(
    IReadOnlyList<ClusterAssignment> Assignments,
    int NewPeopleCount,
    int UnclusteredCount);

/// <summary>
/// Deterministic Constrained Approximate Rank-Order (ARO) + Constant Potts Model (CPM) Leiden
/// clustering over 512-D face embeddings. Honors manual pins (must-link), same-photo detections
/// (cannot-link), user negative matches (cannot-link), and per-track exclusions (cannot-link),
/// while suppressing isolated strangers below MinClusterAssets.
/// </summary>
public static class ConstrainedGraphClusterer
{
    private const int KNeighbors = 32;
    private const double MinNeighborCosine = 0.36;
    private const double StrongEdgeCosine = 0.52;
    private const double BridgeEdgeCosine = 0.40;
    private const double MaxAroDistance = 0.55;
    private const double CpmGamma = 0.32;

    public static ClusterPlan Cluster(
        IReadOnlyList<ClusterNode> nodes,
        IReadOnlySet<(Guid Left, Guid Right)> negativeRootPairs,
        int minClusterAssets = Pipeline.MinClusterAssets)
    {
        if (nodes.Count == 0) return new([], 0, 0);
        var ordered = nodes.OrderBy(n => n.ObservationId).ToArray();
        var count = ordered.Length;

        var neighbors = BuildTopKNeighbors(ordered, negativeRootPairs);
        var adjacency = BuildAroGraph(ordered, neighbors);

        // Initialize communities: nodes sharing a PinnedRootId start united (must-link); free nodes start singletons.
        var communityOf = new int[count];
        var pinnedCommunityByRoot = new Dictionary<Guid, int>();
        var nextCommunityId = 0;
        for (var i = 0; i < count; i++)
        {
            if (ordered[i].PinnedRootId is Guid root)
            {
                if (!pinnedCommunityByRoot.TryGetValue(root, out var cid))
                {
                    cid = nextCommunityId++;
                    pinnedCommunityByRoot[root] = cid;
                }
                communityOf[i] = cid;
            }
            else
            {
                communityOf[i] = nextCommunityId++;
            }
        }

        RunConstrainedLeiden(ordered, adjacency, communityOf, negativeRootPairs);
        return Materialize(ordered, adjacency, communityOf, minClusterAssets);
    }

    private static List<(int Neighbor, double Sim)>[] BuildTopKNeighbors(
        ClusterNode[] nodes,
        IReadOnlySet<(Guid Left, Guid Right)> negativeRootPairs)
    {
        var count = nodes.Length;
        var lists = new List<(int Neighbor, double Sim)>[count];
        for (var i = 0; i < count; i++) lists[i] = new List<(int, double)>(KNeighbors + 1);

        for (var i = 0; i < count; i++)
        {
            var ni = nodes[i];
            for (var j = i + 1; j < count; j++)
            {
                var nj = nodes[j];
                if (IsHardCannotLink(ni, nj, negativeRootPairs)) continue;
                var sim = Clustering.Similarity(ni.Embedding, nj.Embedding);
                if (sim < MinNeighborCosine) continue;
                InsertBoundedTopK(lists[i], j, sim);
                InsertBoundedTopK(lists[j], i, sim);
            }
        }
        return lists;
    }

    private static void InsertBoundedTopK(List<(int Neighbor, double Sim)> list, int neighbor, double sim)
    {
        if (list.Count == KNeighbors)
        {
            var last = list[KNeighbors - 1];
            if (sim < last.Sim || (sim == last.Sim && neighbor >= last.Neighbor)) return;
        }
        var pos = list.Count;
        while (pos > 0)
        {
            var prev = list[pos - 1];
            if (sim > prev.Sim || (sim == prev.Sim && neighbor < prev.Neighbor)) pos--;
            else break;
        }
        if (pos < KNeighbors)
        {
            list.Insert(pos, (neighbor, sim));
            if (list.Count > KNeighbors) list.RemoveAt(KNeighbors);
        }
    }

    private static Dictionary<int, double>[] BuildAroGraph(
        ClusterNode[] nodes,
        List<(int Neighbor, double Sim)>[] neighbors)
    {
        var count = nodes.Length;
        var rankLookup = new Dictionary<int, int>[count];
        for (var i = 0; i < count; i++)
        {
            var map = new Dictionary<int, int>(neighbors[i].Count);
            for (var r = 0; r < neighbors[i].Count; r++) map[neighbors[i][r].Neighbor] = r;
            rankLookup[i] = map;
        }

        var adjacency = new Dictionary<int, double>[count];
        for (var i = 0; i < count; i++) adjacency[i] = [];

        for (var u = 0; u < count; u++)
        {
            var nu = nodes[u];
            foreach (var (v, sim) in neighbors[u])
            {
                if (adjacency[u].ContainsKey(v)) continue;
                var nv = nodes[v];
                var uReliable = nu.IsAnchor || nu.PinnedRootId is not null;
                var vReliable = nv.IsAnchor || nv.PinnedRootId is not null;

                // Non-anchor (usable) observations cannot bridge two free faces; they attach only under strict threshold.
                if (!uReliable && !vReliable) continue;
                if (!uReliable || !vReliable)
                {
                    if (sim < Pipeline.UsableThreshold) continue;
                    adjacency[u][v] = sim;
                    adjacency[v][u] = sim;
                    continue;
                }

                var mutual = rankLookup[v].TryGetValue(u, out var rankV);
                var rankU = rankLookup[u][v];
                var aroDist = mutual
                    ? ComputeNormalizedAro(u, v, neighbors[u], rankLookup[v], rankU, neighbors[v], rankLookup[u], rankV)
                    : 1.0;

                var accept = sim >= StrongEdgeCosine || (mutual && sim >= BridgeEdgeCosine && aroDist <= MaxAroDistance);
                if (!accept) continue;

                var weight = sim * (1.0 - 0.35 * aroDist);
                adjacency[u][v] = weight;
                adjacency[v][u] = weight;
            }
        }
        return adjacency;
    }

    private static double ComputeNormalizedAro(
        int nodeU,
        int nodeV,
        List<(int Neighbor, double Sim)> listU,
        Dictionary<int, int> ranksInV,
        int rankOfVInU,
        List<(int Neighbor, double Sim)> listV,
        Dictionary<int, int> ranksInU,
        int rankOfUInV)
    {
        // In Otto-Wang-Jain ARO each node is rank 0 in its own list, so nodeV is present in V's list and nodeU in U's.
        var missUV = 0;
        for (var r = 0; r <= rankOfVInU; r++)
        {
            var n = listU[r].Neighbor;
            if (n != nodeV && !ranksInV.ContainsKey(n)) missUV++;
        }
        var missVU = 0;
        for (var r = 0; r <= rankOfUInV; r++)
        {
            var n = listV[r].Neighbor;
            if (n != nodeU && !ranksInU.ContainsKey(n)) missVU++;
        }
        return (missUV + missVU) / (double)(rankOfVInU + rankOfUInV + 2);
    }

    private static void RunConstrainedLeiden(
        ClusterNode[] nodes,
        Dictionary<int, double>[] adjacency,
        int[] communityOf,
        IReadOnlySet<(Guid Left, Guid Right)> negativeRootPairs)
    {
        var count = nodes.Length;
        var members = new Dictionary<int, HashSet<int>>();
        for (var i = 0; i < count; i++)
        {
            if (!members.TryGetValue(communityOf[i], out var set)) members[communityOf[i]] = set = [];
            set.Add(i);
        }

        // Phase A: Deterministic local moving maximizing CPM objective under hard constraints.
        for (var pass = 0; pass < 20; pass++)
        {
            var moved = false;
            for (var u = 0; u < count; u++)
            {
                if (nodes[u].PinnedRootId is not null || adjacency[u].Count == 0) continue;
                var currentCid = communityOf[u];
                var currentSet = members[currentCid];

                var edgeWeightsByCommunity = new Dictionary<int, double>();
                foreach (var (v, w) in adjacency[u])
                {
                    var targetCid = communityOf[v];
                    edgeWeightsByCommunity[targetCid] = edgeWeightsByCommunity.GetValueOrDefault(targetCid) + w;
                }

                var currentInternalWeight = edgeWeightsByCommunity.GetValueOrDefault(currentCid);
                var currentContribution = currentInternalWeight - CpmGamma * (currentSet.Count - 1);
                var bestCid = currentCid;
                var bestGain = 1e-9;

                foreach (var (targetCid, weightToTarget) in edgeWeightsByCommunity.OrderBy(kv => kv.Key))
                {
                    if (targetCid == currentCid) continue;
                    var targetSet = members[targetCid];
                    if (!CanJoinCommunity(nodes, u, targetSet, negativeRootPairs)) continue;
                    var gain = (weightToTarget - CpmGamma * targetSet.Count) - currentContribution;
                    if (gain > bestGain)
                    {
                        bestGain = gain;
                        bestCid = targetCid;
                    }
                }

                if (bestCid != currentCid)
                {
                    currentSet.Remove(u);
                    if (currentSet.Count == 0) members.Remove(currentCid);
                    members[bestCid].Add(u);
                    communityOf[u] = bestCid;
                    moved = true;
                }
            }
            if (!moved) break;
        }

        // Phase B: Leiden connectivity refinement (ensure every free community is connected).
        var nextCid = communityOf.Max() + 1;
        foreach (var (cid, set) in members.ToArray())
        {
            if (set.Count <= 1 || set.Any(i => nodes[i].PinnedRootId is not null)) continue;
            var components = ConnectedComponents(set, adjacency);
            if (components.Count <= 1) continue;
            for (var c = 1; c < components.Count; c++)
            {
                var splitCid = nextCid++;
                var comp = components[c];
                members[splitCid] = comp;
                foreach (var nodeIdx in comp)
                {
                    set.Remove(nodeIdx);
                    communityOf[nodeIdx] = splitCid;
                }
            }
        }

        // Phase C: Constrained community aggregation (merge compatible communities with positive CPM gain).
        for (var pass = 0; pass < 10; pass++)
        {
            var mergedAny = false;
            var activeIds = members.Keys.OrderBy(id => id).ToArray();
            var mergedIds = new HashSet<int>();
            foreach (var leftCid in activeIds)
            {
                if (mergedIds.Contains(leftCid) || !members.TryGetValue(leftCid, out var leftSet)) continue;
                var interWeights = new Dictionary<int, double>();
                foreach (var u in leftSet)
                {
                    foreach (var (v, w) in adjacency[u])
                    {
                        var rightCid = communityOf[v];
                        if (rightCid == leftCid || mergedIds.Contains(rightCid)) continue;
                        interWeights[rightCid] = interWeights.GetValueOrDefault(rightCid) + w;
                    }
                }
                var bestRight = -1;
                var bestGain = 1e-9;
                foreach (var (rightCid, weight) in interWeights.OrderBy(kv => kv.Key))
                {
                    var rightSet = members[rightCid];
                    if (!CanMergeCommunities(nodes, leftSet, rightSet, negativeRootPairs)) continue;
                    var gain = weight - CpmGamma * leftSet.Count * rightSet.Count;
                    if (gain > bestGain)
                    {
                        bestGain = gain;
                        bestRight = rightCid;
                    }
                }
                if (bestRight >= 0)
                {
                    var rightSet = members[bestRight];
                    // Keep the pinned community ID if one of them is pinned.
                    var rightPinned = rightSet.Any(i => nodes[i].PinnedRootId is not null);
                    var destCid = rightPinned ? bestRight : leftCid;
                    var srcCid = rightPinned ? leftCid : bestRight;
                    var destSet = members[destCid];
                    var srcSet = members[srcCid];
                    foreach (var nodeIdx in srcSet)
                    {
                        destSet.Add(nodeIdx);
                        communityOf[nodeIdx] = destCid;
                    }
                    members.Remove(srcCid);
                    mergedIds.Add(srcCid);
                    mergedIds.Add(destCid);
                    mergedAny = true;
                }
            }
            if (!mergedAny) break;
        }
    }

    private static ClusterPlan Materialize(
        ClusterNode[] nodes,
        Dictionary<int, double>[] adjacency,
        int[] communityOf,
        int minClusterAssets)
    {
        var byCommunity = new Dictionary<int, List<int>>();
        for (var i = 0; i < nodes.Length; i++)
        {
            if (!byCommunity.TryGetValue(communityOf[i], out var list)) byCommunity[communityOf[i]] = list = [];
            list.Add(i);
        }

        var assignments = new List<ClusterAssignment>(nodes.Length);
        var newPeople = 0;
        var unclustered = 0;

        // Track claimed person IDs so split communities never reuse the same ID or collide with a pinned person.
        var claimedIds = new HashSet<Guid>();
        foreach (var node in nodes)
            if (node.PinnedPersonId is Guid pid) claimedIds.Add(pid);

        var freeCommunities = new List<List<int>>();
        foreach (var (_, members) in byCommunity.OrderBy(kv => kv.Key))
        {
            var pinnedMembers = members.Where(i => nodes[i].PinnedPersonId is not null).ToArray();
            if (pinnedMembers.Length > 0)
            {
                foreach (var idx in members)
                {
                    var node = nodes[idx];
                    if (node.PinnedPersonId is Guid pinned)
                    {
                        assignments.Add(new(node.ObservationId, pinned, false));
                        continue;
                    }
                    // Attach to the best-matching unmerged pinned person in this merged root so unmerge stays lossless.
                    var bestPinned = pinnedMembers
                        .OrderByDescending(p => Clustering.Similarity(node.Embedding, nodes[p].Embedding))
                        .ThenBy(p => nodes[p].PinnedPersonId!.Value)
                        .First();
                    assignments.Add(new(node.ObservationId, nodes[bestPinned].PinnedPersonId!.Value, false));
                }
                continue;
            }
            freeCommunities.Add(members);
        }

        // Largest free communities get deterministic first claim on any previous auto-generated person ID.
        foreach (var members in freeCommunities
            .OrderByDescending(m => m.Count)
            .ThenBy(m => m.Min(i => nodes[i].ObservationId)))
        {
            var anchorMembers = members.Where(i => nodes[i].IsAnchor).ToArray();
            var distinctAnchorAssets = anchorMembers.Select(i => nodes[i].AssetId).Distinct().Count();
            if (distinctAnchorAssets < minClusterAssets)
            {
                // Suppress isolated 1-asset strangers or usable-only fragments.
                foreach (var idx in members)
                {
                    assignments.Add(new(nodes[idx].ObservationId, null, false));
                    unclustered++;
                }
                continue;
            }

            // Reuse the dominant unclaimed, unexcluded existing unnamed person ID if present.
            var reused = members
                .Where(i => nodes[i].CurrentAutoPersonId is Guid prev && !claimedIds.Contains(prev))
                .GroupBy(i => nodes[i].CurrentAutoPersonId!.Value)
                .OrderByDescending(g => g.Count())
                .ThenBy(g => g.Key)
                .Select(g => (Guid?)g.Key)
                .FirstOrDefault(candidateId => !members.Any(i => nodes[i].ExcludedRoots.Contains(candidateId!.Value)));

            var personId = reused ?? Guid.NewGuid();
            claimedIds.Add(personId);
            var isNew = reused is null;
            if (isNew) newPeople++;

            foreach (var idx in members)
                assignments.Add(new(nodes[idx].ObservationId, personId, isNew));
        }

        return new(assignments, newPeople, unclustered);
    }

    private static bool CanJoinCommunity(
        ClusterNode[] nodes,
        int candidateIdx,
        HashSet<int> community,
        IReadOnlySet<(Guid Left, Guid Right)> negativeRootPairs)
    {
        var candidate = nodes[candidateIdx];
        foreach (var memberIdx in community)
            if (IsHardCannotLink(candidate, nodes[memberIdx], negativeRootPairs)) return false;
        return true;
    }

    private static bool CanMergeCommunities(
        ClusterNode[] nodes,
        HashSet<int> left,
        HashSet<int> right,
        IReadOnlySet<(Guid Left, Guid Right)> negativeRootPairs)
    {
        foreach (var u in left)
            foreach (var v in right)
                if (IsHardCannotLink(nodes[u], nodes[v], negativeRootPairs)) return false;
        return true;
    }

    private static bool IsHardCannotLink(
        ClusterNode a,
        ClusterNode b,
        IReadOnlySet<(Guid Left, Guid Right)> negativeRootPairs)
    {
        if (a.AssetId == b.AssetId) return true;
        if (a.PinnedRootId is Guid ra && b.PinnedRootId is Guid rb && ra != rb) return true;
        if (a.PinnedRootId is Guid rootA)
        {
            if (b.ExcludedRoots.Contains(rootA)) return true;
            if (b.CurrentAutoPersonId is Guid autoB && HasNegative(negativeRootPairs, rootA, autoB)) return true;
        }
        if (b.PinnedRootId is Guid rootB)
        {
            if (a.ExcludedRoots.Contains(rootB)) return true;
            if (a.CurrentAutoPersonId is Guid autoA && HasNegative(negativeRootPairs, rootB, autoA)) return true;
        }
        if (a.CurrentAutoPersonId is Guid autoIdA && b.ExcludedRoots.Contains(autoIdA)) return true;
        if (b.CurrentAutoPersonId is Guid autoIdB && a.ExcludedRoots.Contains(autoIdB)) return true;
        if (a.CurrentAutoPersonId is Guid ca && b.CurrentAutoPersonId is Guid cb && HasNegative(negativeRootPairs, ca, cb))
            return true;
        return false;
    }

    private static bool HasNegative(IReadOnlySet<(Guid Left, Guid Right)> pairs, Guid a, Guid b) =>
        pairs.Contains((a, b)) || pairs.Contains((b, a));

    private static List<HashSet<int>> ConnectedComponents(HashSet<int> nodes, Dictionary<int, double>[] adjacency)
    {
        var visited = new HashSet<int>();
        var components = new List<HashSet<int>>();
        foreach (var start in nodes.OrderBy(n => n))
        {
            if (!visited.Add(start)) continue;
            var component = new HashSet<int> { start };
            var queue = new Queue<int>();
            queue.Enqueue(start);
            while (queue.Count > 0)
            {
                var cur = queue.Dequeue();
                foreach (var next in adjacency[cur].Keys)
                {
                    if (nodes.Contains(next) && visited.Add(next))
                    {
                        component.Add(next);
                        queue.Enqueue(next);
                    }
                }
            }
            components.Add(component);
        }
        return components;
    }
}
