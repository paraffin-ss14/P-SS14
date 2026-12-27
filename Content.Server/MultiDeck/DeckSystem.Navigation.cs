using System.Linq;
using System.Numerics;
using Content.Server.NPC.Components;
using Content.Server.NPC.HTN;
using Content.Server.NPC.Systems;
using Content.Shared.MultiDeck;
using Content.Shared.NPC;
using Robust.Shared.Map;

namespace Content.Server.MultiDeck;

public sealed partial class DeckSystem
{
    [Dependency] private NPCSteeringSystem _steering = default!;
    private readonly Dictionary<EntityUid, Journey> _journeys = new();

    private sealed class Journey(Ship ship, EntityUid target, Vector2i at, string? mode, bool awake)
    {
        public readonly Ship Ship = ship;
        public readonly EntityUid Target = target;
        public readonly Vector2i At = at;
        public readonly string? Mode = mode;
        public readonly bool Awake = awake;
        public float Remaining = 60;
        public EntityUid? Pad;
        public EntityUid? Grid;
        public readonly HashSet<EntityUid> Avoid = new();
    }

    private string Courier(Ship ship, string mode)
    {
        if (!ship.Demo || ship.Grids.Count < 2)
            throw new InvalidOperationException("Choose a two-deck demo.");
        var uid = SpawnAttachedTo("MobMouse", new EntityCoordinates(ship.Root,Center(new Vector2i(0,2))));
        try { return Navigate(uid,ship.Grids[1],new Vector2i(0,-2),mode); }
        catch { QueueDel(uid); throw; }
    }

    private string Navigate(EntityUid uid, EntityUid target, Vector2i at, string? mode)
    {
        if (!_byGrid.TryGetValue(target,out var ship) || Transform(uid).GridUid is not { } start ||
            !ship.Grids.Contains(start) || !Clear(target,at) || _journeys.ContainsKey(uid) ||
            !TryComp<HTNComponent>(uid,out var ai) || !ai.Enabled || !CanTravel(uid,start) ||
            _players.Sessions.Any(s => s.AttachedEntity == uid))
            throw new InvalidOperationException("Expected an idle NPC and an open destination on the same vessel.");
        var job = new Journey(ship,target,at,mode,HasComp<ActiveNPCComponent>(uid));
        _npc.WakeNPC(uid,ai);
        ai.Enabled = false;
        _steering.Unregister(uid);
        _journeys.Add(uid,job);
        return $"Navigating npc={GetNetEntity(uid)} mode={mode ?? "auto"}";
    }

    private void StepNavigation(float dt)
    {
        if (_journeys.Count == 0) return;
        _finished.Clear();
        foreach (var (uid,j) in _journeys)
        {
            if (!TerminatingOrDeleted(uid) && TryComp(uid,out TransformComponent? xf) &&
                xf.GridUid is { } grid && j.Ship.Grids.Contains(grid) && _byGrid.ContainsKey(j.Target) &&
                Enabled && (_map.IsPaused(xf.MapID) || (j.Remaining -= dt) > 0 &&
                    HasComp<ActiveNPCComponent>(uid) && !_players.Sessions.Any(s=>s.AttachedEntity == uid) &&
                    AdvanceJourney(uid,grid,j)))
                continue;
            _finished.Add(uid);
        }
        foreach (var uid in _finished)
        {
            var j = _journeys[uid];
            _journeys.Remove(uid);
            j.Ship.Trips.RemoveAll(t=>t.User == uid);
            if (TerminatingOrDeleted(uid)) continue;
            _steering.Unregister(uid);
            if (TryComp<HTNComponent>(uid,out var ai))
            {
                ai.Enabled = true;
                if (!j.Awake) _npc.SleepNPC(uid,ai);
            }
            Log.Info($"Navigation npc={GetNetEntity(uid)} arrived={Transform(uid).GridUid == j.Target && Near(uid,j.Target,j.At) && Clear(j.Target,j.At)}");
        }
    }

    private bool AdvanceJourney(EntityUid uid, EntityUid grid, Journey job)
    {
        if (job.Ship.Trips.Any(t=>t.User==uid)) return true;
        if (job.Grid != grid)
        {
            job.Grid = grid;
            job.Pad = null;
            job.Avoid.Clear();
            _steering.Unregister(uid);
        }
        if (!CanTravel(uid,grid) || HasComp<DeckFallingComponent>(uid)) return false;
        var goal = job.At;
        if (grid != job.Target)
        {
            var i = job.Ship.Grids.IndexOf(grid);
            var down = i > job.Ship.Grids.IndexOf(job.Target);
            var next = job.Ship.Grids[i + (down ? -1 : 1)];
            if (job.Pad == null)
            {
                var best = float.MaxValue;
                var pads = EntityQueryEnumerator<DeckAccessComponent,TransformComponent>();
                while (pads.MoveNext(out var id, out var pad, out var xf))
                {
                    if (xf.GridUid != grid || !xf.Anchored || pad.Down != down ||
                        job.Avoid.Contains(id) || job.Mode != null && pad.Lift != (job.Mode == "lift")) continue;
                    var at = CellAt(xf.LocalPosition);
                    if (!Clear(grid,at) || !Clear(next,at) || Anchored<DeckAccessComponent>(next,at) is not { } peer ||
                        !TryComp<DeckAccessComponent>(peer,out var other) || other.Down == down || other.Lift != pad.Lift) continue;
                    var distance = Vector2.DistanceSquared(Local(uid,grid),Center(at));
                    if (distance >= best) continue;
                    best = distance;
                    job.Pad = id;
                }
            }
            if (job.Pad is not { } chosen || TerminatingOrDeleted(chosen)) return false;
            goal = CellAt(Transform(chosen).LocalPosition);
        }

        if (!Clear(grid,goal)) return false;
        if (Vector2.DistanceSquared(Local(uid,grid),Center(goal)) <= .55f * .55f)
        {
            _steering.Unregister(uid);
            if (job.Pad is not { } pad) return false;
            if (UseAccess(pad,uid) == "multi-deck-blocked")
            {
                job.Avoid.Add(pad);
                job.Pad = null;
            }
            return true;
        }
        var steering = _steering.Register(uid,new EntityCoordinates(grid,Center(goal)));
        steering.Range = .4f;
        if (steering.Status != SteeringStatus.NoPath) return true;
        if (job.Pad is not { } unreachable) return false;
        job.Avoid.Add(unreachable);
        job.Pad = null;
        _steering.Unregister(uid);
        return true;
    }
}
