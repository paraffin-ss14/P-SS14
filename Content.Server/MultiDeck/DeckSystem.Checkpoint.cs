using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;
using Robust.Shared.EntitySerialization;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Serialization.Markdown.Mapping;
using Robust.Shared.Utility;

namespace Content.Server.MultiDeck;

// Short-lived, server-only index. Included in the YAML tree, never in player state.
[RegisterComponent]
public sealed partial class DeckSnapshotIdComponent : Component
{
    [DataField] public int Key;
}

public sealed partial class DeckSystem
{
    private static readonly ResPath RecoveryDir = new("/multideck/checkpoints");
    private MapId _autoMap;
    private EntityUid? _autoEntity;
    private int _period;
    private float _remaining;
    private sealed record ArchiveShip(int Root, bool Demo, Cell[] Holes, Cell[] Vents,
        (int Lower,int Upper)[] Risers, MappingDataNode[] Decks);

    private string Autosave(MapId id, int seconds, bool sliced)
    {
        if (seconds == 0)
        {
            CancelCapture();
            _autoEntity = null;
            return "Autosave disabled";
        }
        if (seconds is < 30 or > 43200 || id == MapId.Nullspace || !_map.TryGetMap(id,out var map))
            throw new ArgumentException("Expected a live map and 30..43200 seconds, or 0 to stop.");
        CancelCapture();
        _sliced = sliced;
        _autoMap = id;
        _autoEntity = map;
        _period = seconds;
        _remaining = 0;
        return $"Autosave map={id} period={seconds} sliced={sliced}";
    }

    private void StepAutosave(float dt)
    {
        if (_capture != null)
        {
            AdvanceCapture();
            return;
        }
        if (_autoEntity is not { } map || (_remaining -= dt) > 0) return;
        if (!_map.TryGetMap(_autoMap,out var active) || active != map || TerminatingOrDeleted(map))
        {
            _autoEntity = null;
            return;
        }
        _remaining = _period;
        if (_saveJob != null || _map.IsPaused(_autoMap) || _observers.Length > 0) return;
        var ships = _ships.Where(s => Transform(s.Root).MapID == _autoMap).ToArray();
        if (ships.Any(s => s.Trips.Count > 0 || s.Falls.Count > 0) ||
            _journeys.Values.Any(j=>ships.Contains(j.Ship)) ||
            _players.Sessions.Any(s=>s.AttachedEntity is { } actor &&
                (Transform(actor).MapID == _autoMap ||
                 Transform(actor).GridUid is { } grid && ships.Any(ship=>ship.Grids.Contains(grid)))))
        {
            Log.Info("Checkpoint deferred during travel or while players are aboard.");
            return;
        }
        _capture = CaptureCheckpoint(map, ships).GetEnumerator();
        AdvanceCapture();
    }

    private IEnumerable<bool> CaptureCheckpoint(EntityUid map, Ship[] ships)
    {
        var keys = new Dictionary<EntityUid,int>();
        int MarkEntity(EntityUid uid)
        {
            if (keys.TryGetValue(uid,out var old)) return old;
            var index = keys.Count + 1;
            AddComp<DeckSnapshotIdComponent>(uid).Key = index;
            keys.Add(uid,index);
            return index;
        }

        try
        {
            var images = new List<ArchiveShip>();
            foreach (var ship in ships)
            {
                Flush(ship);
                var links = _risers.Where(r=>r.Ship == ship)
                    .Select(r=>(MarkEntity(r.Lower.Owner),MarkEntity(r.Upper.Owner))).ToArray();
                var decks = ship.Grids.Skip(1).Select(g=>Snapshot(g,FileCategory.Grid)).ToArray();
                images.Add(new ArchiveShip(MarkEntity(ship.Root),ship.Demo,ship.Openings.ToArray(),
                    ship.Ducts.ToArray(),links,decks));
            }
            MappingDataNode? station = null;
            if (_sliced)
            {
                foreach (var step in CaptureMap(map, ships, value => station = value))
                    yield return step;
            }
            else
                station = Snapshot(map,FileCategory.Map);
            if (station == null)
                throw new InvalidOperationException("Incomplete station snapshot.");
            var data = _resources.UserData;
            data.CreateDir(new ResPath("/multideck"));
            data.CreateDir(RecoveryDir);
            _saveJob = Task.Run(() =>
            {
                var temp = RecoveryDir / $"{Guid.NewGuid():N}.tmp";
                try
                {
                    using (var file = data.Open(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
                    using (var archive = new ZipArchive(file,ZipArchiveMode.Create))
                    {
                        using (var output = archive.CreateEntry("station.yml",CompressionLevel.Fastest).Open())
                            WriteSnapshot(output,station,true);
                        using var indexStream = new MemoryStream();
                        using var writer = new BinaryWriter(indexStream);
                        writer.Write(1);
                        writer.Write(images.Count);
                        foreach (var image in images)
                        {
                            writer.Write(image.Root);
                            writer.Write(image.Demo);
                            writer.Write(image.Decks.Length);
                            foreach (var cells in new[] { image.Holes, image.Vents })
                            {
                                writer.Write(cells.Length);
                                foreach (var cell in cells)
                                {
                                    writer.Write(cell.Level);
                                    writer.Write(cell.At.X);
                                    writer.Write(cell.At.Y);
                                }
                            }
                            writer.Write(image.Risers.Length);
                            foreach (var pair in image.Risers)
                            {
                                writer.Write(pair.Lower);
                                writer.Write(pair.Upper);
                            }
                            for (var i = 0; i < image.Decks.Length; i++)
                            {
                                using var output = archive.CreateEntry($"{image.Root}-{i}.yml",CompressionLevel.Fastest).Open();
                                WriteSnapshot(output,image.Decks[i]);
                            }
                        }
                        writer.Flush();
                        using var index = archive.CreateEntry("index.bin").Open();
                        indexStream.Position = 0;
                        indexStream.CopyTo(index);
                    }
                    string hash;
                    using (var file = data.Open(temp,FileMode.Open,FileAccess.Read,FileShare.Read))
                        hash = Convert.ToHexString(SHA256.HashData(file));
                    var name = $"{DateTime.UtcNow.Ticks:D19}-{hash}.zip";
                    data.Rename(temp,RecoveryDir / name);
                    foreach (var obsolete in Checkpoints().Skip(3))
                        data.Delete(RecoveryDir / obsolete);
                    return $"Checkpoint saved ships={images.Count} file={name}";
                }
                finally
                {
                    if (data.Exists(temp)) data.Delete(temp);
                }
            });
        }
        finally
        {
            foreach (var id in keys.Keys)
                if (!TerminatingOrDeleted(id))
                    RemComp<DeckSnapshotIdComponent>(id);
        }
    }

    private string[] Checkpoints()
        => _resources.UserData.DirectoryEntries(RecoveryDir)
            .Where(s=>s.Length == 88 && s[19] == '-' && s.EndsWith(".zip",StringComparison.Ordinal) &&
                s[..19].All(char.IsAsciiDigit) && s[20..84].All(char.IsAsciiHexDigit))
            .OrderDescending(StringComparer.Ordinal).ToArray();

    private string Recover()
    {
        PollSave();
        if (_saveJob != null || _capture != null) throw new InvalidOperationException("Wait for the current snapshot to finish.");
        foreach (var name in Checkpoints())
        {
            using var file = _resources.UserData.Open(RecoveryDir / name,FileMode.Open,FileAccess.Read,FileShare.Read);
            if (Convert.ToHexString(SHA256.HashData(file)) != name[20..84])
            {
                Log.Warning($"Skipping damaged checkpoint {name}");
                continue;
            }
            file.Position = 0;
            using var archive = new ZipArchive(file,ZipArchiveMode.Read);
            Stream OpenEntry(string key) => (archive.GetEntry(key) ?? throw new InvalidDataException(key)).Open();
            using var index = new BinaryReader(OpenEntry("index.bin"));
            int CountUpTo(int max)
            {
                var count = index.ReadInt32();
                return count < 0 || count > max ? throw new InvalidDataException("Invalid checkpoint count.") : count;
            }
            if (index.ReadInt32() != 1) throw new InvalidDataException("Unsupported checkpoint version.");
            var count = CountUpTo(4096);
            var maps = new HashSet<EntityUid>();
            var restored = new List<Ship>();
            try
            {
                using var reader = new StreamReader(OpenEntry("station.yml"));
                if (!_deckLoader.TryLoadMap(reader,name,out var map,out var grids))
                    throw new InvalidDataException("Unable to load station.");
                var mapUid = map.Value.Owner;
                maps.Add(mapUid);
                var keys = new Dictionary<int,EntityUid>();
                void ReadKeys()
                {
                    var q = AllEntityQuery<DeckSnapshotIdComponent,TransformComponent>();
                    while (q.MoveNext(out var uid,out var tag,out var xf))
                        if (xf.MapUid is { } parent && maps.Contains(parent))
                            keys[tag.Key] = uid;
                }
                ReadKeys();
                var links = new List<(int,int)>();
                for (var n = 0; n < count; n++)
                {
                    var key = index.ReadInt32();
                    if (!keys.TryGetValue(key,out var root)) throw new InvalidDataException("Missing ship.");
                    var ship = Register(root);
                    restored.Add(ship);
                    ship.Demo = index.ReadBoolean();
                    ship.AirDelay = 0;
                    var levels = CountUpTo(MaxDecks-1);
                    foreach (var set in new[] { ship.DirtyCells, ship.Ducts })
                    {
                        var cells = CountUpTo(1000000);
                        for (var i = 0; i < cells; i++)
                        {
                            var level = CountUpTo(levels);
                            if (level == 0) throw new InvalidDataException("Invalid level.");
                            set.Add(new Cell(level,new Vector2i(index.ReadInt32(),index.ReadInt32())));
                        }
                    }
                    var pairs = CountUpTo(100000);
                    for (var i = 0; i < pairs; i++) links.Add((index.ReadInt32(),index.ReadInt32()));
                    for (var i = 0; i < levels; i++)
                    {
                        var path = $"{key}-{i}.yml";
                        using var input = new StreamReader(OpenEntry(path));
                        var upperMap = _map.CreateMap(out var id);
                        maps.Add(upperMap);
                        if (!_deckLoader.TryLoadGrid(id,input,path,out var loaded))
                            throw new InvalidDataException("Missing deck.");
                        var grid = loaded.Value.Owner;
                        _shuttles.Disable(grid);
                        ship.Grids.Add(grid);
                        ship.UpperMaps.Add(upperMap);
                        _byGrid.Add(grid,ship);
                        foreach (var tile in _map.GetAllTiles(grid,Comp<MapGridComponent>(grid)))
                            ship.DirtyCells.Add(new Cell(i+1,tile.GridIndices));
                    }
                    UpdateLevels(ship);
                    Flush(ship);
                }
                ReadKeys();
                foreach (var (a,b) in links)
                {
                    if (!keys.TryGetValue(a,out var first) || !keys.TryGetValue(b,out var second))
                        throw new InvalidDataException("Missing riser endpoint.");
                    Connect(first,second,true);
                }
                foreach (var uid in keys.Values) RemComp<DeckSnapshotIdComponent>(uid);
                var firstShip = restored.Count == 0 ? "-" : GetNetEntity(restored[0].Root).ToString();
                return $"Recovered map={Transform(mapUid).MapID} grids={grids.Count} ships={count} base={firstShip}";
            }
            catch
            {
                foreach (var ship in restored) Release(ship);
                CheckRisers();
                foreach (var uid in maps) QueueDel(uid);
                throw;
            }
        }
        throw new InvalidOperationException("No intact checkpoint found.");
    }
}
