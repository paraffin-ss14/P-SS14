using System.IO;
using Content.Shared.Station.Components;
using Robust.Shared.GameStates;
using System.Threading.Tasks;
using Robust.Shared.EntitySerialization;
using Robust.Shared.Serialization;
using Robust.Shared.Serialization.Markdown;
using Robust.Shared.Serialization.Markdown.Mapping;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;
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

    // Capture on the main thread. The worker only owns immutable serialisation trees
    // and value copies of the index. It never follows EntityUid references.
    private Task<string>? _saveJob;

    private void PollSave(bool drain = false)
    {
        if (_saveJob is not { } job || !drain && !job.IsCompleted)
            return;
        _saveJob = null;
        try
        {
            Log.Info(job.GetAwaiter().GetResult());
        }
        catch (Exception e)
        {
            Log.Error($"Snapshot write failed: {e}");
        }
    }

    private void CheckSlot(ResPath path)
    {
        PollSave();
        if (_saveJob != null || _capture != null)
            throw new InvalidOperationException("Another snapshot is being written.");
        if (_resources.UserData.Exists(path))
            throw new InvalidOperationException("Slot exists. Choose a different name.");
        _resources.UserData.CreateDir(new ResPath("/multideck"));
    }

    private MappingDataNode Snapshot(EntityUid uid, FileCategory type)
    {
        var opts = SerializationOptions.Default;
        opts.Category = type;
        if (type == FileCategory.Map)
            opts.MissingEntityBehaviour = MissingEntityBehaviour.Ignore;
        var (node, category) = _deckLoader.SerializeEntitiesRecursive(SnapshotRoots(uid, type), opts);
        if (type != category)
            throw new InvalidOperationException("Unexpected snapshot category.");
        return node;
    }

    private HashSet<EntityUid> SnapshotRoots(EntityUid uid, FileCategory type)
    {
        // A map export owns only this map. Do not follow round-wide station
        // references into CentCom, deleted spawners, player minds or other maps.
        HashSet<EntityUid> roots = [uid];
        if (type == FileCategory.Map)
        {
            // Keep the nullspace records actually owned by this map. Other maps
            // and live user sessions are deliberately outside the snapshot.
            var members = AllEntityQuery<StationMemberComponent, TransformComponent>();
            while (members.MoveNext(out _, out var member, out var xf))
                if (xf.MapUid == uid && Exists(member.Station) && !TerminatingOrDeleted(member.Station))
                    roots.Add(member.Station);
            var chunks = AllEntityQuery<ChunkEntityComponent>();
            while (chunks.MoveNext(out var id, out var chunk))
                if (Exists(chunk.Root) && (chunk.Root == uid || Transform(chunk.Root).MapUid == uid))
                    roots.Add(id);
        }
        return roots;
    }

    // Runtime spawners can leave deleted occupants in saved containers. Drop
    // only dangling entity IDs from known fields, never strings in arbitrary data.
    private static void NormalizeMap(YamlNode root)
    {
        if (root is not YamlMappingNode map || !map.Children.TryGetValue("entities", out var groups))
            return;
        foreach (var group in ((YamlSequenceNode)groups).Children.OfType<YamlMappingNode>())
        foreach (var ent in ((YamlSequenceNode)group["entities"]).Children.OfType<YamlMappingNode>())
        {
            if (!ent.Children.TryGetValue("components", out var components))
                continue;
            foreach (var comp in ((YamlSequenceNode)components).Children.OfType<YamlMappingNode>())
            {
                if (!comp.Children.TryGetValue("type", out var name))
                    continue;
                switch (((YamlScalarNode)name).Value)
                {
                    case "ContainerContainer" when comp.Children.TryGetValue("containers", out var containers):
                        foreach (var c in ((YamlMappingNode)containers).Children.Values.OfType<YamlMappingNode>())
                        {
                            if (c.Children.TryGetValue("ents", out var values) && values is YamlSequenceNode ids)
                                for (var i = ids.Children.Count - 1; i >= 0; i--)
                                    if (ids.Children[i] is YamlScalarNode { Value: "invalid" })
                                        ids.Children.RemoveAt(i);
                        }
                        break;
                    case "Store":
                        // A portable store's original map or account may be outside
                        // this checkpoint. Keep the optional reference unset rather
                        // than granting ownership or refunds on a different map.
                        foreach (var field in new[] { "startingMap", "accountOwner" })
                            if (comp.Children.TryGetValue(field, out var value) && value is YamlScalarNode { Value: "invalid" })
                                comp.Children.Remove(field);
                        if (comp.Children.TryGetValue("boughtEntities", out var purchases) && purchases is YamlSequenceNode list)
                            for (var i = list.Children.Count - 1; i >= 0; i--)
                                if (list.Children[i] is YamlScalarNode { Value: "invalid" })
                                    list.Children.RemoveAt(i);
                        break;
                    case "StationCentcomm":
                    case "StationEmergencyShuttle":
                        foreach (var key in new[] { "mapEntity", "entity", "emergencyShuttle" })
                            if (comp.Children.TryGetValue(key, out var v) && v is YamlScalarNode { Value: "invalid" })
                                comp.Children.Remove(key);
                        break;
                }
            }
        }
    }

    private static void WriteSnapshot(Stream stream, MappingDataNode node, bool map = false)
    {
        using var writer = new StreamWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true);
        var root = node.ToYaml();
        if (map)
            NormalizeMap(root);
        var yaml = new YamlStream { new YamlDocument(root) };
        yaml.Save(new YamlMappingFix(new Emitter(writer)), false);
    }

    private string Submit(ResPath path, string name, Action<Stream> write)
    {
        var data = _resources.UserData;
        var temp = new ResPath($"/multideck/{Guid.NewGuid():N}.tmp");
        _saveJob = Task.Run(() =>
        {
            try
            {
                using (var stream = data.Open(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    write(stream);
                if (data.Exists(path))
                    throw new IOException("Slot exists.");
                data.Rename(temp, path);
                return $"Saved {name}";
            }
            finally
            {
                if (data.Exists(temp))
                    data.Delete(temp);
            }
        });
        return $"Writing {name}";
    }

    private string SaveStation(MapId id, string slot)
    {
        if (id == MapId.Nullspace || !_map.TryGetMap(id, out var map))
            throw new ArgumentException("Expected a map.");
        if (_players.Sessions.Any(s => s.AttachedEntity is { } actor && Transform(actor).MapID == id))
            throw new InvalidOperationException("Disembark players before saving the map.");
        _ = DeckSlot(slot);
        var path = new ResPath($"/multideck/map-{slot}.yml");
        CheckSlot(path);
        var data = Snapshot(map.Value, FileCategory.Map);
        return Submit(path, $"map {slot}", stream => WriteSnapshot(stream, data, map: true));
    }

    private string SaveShip(Ship ship, string slot)
    {
        var path = DeckSlot(slot);
        CheckSlot(path);
        if (ship.Falls.Count != 0 || ship.Trips.Count != 0 || _players.Sessions.Any(s =>
                s.AttachedEntity is { } actor && Transform(actor).GridUid is { } grid && ship.Grids.Contains(grid)))
            throw new InvalidOperationException("Disembark players and finish current trips first.");
        Flush(ship);
        if (ship.Layout.Count == 0)
            throw new InvalidOperationException("Cannot save an empty vessel.");
        var demo = ship.Demo;
        var holes = ship.Openings.ToArray();
        var decks = ship.Grids.Select(grid => Snapshot(grid, FileCategory.Grid)).ToArray();
        var name = $"{slot} levels={decks.Length} tiles={ship.Layout.Count} mass={ship.Layout.Mass}";
        return Submit(path, name, stream =>
        {
            using var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true);
            using (var index = new BinaryWriter(zip.CreateEntry("decks.bin").Open()))
            {
                index.Write(1);
                index.Write(decks.Length);
                index.Write(demo);
                index.Write(holes.Length);
                foreach (var hole in holes)
                {
                    index.Write(hole.Level);
                    index.Write(hole.At.X);
                    index.Write(hole.At.Y);
                }
            }
            for (var i = 0; i < decks.Length; i++)
            {
                using var output = zip.CreateEntry($"deck-{i}.yml", CompressionLevel.Fastest).Open();
                WriteSnapshot(output, decks[i]);
            }
        });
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
                ship.UpperMaps.Add(maps[i]);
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
