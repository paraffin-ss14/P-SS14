using System.Numerics;
using Robust.Shared.Map;

namespace Content.Server.MultiDeck;

public sealed partial class DeckSystem
{
    // One 8x8 sector per level. Re-index only after a hole opens or closes.
    private readonly record struct Sector(int Level, int X, int Y)
    {
        public static Sector Of(Cell cell) => new(cell.Level, cell.At.X >> 3, cell.At.Y >> 3);
    }

    private const int DenseShafts = 6;
    private readonly HashSet<Cell> _possibleFalls = new();

    private void ScanSectors(Ship ship)
    {
        if (ship.Openings.Count == 0 || Gravity <= 0)
            return;
        if (ship.Openings.Count < DenseShafts)
        {
            foreach (var cell in ship.Openings)
                ScanOpening(ship, cell);
            return;
        }

        if (ship.SectorsDirty)
        {
            ship.Sectors.Clear();
            foreach (var cell in ship.Openings)
            {
                var key = Sector.Of(cell);
                ship.Sectors[key] = ship.Sectors.GetValueOrDefault(key) + 1;
            }
            ship.SectorsDirty = false;
        }

        _possibleFalls.Clear();
        foreach (var (key, count) in ship.Sectors)
        {
            if (count < DenseShafts)
                continue;
            var grid = ship.Grids[key.Level];
            var center = new Vector2(key.X * 8 + 4, key.Y * 8 + 4);
            _nearby.Clear();
            // The sector corners and each .76 m query fit in this circle.
            _lookup.GetEntitiesInRange(new EntityCoordinates(grid, center), 6f, _nearby, LookupFlags.Uncontained);
            foreach (var uid in _nearby)
            {
                if (!CanTravel(uid, grid))
                    continue;
                var cell = new Cell(key.Level, CellAt(Local(uid, grid)));
                if (Sector.Of(cell) == key && ship.Openings.Contains(cell))
                    _possibleFalls.Add(cell);
            }
        }

        // Preserve the original shaft order and the exact per-cell query for
        // live cells. The next scan always rechecks movement, even in zero traffic.
        foreach (var cell in ship.Openings)
        {
            if (ship.Sectors[Sector.Of(cell)] >= DenseShafts && !_possibleFalls.Contains(cell))
            {
                ship.IdleShaftScans++;
                continue;
            }
            ScanOpening(ship, cell);
        }
    }
}
