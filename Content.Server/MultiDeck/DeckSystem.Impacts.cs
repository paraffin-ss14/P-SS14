using System.Numerics;
using Content.Shared.Damage;
using Content.Shared.MultiDeck;
using Content.Shared.Wall;
using Robust.Server.Physics3D;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Physics;
using Robust.Shared.Physics.Components;

namespace Content.Server.MultiDeck;

public sealed partial class DeckSystem
{
    private readonly record struct Exterior(Ship Ship, PhysicsComponent Body, MapId Map,
        Vector2 Origin, Vector2 Center, float Yaw, float Radius)
    {
        public UpperHull.Pose Motion => new(Origin, Yaw, Body.LinearVelocity, Body.AngularVelocity, Center);
        public float MinX => Origin.X - Radius;
        public float MaxX => Origin.X + Radius;
        // Apply the impulse to the real SS14 grid, scaling its response by the
        // additional deck mass. No persistent changes to shared mass properties.
        public float Scale => Body.Mass > 0 ? Body.Mass / (Body.Mass + Ship.Upper.Mass) : 0;
        public float InverseMassAt(Vector2 point, Vector2 normal)
        {
            var r = point - Center;
            var arm = r.X * normal.Y - r.Y * normal.X;
            return Scale * (Body.InvMass + arm * arm * Body.InvI);
        }
    }

    private readonly List<Exterior> _exteriors = new();
    private long _deckContacts;
    private void UpdateExteriors(float dt)
    {
        _exteriors.Clear();
        if (!Enabled || _ships.Count < 2)
            return;
        dt = Math.Clamp(dt, 0, .1f);
        foreach (var ship in _ships)
        {
            var root = ship.Root;
            if (ship.Upper.Count == 0 || !TryComp<PhysicsComponent>(root, out var body) ||
                !body.CanCollide || !TryComp(root, out TransformComponent? xf) ||
                xf.MapID == MapId.Nullspace || _map.IsPaused(xf.MapID) || xf.ParentUid != xf.MapUid)
                continue;
            var matrix = _transform.GetWorldMatrix(xf);
            var center = Vector2.Transform(body.LocalCenter, matrix);
            var radius = ship.Upper.Radius + dt * (body.LinearVelocity.Length() +
                MathF.Abs(body.AngularVelocity) * body.LocalCenter.Length());
            _exteriors.Add(new Exterior(ship, body, xf.MapID, matrix.Translation, center,
                (float)_transform.GetWorldRotation(xf).Theta, radius));
        }
        _exteriors.Sort(static (a, b) => a.MinX.CompareTo(b.MinX));
        for (var i = 0; i < _exteriors.Count; i++)
        {
            var a = _exteriors[i];
            for (var j = i + 1; j < _exteriors.Count; j++)
            {
                var b = _exteriors[j];
                if (b.MinX > a.MaxX)
                    break;
                if (a.Map != b.Map || MathF.Abs(a.Origin.Y - b.Origin.Y) > a.Radius + b.Radius ||
                    !a.Body.Awake && !b.Body.Awake ||
                    !UpperHull.Contact(a.Ship.Upper, a.Motion, b.Ship.Upper, b.Motion, dt, out var hit))
                    continue;

                var approach = Vector2.Dot(UpperHull.VelocityAt(a.Motion, hit.Point) -
                    UpperHull.VelocityAt(b.Motion, hit.Point), hit.Normal);
                var inverse = a.InverseMassAt(hit.Point, hit.Normal) + b.InverseMassAt(hit.Point, hit.Normal);
                if (approach <= .0001f || !float.IsFinite(inverse) || inverse <= 0)
                    continue;
                var impulse = hit.Normal * (1.05f * approach / inverse);
                var energy = .5f * approach * approach / inverse;
                a.Ship.LastImpactJoules = b.Ship.LastImpactJoules = energy;
                if (approach > 6 && float.IsFinite(energy) && energy > 50000)
                {
                    DamageUpper(a, hit, -1, energy * .5f);
                    DamageUpper(b, hit, 1, energy * .5f);
                }
                Apply(a, -impulse, hit.Point);
                Apply(b, impulse, hit.Point);
                _deckContacts++;
                a.Ship.Contacts++;
                b.Ship.Contacts++;
            }
        }
        _exteriors.Clear();
    }

    private void DamageUpper(Exterior hull, UpperHull.Hit hit, int sign, float joules)
    {
        if (hit.Level <= 0 || hit.Level >= hull.Ship.Grids.Count) return;
        var grid = hull.Ship.Grids[hit.Level];
        // Move the point back from the swept contact time to the current grid pose.
        var point = hit.Point - UpperHull.VelocityAt(hull.Motion, hit.Point) * hit.Time;
        var local = Vector2.Transform(point + hit.Normal * (sign * .18f),
            _transform.GetInvWorldMatrix(Transform(hull.Ship.Root)));
        var at = CellAt(local);
        if (!Solid(grid, at) || Anchored<DeckAccessComponent>(grid,at) != null ||
            Anchored<DeckHatchComponent>(grid,at) != null) return;
        if (Anchored<WallComponent>(grid,at) is { } wall)
        {
            var damage = new DamageSpecifier();
            damage.DamageDict["Blunt"] = (int)Math.Clamp(joules / 1000, 1, 400);
            _damage.TryChangeDamage(wall, damage);
            return;
        }
        // One exposed tile per contact, no radial cascade through lower decks.
        _map.SetTile(grid, Comp<MapGridComponent>(grid), at, Tile.Empty);
        hull.Ship.Breaches++;
    }

    private void Apply(Exterior hull, Vector2 impulse, Vector2 point)
    {
        if (hull.Body.InvMass <= 0)
            return;
        var local = Vector2.Transform(point, _transform.GetInvWorldMatrix(Transform(hull.Ship.Root)));
        _physics.ApplyLinearImpulse(hull.Ship.Root, impulse * hull.Scale, local, body: hull.Body);
    }

    // Each base is nine tiles across. Only the two upper overhangs can meet.
    private string DemoImpact(MapId map, Vector2 origin, bool hard)
    {
        if (!_map.TryGetMap(map, out _) || map == MapId.Nullspace ||
            _lookup.GetEntitiesInRange(new MapCoordinates(origin + new Vector2(9,0), map), 22).Count != 0)
            throw new InvalidOperationException("Choose a free test area on an active map.");
        Demo(map, origin);
        var left = _ships[^1];
        Demo(map, origin + new Vector2(18, 0));
        var right = _ships[^1];
        void Launch(Ship ship, int direction)
        {
            var upper = ship.Grids[1];
            var floor = new Tile(_tiles["FloorSteel"].TileId);
            for (var x = 5; x <= 8; x++)
                _map.SetTile(upper, Comp<MapGridComponent>(upper), new Vector2i(direction * x, 0), floor);
            Flush(ship);
            var body = Comp<PhysicsComponent>(ship.Root);
            _physics.SetBodyType(ship.Root, BodyType.Dynamic, body: body);
            _physics.SetLinearVelocity(ship.Root, new Vector2(direction * (hard ? 9 : 2), 0), body: body);
        }
        Launch(left, 1);
        Launch(right, -1);
        return $"Impact test left={GetNetEntity(left.Root)} right={GetNetEntity(right.Root)}";
    }
}
