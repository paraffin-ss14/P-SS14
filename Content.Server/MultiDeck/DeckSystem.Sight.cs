using System.Numerics;
using Content.Shared.Chemistry.Components;
using Content.Shared.Eye.Blinding.Systems;
using Content.Shared.Item;
using Content.Shared.Mobs.Components;
using Content.Shared.MultiDeck;
using Content.Shared.Stealth.Components;
using Content.Shared.Wall;
using Robust.Server.GameObjects;
using Robust.Server.Physics3D;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Player;

namespace Content.Server.MultiDeck;

public sealed partial class DeckSystem
{
    [Dependency] private BlindableSystem _vision = default!;
    private readonly Dictionary<EntityUid, Observer> _viewers = new();
    private readonly List<EntityUid> _expired = new();
    private readonly List<DeckViewCell> _visible = new();
    private readonly Dictionary<(EntityUid, Cell), DeckViewCell> _projections = new();
    private float _sightDelay;
    private uint _sightStep;

    private sealed class Observer
    {
        public EntityUid? Pad;
        public uint Ticket;
        public uint Generation;
        public TimeSpan MenuUntil;
        public TimeSpan NextPlan;
        public EntityUid Grid;
        public uint Seen;
        public DeckViewCell[] Last = [];
        public uint Sent;
    }

    private Observer Viewer(EntityUid uid)
    {
        if (!_viewers.TryGetValue(uid, out var state))
            _viewers[uid] = state = new Observer();
        return state;
    }

    private bool CanLook(EntityUid actor, out EntityUid grid)
    {
        grid = default;
        if (!Enabled || TerminatingOrDeleted(actor) || !TryComp(actor, out TransformComponent? xf) ||
            xf.GridUid is not { } g || xf.ParentUid != g || !_byGrid.ContainsKey(g) ||
            !HasComp<MobStateComponent>(actor) || !_vision.CanViewDeck(actor))
            return false;
        grid = g;
        return true;
    }

    private bool Unchanged(DeckViewCell[] last)
    {
        if (_visible.Count != last.Length) return false;
        for (var i = 0; i < last.Length; i++)
            if (_visible[i] != last[i]) return false;
        return true;
    }

    private void UpdateSight(float dt)
    {
        if ((_sightDelay -= dt) > 0) return;
        _sightDelay = .16f;
        _sightStep++;
        _projections.Clear();
        // With no openings only existing viewers can need an empty update or expiry.
        if (_viewers.Count == 0 && !_ships.Exists(static ship => ship.Openings.Count != 0))
            return;
        if (_ships.Count > 0 && _players.PlayerCount > 0)
        {
            foreach (var session in _players.Sessions)
            {
                if (session.AttachedEntity is not { } user || !CanLook(user, out var grid))
                    continue;
                var ship = _byGrid[grid];
                if (ship.Openings.Count == 0 && !_viewers.ContainsKey(user))
                    continue;
                var state = Viewer(user);
                state.Seen = _sightStep;
                _visible.Clear();
                if (ship.Openings.Count != 0 && !_map.IsPaused(Transform(grid).MapID))
                    ObserveOpenings(user, grid, ship);
                var unchanged = state.Grid == grid && Unchanged(state.Last);
                if (unchanged && (_visible.Count == 0 || _sightStep - state.Sent < 5))
                {
                    ship.SightSkipped++;
                    continue;
                }
                ship.SightSent++;
                if (!unchanged)
                    state.Last = _visible.ToArray();
                state.Grid = grid;
                state.Sent = _sightStep;
                RaiseNetworkEvent(new DeckViewEvent(GetNetEntity(grid), state.Last), session);
            }
        }
        _expired.Clear();
        foreach (var (uid, view) in _viewers)
            if (view.Seen != _sightStep)
                _expired.Add(uid);
        foreach (var uid in _expired)
            _viewers.Remove(uid);
    }

    private void ObserveOpenings(EntityUid user, EntityUid grid, Ship ship)
    {
        var level = ship.Grids.IndexOf(grid);
        var origin = Local(user, grid);
        var at = CellAt(origin);
        // A handful of shafts is the usual case. Visit just those openings.
        if (ship.Openings.Count <= 24)
        {
            foreach (var hole in ship.Openings)
            {
                var down = level > 0 && hole.Level == level;
                if ((!down && hole.Level != level + 1) ||
                    Vector2.DistanceSquared(origin, Center(hole.At)) > 36 ||
                    !_interaction.InRangeUnobstructed(user, new EntityCoordinates(grid, Center(hole.At)), 6.1f))
                    continue;
                ObserveCell(ship, grid, new Cell(level, hole.At), down ? -1 : 1);
            }
            return;
        }

        if (!HasNearbyOpening(ship, level, at)) return;

        // Iterate from the nearest ring outwards. A giant station has the
        // same upper bound as a small ship, even with an entire floor missing.
        for (var r = 0; r <= 6; r++)
        for (var y = -r; y <= r; y++)
        for (var x = -r; x <= r; x++)
        {
            if (Math.Max(Math.Abs(x), Math.Abs(y)) != r)
                continue;
            var here = at + new Vector2i(x, y);
            var down = level > 0 && ship.Openings.Contains(new Cell(level, here));
            var up = level + 1 < ship.Grids.Count && ship.Openings.Contains(new Cell(level + 1, here));
            if ((!down && !up) || Vector2.DistanceSquared(origin, Center(here)) > 36 ||
                !_interaction.InRangeUnobstructed(user, new EntityCoordinates(grid, Center(here)), 6.1f))
                continue;
            if (down) ObserveCell(ship, grid, new Cell(level, here), -1);
            if (up) ObserveCell(ship, grid, new Cell(level, here), 1);
            if (_visible.Count >= 24) return;
        }
    }

    private void ObserveCell(Ship ship, EntityUid grid, Cell origin, int direction)
    {
        if (_visible.Count >= 24) return;
        var at = origin.At;
        var level = origin.Level + direction;
        if (direction < 0)
            while (level > 0 && ship.Openings.Contains(new Cell(level, at)))
                level--;
        // Share public appearance samples only after each viewer passed
        // their own range and obstruction checks. Negative depth looks down.
        var key = (grid, new Cell(level, at));
        if (!_projections.TryGetValue(key, out var result))
        {
            result = SampleOpening(ship, at, level, level - origin.Level);
            _projections.Add(key, result);
        }
        _visible.Add(result);
    }

    private DeckViewCell SampleOpening(Ship ship, Vector2i at, int level, int depth)
    {
        var grid = ship.Grids[level];
        var tile = _map.GetTileRef(grid, Comp<MapGridComponent>(grid), at).Tile;
        var flags = DeckDetail.None;
        string? floor = null;
        if (depth < 0 && !tile.IsEmpty && !IsHole(grid, at))
        {
            flags |= DeckDetail.Floor;
            floor = _tiles[tile.TypeId].ID;
        }
        if (Anchored<WallComponent>(grid, at) != null)
            flags |= DeckDetail.Wall;
        if (_atmos.IsHotspotActive(grid, at))
            flags |= DeckDetail.Fire;
        var strength = 0f;
        var priority = 0;
        string? icon = null;
        byte drop = 0;
        var coords = new EntityCoordinates(grid, Center(at));
        _nearby.Clear();
        _lookup.GetEntitiesInRange(coords, 3.6f, _nearby, LookupFlags.Uncontained);
        foreach (var uid in _nearby)
        {
            if (TerminatingOrDeleted(uid) || Transform(uid).ParentUid != grid ||
                MetaData(uid).VisibilityMask != 1 || HasComp<InStealthComponent>(uid) ||
                HasComp<StealthComponent>(uid))
                continue;
            var pos = Transform(uid).LocalPosition;
            if (TryComp<PointLightComponent>(uid, out var lamp) && lamp.AddToTree &&
                _interaction.InRangeUnobstructed(uid, coords, 3.6f))
                strength = Math.Max(strength, lamp.Energy * (1 - Vector2.Distance(pos, Center(at)) / 3.6f));
            if (CellAt(pos) != at) continue;
            if (HasComp<SmokeComponent>(uid)) flags |= DeckDetail.Smoke;
            var rank = ship.Falls.ContainsKey(uid) ? 4 : HasComp<MobStateComponent>(uid) ? 3 :
                HasComp<ItemComponent>(uid) ? 2 : HasComp<DeckAccessComponent>(uid) ? 1 : 0;
            if (rank <= priority || MetaData(uid).EntityPrototype is not { } proto) continue;
            icon = proto.ID;
            priority = rank;
            if (rank == 4 && ship.Falls.TryGetValue(uid, out var fall))
                drop = (byte)Math.Clamp((fall.From * DeckLayout.Height + Radius - ship.World.GetMotion(uid).Position.Z) * 255 / DeckLayout.Height, 0, 255);
        }
        if (strength > 0) flags |= DeckDetail.Light;
        if ((flags & (DeckDetail.Smoke | DeckDetail.Wall)) != 0) icon = null;
        return new DeckViewCell(at.X, at.Y, depth, floor, tile.Variant, icon, flags,
            (byte)Math.Clamp(strength * 255, 0, 255), drop);
    }
}
