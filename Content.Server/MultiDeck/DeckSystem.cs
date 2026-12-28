using System.Linq;
using System.Numerics;
using Content.Server.Atmos.EntitySystems;
using Content.Server.Buckle.Systems;
using Content.Server.Popups;
using Content.Server.Shuttles.Systems;
using Content.Shared.Gravity;
using Content.Shared.Interaction;
using Content.Shared.MultiDeck;
using Content.Shared.Shuttles.Components;
using Content.Shared.Station.Components;
using Content.Shared.Wall;
using Robust.Server.Physics3D;
using Robust.Shared.Configuration;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Physics.Systems;

namespace Content.Server.MultiDeck;

/// <summary>
/// SS14 owns navigation, thrust and docking of the original grid. Each extra grid is an
/// isolated 2D view of a deck. Fixed regions in the vessel's local frame serve
/// all levels, including while the exterior grid rotates, docks or changes maps.
/// </summary>
public sealed partial class DeckSystem : EntitySystem
{
    [Dependency] private IConfigurationManager _cfg = default!;
    [Dependency] private SharedMapSystem _map = default!;
    [Dependency] private SharedTransformSystem _transform = default!;
    [Dependency] private SharedPhysicsSystem _physics = default!;
    [Dependency] private ShuttleSystem _shuttles = default!;
    [Dependency] private ITileDefinitionManager _tiles = default!;
    [Dependency] private EntityLookupSystem _lookup = default!;
    [Dependency] private BuckleSystem _buckle = default!;
    [Dependency] private AtmosphereSystem _atmos = default!;
    [Dependency] private PopupSystem _popups = default!;

    private const int MaxDecks = 8;
    private const float Step = 1f / 60f;
    private readonly Dictionary<EntityUid, Ship> _byGrid = new();
    private readonly List<Ship> _ships = new();
    private byte _scanPhase;
    private readonly record struct Cell(int Level, Vector2i At);
    private sealed class Ship(EntityUid root, PhysicsWorld3D.DeckTerrain layout, PhysicsWorld3D world)
    {
        public readonly EntityUid Root = root;
        public readonly PhysicsWorld3D.DeckTerrain Layout = layout;
        public readonly PhysicsWorld3D World = world;
        public readonly List<EntityUid> Grids = [root];
        // Maps created solely for upper levels, indexed like Grids. Never own the base map.
        public readonly List<EntityUid> UpperMaps = [default];
        public readonly UpperHull Upper = new();
        public readonly Dictionary<int, Plan> Plans = new();
        public uint Generation;
        public long PlanBuilds;
        public long PlanHits;
        public long LocalPlans;
        public long SightSent;
        public long SightSkipped;
        public long Repairs;
        public long Contacts;
        public float LastImpactJoules;
        public int Breaches;
        public int Ignitions;
        public readonly HashSet<Cell> Ducts = new();
        public readonly HashSet<Cell> DirtyCells = new();
        public readonly HashSet<Cell> Openings = new();
        public readonly Dictionary<Sector, int> Sectors = new();
        public bool SectorsDirty = true;
        public long IdleShaftScans;
        public long BalancedVents;
        public readonly HashSet<Vector2i> OccupiedShafts = new();
        public readonly Dictionary<EntityUid, Fall> Falls = new();
        public readonly List<LiftTrip> Trips = new();
        public float Accumulator;
        public float Scan;
        public int Landed;
        public float LastDrop;
        public float Exchanged;
        public int Rebuilds;
        public bool Demo;
        public readonly Dictionary<EntityUid, EntityCoordinates> Returns = new();
        public float AirDelay = 1;
    }

    public override void Initialize()
    {
        base.Initialize();
        Subs.CVar(_cfg, DeckCVars.FullPlans, OnPlanModeChanged, true);
        SubscribeNetworkEvent<DeckLiftSelectEvent>(OnLiftChoice);
        SubscribeNetworkEvent<DeckPlanRequest>(OnPlanRequest);
        SubscribeLocalEvent<TileChangedEvent>(OnTile);
        SubscribeLocalEvent<WallComponent, ComponentStartup>(OnWallStart);
        SubscribeLocalEvent<WallComponent, ComponentShutdown>(OnWallStop);
        SubscribeLocalEvent<WallComponent, AnchorStateChangedEvent>(OnWallAnchor);
        SubscribeLocalEvent<DeckAccessComponent, InteractHandEvent>(OnAccess);
        SubscribeLocalEvent<DeckAccessComponent, ComponentStartup>(OnPadStart);
        SubscribeLocalEvent<DeckAccessComponent, ComponentShutdown>(OnPadStop);
        SubscribeLocalEvent<DeckAccessComponent, AnchorStateChangedEvent>(OnPadAnchor);
        SubscribeLocalEvent<DeckHatchComponent, InteractHandEvent>(OnHatch);
        SubscribeLocalEvent<DeckHatchComponent, ComponentShutdown>(OnHatchStop);
        SubscribeLocalEvent<DeckHatchComponent, AnchorStateChangedEvent>(OnHatchAnchor);
    }

    private bool Enabled => _cfg.GetCVar(Physics3DCVars.Enabled);
    private float Gravity
    {
        get
        {
            var g = _cfg.GetCVar(Physics3DCVars.Gravity);
            return float.IsFinite(g) ? Math.Clamp(g, 0, 1000) : 0;
        }
    }
    private static Vector2 Center(Vector2i at) => new(at.X + .5f, at.Y + .5f);
    private static Vector2i CellAt(Vector2 p) => new((int)MathF.Floor(p.X), (int)MathF.Floor(p.Y));

    private bool Solid(EntityUid grid, Vector2i at)
        => TryComp<MapGridComponent>(grid, out var mapGrid) &&
           !_map.GetTileRef(grid, mapGrid, at).Tile.IsEmpty;

    private EntityUid? Anchored<T>(EntityUid grid, Vector2i at) where T : Component
    {
        var e = _map.GetAnchoredEntities(grid, Comp<MapGridComponent>(grid), at);
        while (e.MoveNext(out var uid))
        {
            if (!TerminatingOrDeleted(uid.Value) && HasComp<T>(uid.Value))
                return uid.Value;
        }

        return null;
    }

    private bool IsHole(EntityUid grid, Vector2i at)
        => !Solid(grid, at) || (Anchored<DeckHatchComponent>(grid, at) is { } hatch &&
            Comp<DeckHatchComponent>(hatch).Open);

    private bool Clear(EntityUid grid, Vector2i at)
        => !IsHole(grid, at) && Anchored<WallComponent>(grid, at) == null;

    private DeckTile ReadCell(EntityUid grid, Vector2i at)
        => IsHole(grid, at) ? DeckTile.Empty :
            Anchored<WallComponent>(grid, at) != null ? DeckTile.Wall : DeckTile.Floor;

    private bool IsDeckBase(EntityUid grid)
        => !HasComp<MapComponent>(grid) &&
           (HasComp<ShuttleComponent>(grid) || HasComp<StationMemberComponent>(grid));

    private Ship Register(EntityUid root)
    {
        if (_byGrid.TryGetValue(root, out var current))
            return current;
        if (!Enabled || !IsDeckBase(root) ||
            !TryComp<MapGridComponent>(root, out var grid))
            throw new InvalidOperationException("Expected a shuttle or station grid and physics3d.enabled=true.");

        var world = new PhysicsWorld3D(-Vector3.UnitZ * Gravity);
        PhysicsWorld3D.DeckTerrain layout;
        try
        {
            layout = world.CreateDeckTerrain(root);
            foreach (var tile in _map.GetAllTiles(root, grid))
            {
                var at = tile.GridIndices;
                layout.Set(new DeckCell(at.X, at.Y, 0, ReadCell(root, at)));
            }
            if (layout.Count == 0)
                throw new InvalidOperationException("Cannot register an empty grid.");
            layout.Flush();
        }
        catch
        {
            world.Dispose();
            throw;
        }

        // Separate the first shaft scans of ships spawned in a single tick.
        // Subsequent updates retain the normal 150 ms scan interval.
        var ship = new Ship(root, layout, world) { Scan = _scanPhase * .035f };
        _scanPhase = (byte)((_scanPhase + 1) % 5);
        _ships.Add(ship);
        _byGrid.Add(root, ship);
        UpdateLevels(ship);
        return ship;
    }

    private void UpdateLevels(Ship ship)
    {
        ship.Generation++;
        for (var i = 0; i < ship.Grids.Count; i++)
        {
            var grid = ship.Grids[i];
            var deck = EnsureComp<DeckLevelComponent>(grid);
            deck.Index = i;
            deck.Count = ship.Grids.Count;
            deck.FullPlans = _fullPlans;
            deck.Generation = ship.Generation;
            Dirty(grid, deck);
        }
    }

    private EntityUid AddDeck(Ship ship, Vector2i around, int radius)
    {
        if (ship.Grids.Count >= MaxDecks)
            throw new InvalidOperationException("The deck limit has been reached.");
        var map = _map.CreateMap(out var id);
        try
        {
            var grid = _map.CreateGridEntity(id);
            _shuttles.Disable(grid.Owner);
            var gravity = EnsureComp<GravityComponent>(grid.Owner);
            gravity.Inherent = true;
            gravity.Enabled = true;
            Dirty(grid.Owner, gravity);
            BuildPlatform(grid.Owner, around, radius);
            var index = ship.Grids.Count;
            ship.Grids.Add(grid.Owner);
            ship.UpperMaps.Add(map);
            _byGrid.Add(grid.Owner, ship);
            foreach (var tile in _map.GetAllTiles(grid.Owner, grid.Comp))
                ship.DirtyCells.Add(new Cell(index, tile.GridIndices));
            UpdateLevels(ship);
            return grid.Owner;
        }
        catch
        {
            QueueDel(map);
            throw;
        }
    }

    private void BuildPlatform(EntityUid grid, Vector2i around, int radius)
    {
        var floor = new Tile(_tiles["FloorSteel"].TileId);
        var tiles = new List<(Vector2i, Tile)>();
        for (var x = -radius; x <= radius; x++)
        for (var y = -radius; y <= radius; y++)
            tiles.Add((around + new Vector2i(x, y), floor));
        _map.SetTiles(grid, Comp<MapGridComponent>(grid), tiles);
    }

    private void OnTile(ref TileChangedEvent ev)
    {
        if (!_byGrid.TryGetValue(ev.Entity.Owner, out var ship))
            return;
        var level = ship.Grids.IndexOf(ev.Entity.Owner);
        foreach (var change in ev.Changes)
        {
            if (change.NewTile.IsEmpty != change.OldTile.IsEmpty)
                ship.DirtyCells.Add(new Cell(level, change.GridIndices));
        }
    }

    private void Mark(EntityUid uid)
    {
        if (TryComp(uid, out TransformComponent? xf) && xf.GridUid is { } grid &&
            _byGrid.TryGetValue(grid, out var ship))
            ship.DirtyCells.Add(new Cell(ship.Grids.IndexOf(grid), CellAt(xf.LocalPosition)));
    }

    private void OnPadStart(Entity<DeckAccessComponent> ent, ref ComponentStartup ev) => Mark(ent.Owner);
    private void OnPadStop(Entity<DeckAccessComponent> ent, ref ComponentShutdown ev) => Mark(ent.Owner);
    private void OnPadAnchor(Entity<DeckAccessComponent> ent, ref AnchorStateChangedEvent ev) => Mark(ent.Owner);
    private void OnWallStart(Entity<WallComponent> ent, ref ComponentStartup ev) => Mark(ent.Owner);
    private void OnWallStop(Entity<WallComponent> ent, ref ComponentShutdown ev) => Mark(ent.Owner);
    private void OnWallAnchor(Entity<WallComponent> ent, ref AnchorStateChangedEvent ev) => Mark(ent.Owner);
    private void OnHatchStop(Entity<DeckHatchComponent> ent, ref ComponentShutdown ev) => Mark(ent.Owner);
    private void OnHatchAnchor(Entity<DeckHatchComponent> ent, ref AnchorStateChangedEvent ev)
    {
        if (!Transform(ent.Owner).Anchored && ent.Comp.Open)
        {
            ent.Comp.Open = false;
            Dirty(ent);
        }
        Mark(ent.Owner);
    }

    private void Flush(Ship ship, bool removedUpper = false)
    {
        if (!removedUpper && ship.DirtyCells.Count == 0)
            return;

        var changed = removedUpper;
        var upperChanged = removedUpper;
        var invalidated = 0;
        foreach (var cell in ship.DirtyCells)
        {
            var bit = 1 << cell.Level;
            if ((invalidated & bit) == 0)
            {
                ship.Plans.Remove(cell.Level);
                invalidated |= bit;
            }
            var type = ReadCell(ship.Grids[cell.Level], cell.At);
            if (ship.Layout.Set(new DeckCell(cell.At.X, cell.At.Y, cell.Level, type)))
            {
                changed = true;
                upperChanged |= cell.Level > 0;
            }
            if (type == DeckTile.Empty && cell.Level > 0)
                ship.SectorsDirty |= ship.Openings.Add(cell);
            else
                ship.SectorsDirty |= ship.Openings.Remove(cell);
        }

        ship.DirtyCells.Clear();
        if (changed && ship.Layout.Count > 0)
        {
            ship.Layout.Flush();
            if (upperChanged)
                ship.Upper.Rebuild(ship.Layout);
            ship.Rebuilds++;
        }
    }

    private void Release(Ship ship)
    {
        CancelTransit(ship, 0);
        foreach (var grid in ship.Grids)
        {
            _byGrid.Remove(grid);
            if (!TerminatingOrDeleted(grid))
                RemComp<DeckLevelComponent>(grid);
        }
        ship.World.Dispose();
        _ships.Remove(ship);
    }

    public override void Update(float frameTime)
    {
        base.Update(frameTime);
        PollSave();
        StepAutosave(frameTime);
        for (var i = _ships.Count - 1; i >= 0; i--)
        {
            var ship = _ships[i];
            if (TerminatingOrDeleted(ship.Root))
            {
                Release(ship);
                continue;
            }
            for (var level = 1; level < ship.Grids.Count; level++)
            {
                if (!TerminatingOrDeleted(ship.Grids[level])) continue;
                RepairLevels(ship, level);
                break;
            }

            var root = Transform(ship.Root);
            if (_map.IsPaused(root.MapID))
                continue;
            Flush(ship);
            if (ship.Layout.Count == 0)
            {
                Release(ship);
                continue;
            }
            if (ship.Demo && ship.AirDelay > 0 && (ship.AirDelay -= frameTime) <= 0)
                PrimeCabins(ship);
            UpdateTransit(ship, frameTime);
        }
        UpdateExteriors(frameTime);
        CheckRisers();
        StepNavigation(frameTime);
        UpdateSight(frameTime);
        StepObservers();
        StepStationRun();
    }

    public override void Shutdown()
    {
        CancelCapture();
        PollSave(drain: true);
        foreach (var ship in _ships)
            ship.World.Dispose();
        _viewers.Clear();
        _ships.Clear();
        _byGrid.Clear();
        base.Shutdown();
    }
}
