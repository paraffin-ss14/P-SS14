using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Numerics;
using Robust.Shared.ContentPack;
using Robust.Shared.EntitySerialization.Systems;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Utility;

namespace Content.Server.MultiDeck;

public sealed partial class DeckSystem
{
    [Dependency] private MapLoaderSystem _deckLoader = default!;
    [Dependency] private IResourceManager _resources = default!;

    private static ResPath DeckSlot(string slot)
    {
        if (slot.Length is < 1 or > 48 || slot.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-' && c != '_'))
            throw new ArgumentException("Use a slot name with 1 to 48 ASCII letters, numbers, - or _.");
        return new ResPath($"/multideck/ship-{slot}.zip");
    }

    // Only the local console can create or load a slot. The native SS14 serializer
    // stores each grid's full entity subtree. The index reconnects independent maps.
    private string SaveShip(Ship ship, string slot)
    {
        var path = DeckSlot(slot);
        var data = _resources.UserData;
        if (data.Exists(path))
            throw new InvalidOperationException("Slot exists. Choose a different name.");
        if (ship.Falls.Count != 0 || ship.Trips.Count != 0 || _players.Sessions.Any(s =>
                s.AttachedEntity is { } actor && Transform(actor).GridUid is { } grid && ship.Grids.Contains(grid)))
            throw new InvalidOperationException("Disembark players and finish current trips first.");
        Flush(ship);
        if (ship.Layout.Count == 0)
            throw new InvalidOperationException("Cannot save an empty vessel.");
        data.CreateDir(new ResPath("/multideck"));
        var temp = new ResPath($"/multideck/{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = data.Open(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Create))
            {
                using (var index = new BinaryWriter(zip.CreateEntry("decks.bin").Open()))
                {
                    index.Write(1);
                    index.Write(ship.Grids.Count);
                    index.Write(ship.Demo);
                    index.Write(ship.Openings.Count);
                    foreach (var hole in ship.Openings)
                    {
                        index.Write(hole.Level);
                        index.Write(hole.At.X);
                        index.Write(hole.At.Y);
                    }
                }
                for (var i = 0; i < ship.Grids.Count; i++)
                {
                    var entry = zip.CreateEntry($"deck-{i}.yml", CompressionLevel.Fastest);
                    using var writer = new StreamWriter(entry.Open());
                    if (!_deckLoader.TrySaveGrid(ship.Grids[i], writer))
                        throw new InvalidOperationException($"Could not save deck {i+1}.");
                }
            }
            data.Rename(temp, path);
        }
        finally
        {
            if (data.Exists(temp))
                data.Delete(temp);
        }
        return $"Saved {slot} levels={ship.Grids.Count} tiles={ship.Layout.Count} mass={ship.Layout.Mass}";
    }

    private string LoadShip(string slot, MapId target, Vector2 position)
    {
        if (!Enabled || target == MapId.Nullspace || !_map.TryGetMap(target, out _) || _map.IsPaused(target))
            throw new InvalidOperationException("Expected an active map with physics3d.enabled.");
        var data = _resources.UserData;
        var path = DeckSlot(slot);
        if (!data.Exists(path))
            throw new InvalidOperationException("No such vessel slot.");
        using var stream = data.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
        int levels;
        bool demo;
        var openings = new List<Cell>();
        using (var index = new BinaryReader((zip.GetEntry("decks.bin") ??
                   throw new InvalidDataException("Missing deck index.")).Open()))
        {
            if (index.ReadInt32() != 1 || (levels = index.ReadInt32()) is < 1 or > MaxDecks)
                throw new InvalidDataException("Unsupported deck index.");
            demo = index.ReadBoolean();
            var count = index.ReadInt32();
            if (count < 0 || count > 1000000)
                throw new InvalidDataException("Invalid opening count.");
            for (var i=0; i<count; i++)
            {
                var cell = new Cell(index.ReadInt32(), new Vector2i(index.ReadInt32(),index.ReadInt32()));
                if (cell.Level < 1 || cell.Level >= levels || cell.At.X is < -100000 or > 100000 ||
                    cell.At.Y is < -100000 or > 100000)
                    throw new InvalidDataException("Invalid opening coordinates.");
                openings.Add(cell);
            }
        }

        // Load in isolation first. Validate the full root bounds before moving it onto the live map.
        var maps = new List<EntityUid>();
        var grids = new List<EntityUid>();
        Ship? ship = null;
        try
        {
            for (var i = 0; i < levels; i++)
            {
                var entry = zip.GetEntry($"deck-{i}.yml") ?? throw new InvalidDataException("Missing grid.");
                var map = _map.CreateMap(out var id);
                maps.Add(map);
                using var reader = new StreamReader(entry.Open());
                if (!_deckLoader.TryLoadGrid(id, reader, entry.Name, out var loaded))
                    throw new InvalidOperationException($"Could not restore deck {i+1}.");
                var grid = loaded.Value.Owner;
                grids.Add(grid);
                if (i > 0)
                    _shuttles.Disable(grid);
            }

            var root = grids[0];
            var box = Comp<MapGridComponent>(root).LocalAABB;
            var radius = MathF.Max(1f, Vector2.Max(Vector2.Abs(box.BottomLeft), Vector2.Abs(box.TopRight)).Length());
            if (_lookup.GetEntitiesInRange(new MapCoordinates(position, target), radius + 1).Count != 0)
                throw new InvalidOperationException("The destination is obstructed.");
            _transform.SetCoordinates(root, new EntityCoordinates(_map.GetMap(target), position));
            ship = Register(root);
            ship.Demo = demo;
            ship.AirDelay = 0;
            for (var i = 1; i < levels; i++)
            {
                var grid = grids[i];
                ship.Grids.Add(grid);
                _byGrid.Add(grid,ship);
                foreach (var tile in _map.GetAllTiles(grid, Comp<MapGridComponent>(grid)))
                    ship.DirtyCells.Add(new Cell(i, tile.GridIndices));
            }
            foreach (var cell in openings)
                ship.DirtyCells.Add(cell);
            UpdateLevels(ship);
            Flush(ship);
            QueueDel(maps[0]);
            return $"Loaded {slot} base={GetNetEntity(root)} levels={levels} tiles={ship.Layout.Count} mass={ship.Layout.Mass}";
        }
        catch
        {
            if (ship != null)
                Release(ship);
            if (grids.Count > 0 && !TerminatingOrDeleted(grids[0]))
                QueueDel(grids[0]);
            foreach (var map in maps)
                if (!TerminatingOrDeleted(map))
                    QueueDel(map);
            throw;
        }
    }
}
