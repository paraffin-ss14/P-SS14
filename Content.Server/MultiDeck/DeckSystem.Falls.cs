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
            if (!Near(trip.User, ship.Grids[trip.From.Level], trip.From.At) ||
                TerminatingOrDeleted(trip.Pad) || TerminatingOrDeleted(trip.Peer))
            {
                ship.Trips.RemoveAt(i);
                CancelMotion(trip.User);
                continue;
            }
            trip.Remaining -= dt;
            if (trip.Remaining > 0)
                continue;
            ship.Trips.RemoveAt(i);
            CompleteLift(ship, trip);
        }

        if (ship.Openings.Count == 0 && ship.Ducts.Count == 0 && ship.Falls.Count == 0)
            return;

        ship.Scan -= dt;
        if (ship.Scan <= 0 && Enabled)
        {
            ship.Scan = .15f;
            if (ship.Openings.Count > 0) ExchangeOpenings(ship);
            foreach (var duct in ship.Ducts)
            {
                if (ship.Openings.Contains(duct)) continue;
                var top = ship.Grids[duct.Level];
                var bottom = ship.Grids[duct.Level-1];
                if (!Clear(top, duct.At) || !Clear(bottom, duct.At) ||
                    Air(top,duct.At) is not { Immutable: false } a ||
                    Air(bottom,duct.At) is not { Immutable: false } b || ReferenceEquals(a,b)) continue;
                if (_atmos.BalancedDeckAir(a,b))
                {
                    ship.BalancedVents++;
                    ship.Ignitions += _atmos.ExposeDeckFire(top,bottom,duct.At);
                    continue;
                }
                Air(top,duct.At,true);
                Air(bottom,duct.At,true);
                _mixtures[0] = a;
                _mixtures[1] = b;
                ship.Exchanged = _atmos.ExchangeDeckAir(_mixtures, 2, ship.Exchanged);
                Array.Clear(_mixtures,0,2);
                ship.Ignitions += _atmos.ExposeDeckFire(top,bottom,duct.At);
            }
            ScanSectors(ship);
        }

        if (ship.Falls.Count == 0)
            return;

        var gravityValue = Gravity;
        ship.World.SetGravity(-Vector3.UnitZ * gravityValue);
        ship.Accumulator += Math.Clamp(dt, 0, Step * 8);
        while (ship.Accumulator >= Step && ship.Falls.Count > 0)
        {
            ship.Accumulator -= Step;
            ship.World.Step(Step);
            _finished.Clear();
            foreach (var (uid, fall) in ship.Falls)
            {
                if (AdvanceFall(ship, uid, fall, gravityValue))
                    _finished.Add(uid);
            }

            foreach (var uid in _finished)
            {
                ship.World.Remove(uid);
                ship.OccupiedShafts.Remove(ship.Falls[uid].At);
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
        if (Gravity <= 0 || !TryComp<GravityComponent>(grid, out var gravity) || !gravity.Enabled ||
            ship.OccupiedShafts.Contains(at) || Landing(ship, cell.Level, at) is not { } target)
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
            ship.OccupiedShafts.Add(at);
            EnsureComp<DeckFallingComponent>(uid);
            Motion(uid, DeckMotion.Fall, cell.Level, target,
                MathF.Sqrt(2 * (cell.Level - target) * DeckLayout.Height / Gravity));
            break;
        }
    }

    private bool AdvanceFall(Ship ship, EntityUid uid, Fall fall, float gravity)
    {
        var src = ship.Grids[fall.From];
        fall.Elapsed += Step;
        if (!Enabled || gravity <= 0 || !CanTravel(uid, src) || CellAt(Local(uid, src)) != fall.At ||
            !IsHole(src, fall.At) || fall.Elapsed > 10 || Landing(ship, fall.From, fall.At) is not { } target)
        {
            CancelMotion(uid);
            return true;
        }

        var motion = ship.World.GetMotion(uid);
        var descent = (byte)Math.Clamp((fall.From + (Radius - motion.Position.Z) / DeckLayout.Height) * 16, 0, 255);
        if (TryComp<DeckFallingComponent>(uid, out var falling) && falling.Descent != descent)
        {
            falling.Descent = descent;
            Dirty(uid, falling);
        }
        fall.MaxSpeed = Math.Max(fall.MaxSpeed, -motion.Velocity.Z);
        var floor = target * DeckLayout.Height;
        if (motion.Position.Z < floor - .1f)
        {
            CancelMotion(uid);
            return true;
        }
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

    // An opening may share a gas mixture with the next shaft. Flush before
    // reusing a mutable mixture to preserve the original pairwise update order.
    private const int AirBatch = 64;
    private readonly GasMixture[] _mixtures = new GasMixture[AirBatch];
    private readonly HashSet<GasMixture> _used = new(ReferenceEqualityComparer.Instance);
    private void ExchangeOpenings(Ship ship)
    {
        var count = 0;
        try
        {
            foreach (var cell in ship.Openings)
            {
                var above = ship.Grids[cell.Level];
                var below = ship.Grids[cell.Level - 1];
                ship.Ignitions += _atmos.ExposeDeckFire(above, below, cell.At);
                var a = Air(above, cell.At);
                var b = Air(below, cell.At);
                if (a == null || b == null || ReferenceEquals(a,b) || a.Immutable && b.Immutable)
                    continue;
                if (count == AirBatch || _used.Contains(a) || _used.Contains(b))
                {
                    ship.Exchanged = _atmos.ExchangeDeckAir(_mixtures, count, ship.Exchanged);
                    _used.Clear();
                    count = 0;
                }
                if (a.TotalMoles + b.TotalMoles < .0001f)
                    continue;
                if (_atmos.BalancedDeckAir(a,b))
                {
                    ship.BalancedVents++;
                    continue;
                }
                Air(above, cell.At, true);
                Air(below, cell.At, true);
                if (!a.Immutable) _used.Add(a);
                if (!b.Immutable) _used.Add(b);
                _mixtures[count++] = a;
                _mixtures[count++] = b;
            }
            if (count > 0)
                ship.Exchanged = _atmos.ExchangeDeckAir(_mixtures, count, ship.Exchanged);
        }
        finally
        {
            _used.Clear();
            Array.Clear(_mixtures);
        }
    }
}
