using System.Runtime.InteropServices;
using Robust.Server;

namespace Content.Server.NPC.Pathfinding;

public sealed partial class PathfindingSystem
{
    // One connected component, one traversal policy, one tick. Costs (including
    // doors and access) come from GetTileCost, never from guessed Rust defaults.
    private readonly RouteGraph _routeScratch = new();

    private readonly record struct RouteKey(int Start, int Goal, float X, float Y, float Distance);
    private sealed class RouteGraph
    {
        // Published only after a successful search. No task can consume or
        // change its result list until Parallel.For has joined all workers.
        public readonly Dictionary<RouteKey,List<PathPoly>> Solved = new();
        public AStarPathRequest? Policy;
        public void Clear()
        {
            Policy = null;
            Solved.Clear();
            Polys.Clear();
            Index.Clear();
            Nodes.Clear();
            Edges.Clear();
        }
        public readonly List<PathPoly> Polys = new();
        public readonly Dictionary<PathPoly, int> Index = new(ReferenceEqualityComparer.Instance);
        public readonly List<ServerBatch.Node> Nodes = new();
        public readonly List<ServerBatch.Edge> Edges = new();

        public bool Accepts(AStarPathRequest r) => Policy is { } policy && !r.Started && !r.Task.IsCanceled &&
            r.Distance >= 0 && !r.Start.Equals(r.End) && r.Flags == policy.Flags &&
            r.CollisionLayer == policy.CollisionLayer && r.CollisionMask == policy.CollisionMask;
    }

    private RouteGraph? PrepareRoutes(PathRequest[] requests, int count)
    {
        if (!ServerBatch.Native || count < 4)
            return null;
        for (var k = 0; k < count; k++)
        {
            if (requests[k] is not AStarPathRequest { Started: false } first ||
                first.Task.IsCanceled || GetPoly(first.Start) is not { } root)
                continue;
            var graph = _routeScratch;
            graph.Policy = first;
            // Small batches rarely amortize a full station snapshot.
            var limit = Math.Clamp(count * 64, NodeLimit, ServerBatch.MaxGraphNodes);
            graph.Index.Add(root, 0);
            graph.Polys.Add(root);
            for (var i = 0; i < graph.Polys.Count; i++)
            {
                // Respect the same frame budget as the managed pathfinder.
                if (i % 64 == 0 && _stopwatch.Elapsed >= PathTime)
                    return null;
                var current = graph.Polys[i];
                if (!current.IsValid())
                    return null;
                var boundary = false;
                foreach (var next in current.Neighbors)
                {
                    if (next.GraphUid != root.GraphUid || !next.IsValid())
                    {
                        boundary = true;
                        break;
                    }
                    var cost = GetTileCost(first, current, next);
                    if (cost == 0)
                        continue;
                    if (!graph.Index.TryGetValue(next, out var index))
                    {
                        if (graph.Polys.Count == limit)
                        {
                            boundary = true;
                            break;
                        }
                        index = graph.Polys.Count;
                        graph.Index.Add(next, index);
                        graph.Polys.Add(next);
                    }
                    if (graph.Edges.Count == ServerBatch.MaxGraphEdges)
                        return null;
                    graph.Edges.Add(new ServerBatch.Edge(index, cost));
                }
                var pos = current.Box.Center;
                graph.Nodes.Add(new ServerBatch.Node(pos.X, pos.Y, boundary ? graph.Edges.Count | int.MinValue : graph.Edges.Count));
            }
            return graph;
        }
        return null;
    }

    private PathResult RouteOrContinue(AStarPathRequest request, RouteGraph? graph)
    {
        if (graph == null || !graph.Accepts(request) ||
            GetPoly(request.Start) is not { } from || !graph.Index.TryGetValue(from, out var start) ||
            GetPoly(request.End) is not { } to || !graph.Index.TryGetValue(to, out var goal))
            return UpdateAStarPath(request);

        if (request.Distance > 0 && request.End.EntityId != to.GraphUid)
            return UpdateAStarPath(request);
        var key = new RouteKey(start, goal, request.End.X, request.End.Y, request.Distance);
        if (!ServerBatch.Verify && ServerBatch.Native)
        {
            List<PathPoly>? cached;
            lock (graph.Solved)
                graph.Solved.TryGetValue(key, out cached);
            if (cached != null)
            {
                request.Polys.AddRange(cached);
                return PathResult.Path;
            }
        }
        Span<int> indices = stackalloc int[graph.Polys.Count];
        var length = ServerBatch.FindPath(CollectionsMarshal.AsSpan(graph.Nodes),
            CollectionsMarshal.AsSpan(graph.Edges), start, goal, indices, request.End.X, request.End.Y, request.Distance);
        if (length <= 0)
            return UpdateAStarPath(request);
        var last = graph.Polys[indices[length - 1]];
        if (last != to && (request.Distance <= 0 ||
            !last.Coordinates.TryDistance(EntityManager, request.End, out var d) || d > request.Distance))
            return UpdateAStarPath(request);
        if (ServerBatch.Verify)
        {
            var result = UpdateAStarPath(request);
            if (result != PathResult.Continuing)
            {
                if (result != PathResult.Path || request.Polys.Count != length)
                    ServerBatch.RejectNativeResult();
                else
                    for (var i = 0; i < length; i++)
                        if (!ReferenceEquals(request.Polys[i], graph.Polys[indices[i]]))
                            ServerBatch.RejectNativeResult();
            }
            return result;
        }

        request.Polys.EnsureCapacity(length);
        foreach (var index in indices[..length])
            request.Polys.Add(graph.Polys[index]);
        lock (graph.Solved)
            graph.Solved.TryAdd(key, request.Polys);
        return PathResult.Path;
    }
}
