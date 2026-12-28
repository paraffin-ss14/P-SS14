using System.Diagnostics;
using System.Linq;
using Robust.Shared.EntitySerialization;
using Robust.Shared.IoC;
using Robust.Shared.Map.Events;
using Robust.Shared.Serialization.Markdown.Mapping;

namespace Content.Server.MultiDeck;

public sealed partial class DeckSystem
{
    [Dependency] private IDependencyCollection _snapshotDependencies = default!;
    private bool _sliced;
    private IEnumerator<bool>? _capture;
    private int _captureSteps;
    private double _maxCaptureMs;

    private void CancelCapture()
    {
        var old = _capture;
        _capture = null;
        old?.Dispose(); // release any temporary pause and snapshot IDs
        _captureSteps = 0;
        _maxCaptureMs = 0;
    }

    private void AdvanceCapture()
    {
        try
        {
            var started = Stopwatch.GetTimestamp();
            var pending = _capture!.MoveNext();
            _captureSteps++;
            _maxCaptureMs = Math.Max(_maxCaptureMs, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            if (pending)
                return;
            Log.Info(FormattableString.Invariant($"Checkpoint captured steps={_captureSteps} peakMs={_maxCaptureMs:F2}"));
            CancelCapture();
        }
        catch (Exception e)
        {
            CancelCapture();
            Log.Warning($"Checkpoint deferred: {e}");
        }
    }

    // Sliced capture is explicit and limited to an unoccupied station. The
    // upper grid documents have already been captured in the same start tick.
    // No ECS references are passed to the archive writer.
    private IEnumerable<bool> CaptureMap(EntityUid map, Ship[] ships, Action<MappingDataNode> complete)
    {
        var roots = SnapshotRoots(map, FileCategory.Map);
        var maps = roots.Select(id => Transform(id).MapID).ToHashSet();
        RaiseLocalEvent(new BeforeSerializationEvent(roots, maps, FileCategory.Map));
        var opts = SerializationOptions.Default;
        opts.Category = FileCategory.Map;
        opts.MissingEntityBehaviour = MissingEntityBehaviour.Ignore;
        var serializer = new EntitySerializer(_snapshotDependencies, opts);
        var ids = new HashSet<EntityUid>();
        var entities = new List<(EntityUid Id, EntityUid Parent, int Children)>();
        var stack = new Stack<EntityUid>(roots);
        while (stack.TryPop(out var uid))
        {
            if (ids.Contains(uid) || !serializer.IsSerializable(uid))
                continue;
            var xf = Transform(uid);
            if (xf.MapUid == map && MetaData(uid).EntityPaused)
                throw new InvalidOperationException("Station contains independently paused entities.");
            ids.Add(uid);
            entities.Add((uid, xf.ParentUid, xf.ChildCount));
            var children = xf.ChildEnumerator;
            while (children.MoveNext(out var child))
                stack.Push(child);
        }
        if (!ids.Contains(map) || _map.IsPaused(_autoMap))
            throw new InvalidOperationException("Station is no longer available.");

        serializer.ReserveYamlIds(ids);
        // Keep the map component's original pause state in the document.
        serializer.SerializeEntity(map);
        try
        {
            _map.SetPaused(_autoMap, true);
            Log.Info($"Checkpoint slicing entities={entities.Count} map={_autoMap}");
            yield return true;
            var start = Stopwatch.GetTimestamp();
            var written = 0;
            foreach (var (uid, parent, children) in entities)
            {
                if (written == 0)
                {
                    if (TerminatingOrDeleted(map) || !_map.IsPaused(_autoMap) || _observers.Length > 0 ||
                        ships.Any(s => !_ships.Contains(s) || s.Trips.Count > 0 || s.Falls.Count > 0) ||
                        _players.Sessions.Any(s => s.AttachedEntity is { } actor &&
                            (Transform(actor).MapUid == map || Transform(actor).GridUid is { } grid &&
                             ships.Any(ship => ship.Grids.Contains(grid)))))
                        throw new InvalidOperationException("Station activity changed during capture.");
                }
                if (uid == map)
                    continue;
                if (TerminatingOrDeleted(uid) || Transform(uid).ParentUid != parent || Transform(uid).ChildCount != children)
                    throw new InvalidOperationException("Entity hierarchy changed during capture.");
                serializer.SerializeEntity(uid);
                if (Transform(uid).MapUid == map && MetaData(uid).EntityLifeStage == EntityLifeStage.MapInitialized)
                    serializer.EntityData[serializer.YamlUidMap[uid]].Node.Remove("paused");
                if (++written < 512 && Stopwatch.GetElapsedTime(start).TotalMilliseconds < 12)
                    continue;
                yield return true;
                written = 0;
                start = Stopwatch.GetTimestamp();
            }
            foreach (var (uid, parent, children) in entities)
            {
                if (TerminatingOrDeleted(uid) || Transform(uid).ParentUid != parent || Transform(uid).ChildCount != children)
                    throw new InvalidOperationException("Station changed during capture.");
            }
            if (serializer.GetCategory() != FileCategory.Map)
                throw new InvalidOperationException("Unexpected checkpoint category.");
            var node = serializer.Write();
            RaiseLocalEvent(new AfterSerializationEvent(roots, node, FileCategory.Map));
            complete(node);
        }
        finally
        {
            if (!TerminatingOrDeleted(map) && _map.TryGetMap(_autoMap, out var current) && map == current)
            {
                Log.Info("Checkpoint releasing map pause.");
                _map.SetPaused(_autoMap, false);
            }
        }
    }
}
