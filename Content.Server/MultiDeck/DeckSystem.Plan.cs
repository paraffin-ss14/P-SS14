using Content.Shared.MultiDeck;
using Content.Shared.Wall;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Player;

namespace Content.Server.MultiDeck;

public sealed partial class DeckSystem
{
    private sealed record Plan(ulong Revision, int X, int Y, int Width, int Height, int Scale, byte[] Data);
    private ulong _planRevision;
    private bool _fullPlans;

    private void OnPlanModeChanged(bool full)
    {
        if (_fullPlans == full) return;
        _fullPlans = full;
        foreach (var ship in _ships)
        {
            ship.Plans.Clear();
            if (!ship.Grids.Exists(id => TerminatingOrDeleted(id))) UpdateLevels(ship);
        }
    }

    private void OnPlanRequest(DeckPlanRequest request, EntitySessionEventArgs args)
    {
        if (args.SenderSession.AttachedEntity is not { } user || !CanLook(user, out var grid) ||
            GetNetEntity(grid) != request.Grid)
            return;
        var ship = _byGrid[grid];
        var level = request.Level;
        if ((uint)level >= ship.Grids.Count || request.Generation != ship.Generation ||
            TerminatingOrDeleted(ship.Grids[level]) || (!_fullPlans && ship.Grids[level] != grid)) return;
        var viewer = Viewer(user);
        var now = _deckTiming.CurTime;
        if (now < viewer.NextPlan) return;
        viewer.NextPlan = now + TimeSpan.FromSeconds(_fullPlans ? .18 : .75);
        Plan plan;
        if (_fullPlans)
        {
            plan = GetPlan(ship, level);
            if (request.Known == plan.Revision)
            {
                ship.PlanHits++;
                return;
            }
        }
        else
        {
            plan = NearbyPlan(ship, level, user);
        }
        RaiseNetworkEvent(new DeckPlanEvent(GetNetEntity(grid), level, plan.X, plan.Y, plan.Width, plan.Height,
            plan.Scale, plan.Data, ship.Generation, plan.Revision), args.SenderSession);
    }

    private Plan GetPlan(Ship ship, int level)
    {
        if (ship.Plans.TryGetValue(level, out var cached)) return cached;
        ship.PlanBuilds++;
        return ship.Plans[level] = BuildPlan(ship, level);
    }

    private DeckDetail PlanTile(EntityUid grid, MapGridComponent comp, Vector2i at)
    {
        var flags = DeckDetail.Floor;
        var anchored = _map.GetAnchoredEntities(grid, comp, at);
        while (anchored.MoveNext(out var uid))
        {
            if (TerminatingOrDeleted(uid.Value)) continue;
            if (HasComp<WallComponent>(uid.Value)) flags |= DeckDetail.Wall;
            if (TryComp<DeckAccessComponent>(uid.Value, out var access))
                flags |= access.Lift ? DeckDetail.Lift : DeckDetail.Stairs;
        }
        return flags;
    }

    // Visibility checks run on the server. No full station bounds, remote
    // rooms or occupants are sent in the default public configuration.
    private Plan NearbyPlan(Ship ship, int level, EntityUid user)
    {
        const int radius = 5;
        const int side = 2 * radius + 1;
        var grid = ship.Grids[level];
        var comp = Comp<MapGridComponent>(grid);
        var here = CellAt(Local(user, grid));
        var data = new byte[side * side];
        for (var y = -radius; y <= radius; y++)
        for (var x = -radius; x <= radius; x++)
        {
            if (x*x + y*y > radius*radius) continue;
            var at = here + new Vector2i(x, y);
            if (!_interaction.InRangeUnobstructed(user, new EntityCoordinates(grid, Center(at)), 5.8f))
                continue;
            var flag = ship.Openings.Contains(new Cell(level, at)) ? DeckDetail.Opening :
                _map.GetTileRef(grid, comp, at).Tile.IsEmpty ? DeckDetail.None : PlanTile(grid, comp, at);
            data[(y + radius) * side + x + radius] = (byte)flag;
        }
        ship.LocalPlans++;
        return new Plan(0, here.X - radius, here.Y - radius, side, side, 1, data);
    }

    private Plan BuildPlan(Ship ship, int level)
    {
        var grid = ship.Grids[level];
        var comp = Comp<MapGridComponent>(grid);
        var bounds = comp.LocalAABB;
        var left = (int)MathF.Floor(bounds.Left);
        var bottom = (int)MathF.Floor(bounds.Bottom);
        var columns = Math.Max(1, (int)MathF.Ceiling(bounds.Right) - left);
        var rows = Math.Max(1, (int)MathF.Ceiling(bounds.Top) - bottom);
        var scale = Math.Max(1, (Math.Max(columns, rows) + 95) / 96);
        var w = (columns + scale - 1) / scale;
        var h = (rows + scale - 1) / scale;
        var data = new byte[w * h];

        void MarkTile(Vector2i at, DeckDetail flags)
        {
            var x = (at.X - left) / scale;
            var y = (at.Y - bottom) / scale;
            if ((uint)x < w && (uint)y < h)
                data[y * w + x] |= (byte)flags;
        }

        foreach (var tile in _map.GetAllTiles(grid, comp))
            MarkTile(tile.GridIndices, PlanTile(grid, comp, tile.GridIndices));
        foreach (var hole in ship.Openings)
            if (hole.Level == level)
                MarkTile(hole.At, DeckDetail.Opening);
        return new Plan(++_planRevision, left, bottom, w, h, scale, data);
    }
}
