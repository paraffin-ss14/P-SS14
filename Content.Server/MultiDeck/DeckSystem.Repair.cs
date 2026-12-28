using Content.Shared.MultiDeck;
using Robust.Server.Physics3D;
using Robust.Shared.Map.Components;

namespace Content.Server.MultiDeck;

public sealed partial class DeckSystem
{
    // Floor numbers are compact. Preserve the root simulation and the indices
    // below the first lost floor, even if several upper grids vanished together.
    private void RepairLevels(Ship ship, int first)
    {
        CancelTransit(ship, first);
        var count = ship.Grids.Count;
        var index = new int[count];
        var write = 0;
        for (var old = 0; old < count; old++)
        {
            var grid = ship.Grids[old];
            if (old >= first) ship.Plans.Remove(old);
            if (TerminatingOrDeleted(grid))
            {
                _byGrid.Remove(grid);
                var map = ship.UpperMaps[old];
                // A split grid or a stranded entity may still be using this map.
                if (!TerminatingOrDeleted(map) && Transform(map).ChildCount == 0)
                    QueueDel(map);
                index[old] = -1;
                continue;
            }

            index[old] = write;
            ship.UpperMaps[write] = ship.UpperMaps[old];
            ship.Grids[write++] = grid;
        }

        ship.Grids.RemoveRange(write, count - write);
        ship.UpperMaps.RemoveRange(write, count - write);
        // Keep real breaches even when there is no tile left to enumerate.
        void Remap(HashSet<Cell> source, bool paired)
        {
            if (source.Count == 0) return;
            var saved = new List<Cell>(source.Count);
            foreach (var cell in source)
            {
                if ((uint)cell.Level >= index.Length || index[cell.Level] < 0 ||
                    paired && (cell.Level == 0 || index[cell.Level - 1] < 0))
                    continue;
                saved.Add(new Cell(index[cell.Level], cell.At));
            }
            source.Clear();
            source.UnionWith(saved);
        }

        Remap(ship.Openings, false);
        Remap(ship.Ducts, true);
        Remap(ship.DirtyCells, false);
        ship.SectorsDirty = true;

        // Only enumerate the baked upper hull. The large base station and
        // unaffected lower levels are never scanned or rebuilt here.
        var boxes = new List<HullBox>();
        ship.Layout.CopyUpperBoxes(boxes);
        foreach (var box in boxes)
        {
            var min = box.Center - box.Size * .5f;
            var level = (int)MathF.Round((min.Z + DeckLayout.Thickness) / DeckLayout.Height);
            if (level < first) continue;
            var left = (int)MathF.Round(min.X);
            var bottom = (int)MathF.Round(min.Y);
            for (var y = 0; y < (int)box.Size.Y; y++)
            for (var x = 0; x < (int)box.Size.X; x++)
                ship.Layout.Set(new DeckCell(left + x, bottom + y, level, DeckTile.Empty));
        }

        for (var level = first; level < ship.Grids.Count; level++)
        {
            var grid = ship.Grids[level];
            foreach (var tile in _map.GetAllTiles(grid, Comp<MapGridComponent>(grid)))
                ship.DirtyCells.Add(new Cell(level, tile.GridIndices));
        }

        // Even removing the very last upper deck must flush the old collision shapes.
        Flush(ship, true);
        UpdateLevels(ship);
        ship.Repairs++;
        Log.Info($"Repaired grid={GetNetEntity(ship.Root)} removed={count - write} levels={write} tiles={ship.Layout.Count}");
    }

    private void CancelTransit(Ship ship, int first)
    {
        for (var i = ship.Trips.Count - 1; i >= 0; i--)
        {
            var trip = ship.Trips[i];
            if (trip.From.Level < first && trip.Target < first) continue;
            CancelMotion(trip.User);
            ship.Trips.RemoveAt(i);
        }

        _finished.Clear();
        foreach (var (uid, fall) in ship.Falls)
            if (fall.From >= first) _finished.Add(uid);
        foreach (var uid in _finished)
        {
            ship.World.Remove(uid);
            ship.OccupiedShafts.Remove(ship.Falls[uid].At);
            ship.Falls.Remove(uid);
            if (TerminatingOrDeleted(uid)) continue;
            CancelMotion(uid);
            RemComp<DeckFallingComponent>(uid);
        }
        if (ship.Falls.Count == 0) ship.Accumulator = 0;
    }
}
