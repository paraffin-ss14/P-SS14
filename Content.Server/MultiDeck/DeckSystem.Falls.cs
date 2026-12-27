using System.Linq;
using System.Numerics;
using Content.Shared.Atmos;
using Content.Shared.Damage;
using Content.Shared.Damage.Systems;
using Content.Shared.Gravity;
using Content.Shared.Mobs.Components;
using Content.Shared.MultiDeck;
using Robust.Server.Physics3D;
using Robust.Shared.Map;

namespace Content.Server.MultiDeck;

public sealed partial class DeckSystem
{
    [Dependency] private DamageableSystem _damage = default!;

    private const float Radius = .22f;
    private readonly HashSet<EntityUid> _nearby = new();
    private readonly List<EntityUid> _finished = new();

    private sealed class Fall(int from, Vector2i at)
    {
        public readonly int From = from;
        public readonly Vector2i At = at;
        public float Elapsed;
        public float MaxSpeed;
    }

    private void UpdateTransit(Ship ship, float dt)
    {
        for (var i = ship.Trips.Count - 1; i >= 0; i--)
        {
            var trip = ship.Trips[i];
            trip.Remaining -= dt;
            if (trip.Remaining > 0)
                continue;
            ship.Trips.RemoveAt(i);
            CompleteLift(ship, trip);
        }

        if (ship.Openings.Count == 0 && ship.Falls.Count == 0)
            return;

        ship.Scan -= dt;
        if (ship.Scan <= 0 && Enabled)
        {
            ship.Scan = .15f;
            foreach (var cell in ship.Openings)
                ScanOpening(ship, cell);
        }

        if (ship.Falls.Count == 0)
            return;

        ship.World.SetGravity(-Vector3.UnitZ * Gravity);
        ship.Accumulator += Math.Clamp(dt, 0, Step * 8);
        while (ship.Accumulator >= Step && ship.Falls.Count > 0)
        {
            ship.Accumulator -= Step;
            ship.World.Step(Step);
            _finished.Clear();
            foreach (var (uid, fall) in ship.Falls)
            {
                if (AdvanceFall(ship, uid, fall))
                    _finished.Add(uid);
            }

            foreach (var uid in _finished)
            {
                ship.World.Remove(uid);
                ship.Falls.Remove(uid);
                if (!TerminatingOrDeleted(uid))
                    RemComp<DeckFallingComponent>(uid);
            }
        }
        if (ship.Falls.Count == 0)
            ship.Accumulator = 0;
    }

    private void ScanOpening(Ship ship, Cell cell)
    {
        var grid = ship.Grids[cell.Level];
        var at = cell.At;
        var below = ship.Grids[cell.Level - 1];
        // An open hatch has air on both sides. A missing tile opens onto the map atmosphere.
        ExchangeAir(ship, grid, below, at);
        if (Gravity <= 0 || !TryComp<GravityComponent>(grid, out var gravity) || !gravity.Enabled ||
            Landing(ship, cell.Level, at) == null || ship.Falls.Values.Any(f => f.At == at))
            return;

        _nearby.Clear();
        _lookup.GetEntitiesInRange(new EntityCoordinates(grid, Center(at)), .76f, _nearby, LookupFlags.Uncontained);
        foreach (var uid in _nearby)
        {
            if (!CanTravel(uid, grid) || HasComp<DeckFallingComponent>(uid) || CellAt(Local(uid, grid)) != at)
                continue;

            // One body per vertical shaft at a time prevents overlapping spawns ejecting cargo sideways.
            var start = new Vector3(Center(at), cell.Level * DeckLayout.Height + Radius);
            var spec = new BodySpec3D(Shape3D.Sphere, new Vector3(Radius * 2), Rotation: Rotation3D.Locked, Continuous: true);
            ship.World.Add(uid, spec, new Motion3D(start, Quaternion.Identity));
            ship.Falls.Add(uid, new Fall(cell.Level, at));
            EnsureComp<DeckFallingComponent>(uid);
            break;
        }
    }

    private bool AdvanceFall(Ship ship, EntityUid uid, Fall fall)
    {
        var src = ship.Grids[fall.From];
        fall.Elapsed += Step;
        if (!Enabled || Gravity <= 0 || !CanTravel(uid, src) || CellAt(Local(uid, src)) != fall.At ||
            !IsHole(src, fall.At) || fall.Elapsed > 10 || Landing(ship, fall.From, fall.At) is not { } target)
            return true;

        var motion = ship.World.GetMotion(uid);
        fall.MaxSpeed = Math.Max(fall.MaxSpeed, -motion.Velocity.Z);
        var floor = target * DeckLayout.Height;
        if (motion.Position.Z < floor - .1f)
            return true;
        if (motion.Position.Z > floor + Radius + .025f || Math.Abs(motion.Velocity.Z) > .3f)
            return false;

        // Only change the 2D parent once the solver actually reports a landing.
        Transfer(uid, ship.Grids[target], fall.At);
        ship.Landed++;
        ship.LastDrop = (fall.From - target) * DeckLayout.Height;
        if (HasComp<MobStateComponent>(uid) && fall.MaxSpeed > 5)
        {
            var damage = new DamageSpecifier();
            damage.DamageDict["Blunt"] = (int)Math.Clamp((fall.MaxSpeed - 5) * 2, 1, 100);
            _damage.TryChangeDamage(uid, damage);
        }
        return true;
    }

    private GasMixture? Air(EntityUid grid, Vector2i at, bool excite = false)
        => _atmos.GetTileMixture(grid, Transform(grid).MapUid, at, excite);

    private void ExchangeAir(Ship ship, EntityUid above, EntityUid below, Vector2i at)
    {
        var a = Air(above, at);
        var b = Air(below, at);
        if (a == null || b == null || ReferenceEquals(a, b) || a.Immutable && b.Immutable)
            return;

        // Use the ordinary atmos heat-capacity calculation for both transfers. Remove
        // both samples before merging, so gas that just crossed cannot also come back.
        if (a.TotalMoles + b.TotalMoles < .0001f)
            return;
        Air(above, at, true);
        Air(below, at, true);
        var down = a.RemoveRatio(.08f);
        var up = b.RemoveRatio(.08f);
        _atmos.Merge(b, down);
        _atmos.Merge(a, up);
        ship.Exchanged += down.TotalMoles + up.TotalMoles;
    }
}
