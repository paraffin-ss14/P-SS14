using Content.Shared.MultiDeck;
using Content.Shared.Wall;
using Robust.Shared.Map.Components;
using Robust.Shared.Player;

namespace Content.Server.MultiDeck;

public sealed partial class DeckSystem
{
    private sealed record Plan(TimeSpan Until, int X, int Y, int Width, int Height, int Scale, byte[] Data);

    private void OnPlanRequest(DeckPlanRequest request, EntitySessionEventArgs args)
    {
        if (args.SenderSession.AttachedEntity is not { } user || !CanLook(user, out var grid))
            return;
        var ship = _byGrid[grid];
        var level = request.Level;
        if ((uint)level >= ship.Grids.Count || TerminatingOrDeleted(ship.Grids[level])) return;
        var viewer = Viewer(user);
        var now = _deckTiming.CurTime;
        if (now < viewer.NextPlan) return;
        viewer.NextPlan = now + TimeSpan.FromSeconds(.18);
        if (!ship.Plans.TryGetValue(level, out var plan) || plan.Until <= now)
            ship.Plans[level] = plan = BuildPlan(ship, level);
        RaiseNetworkEvent(new DeckPlanEvent(GetNetEntity(grid), level, plan.X, plan.Y, plan.Width, plan.Height,
            plan.Scale, plan.Data), args.SenderSession);
    }

    // Public floor plan only. No occupants, items, names or remote entity identifiers.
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
        {
            var at = tile.GridIndices;
            var flags = DeckDetail.Floor;
            var anchored = _map.GetAnchoredEntities(grid, comp, at);
            while (anchored.MoveNext(out var uid))
            {
                if (HasComp<WallComponent>(uid.Value)) flags |= DeckDetail.Wall;
                if (TryComp<DeckAccessComponent>(uid.Value, out var access))
                    flags |= access.Lift ? DeckDetail.Lift : DeckDetail.Stairs;
            }
            MarkTile(at, flags);
        }
        foreach (var hole in ship.Openings)
            if (hole.Level == level)
                MarkTile(hole.At, DeckDetail.Opening);
        return new Plan(_deckTiming.CurTime + TimeSpan.FromSeconds(4), left, bottom, w, h, scale, data);
    }
}
