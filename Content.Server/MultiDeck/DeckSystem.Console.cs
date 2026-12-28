using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Content.Server.NPC.Pathfinding;
using Content.Server.Administration;
using Content.Shared.Administration;
using Content.Shared.ActionBlocker;
using Content.Shared.Atmos;
using Content.Shared.Gravity;
using Content.Shared.Interaction;
using Content.Shared.MultiDeck;
using Robust.Server.Player;
using Robust.Shared.Console;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;

namespace Content.Server.MultiDeck;

[AdminCommand(AdminFlags.Mapping)]
public sealed partial class DeckCommand : IConsoleCommand
{
    [Dependency] private IEntityManager _entities = default!;
    public string Command => "pdeck";
    public string Description => "Create and inspect a local multideck test shuttle.";
    public string Help => """
        pdeck demo MAP X Y
        pdeck impact MAP X Y [hard]
        pdeck peaks [LIMIT]
        pdeck observe GRID COUNT TICKS
        pdeck link LOWER_DEVICE UPPER_DEVICE
        pdeck unlink LOWER_DEVICE UPPER_DEVICE
        pdeck risers GRID
        pdeck utilitydemo BASE
        pdeck firetest BASE
        pdeck duct UPPER X Y open|close
        pdeck navigate NPC GRID X Y [stairs|lift]
        pdeck courier BASE stairs|lift
        pdeck bench MAP SHIPS TICKS [repeat]
        pdeck stopbench
        pdeck save GRID SLOT
        pdeck savemap MAP SLOT
        pdeck autosave MAP SECONDS [sliced]
        pdeck recover
        pdeck load SLOT MAP X Y
        pdeck board GRID [PLAYER]
        pdeck leave [PLAYER]
        pdeck stats GRID
        pdeck deckinfo GRID LEVEL
        pdeck sample GRID
        pdeck routes GRID
        pdeck vents UPPER_GRID open|close
        pdeck inspect ENTITY
        pdeck use ACCESS USER
        pdeck put ENTITY GRID X Y
        pdeck tile GRID X Y floor|empty
        """;

    public void Execute(IConsoleShell shell, string argStr, string[] args)
    {
        if (!shell.IsLocal)
        {
            shell.WriteError("Use the local server console.");
            return;
        }
        try
        {
            var result = _entities.System<DeckSystem>().RunCommand(args);
            shell.WriteLine(result ?? Help);
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or FormatException or OverflowException or System.IO.IOException or System.IO.InvalidDataException)
        {
            shell.WriteError(e.Message);
        }
    }
}

public sealed partial class DeckSystem
{
    [Dependency] private ActionBlockerSystem _blocker = default!;
    [Dependency] private IPlayerManager _players = default!;

    internal string? RunCommand(string[] args)
    {
        int Number(int index)
        {
            var value = int.Parse(args[index], CultureInfo.InvariantCulture);
            if (value is < -50000 or > 50000)
                throw new ArgumentOutOfRangeException(nameof(args));
            return value;
        }

        EntityUid Find(int index)
        {
            if (NetEntity.TryParse(args[index], out var net) && TryGetEntity(net, out var uid) &&
                !TerminatingOrDeleted(uid.Value))
                return uid.Value;
            throw new ArgumentException($"Unknown entity {args[index]}");
        }

        Ship Vessel(EntityUid grid)
            => _byGrid.TryGetValue(grid, out var s) ? s : throw new ArgumentException("Expected a registered deck grid.");

        EntityUid Player(string? name)
        {
            var users = _players.Sessions.Where(p => p.AttachedEntity != null &&
                (name == null || string.Equals(name, p.Name, StringComparison.OrdinalIgnoreCase))).ToArray();
            if (users.Length != 1 || users[0].AttachedEntity is not { } player ||
                !HasComp<Content.Shared.Mobs.Components.MobStateComponent>(player) || Transform(player).Anchored ||
                _buckle.IsBuckled(player) || HasComp<DeckFallingComponent>(player))
                throw new InvalidOperationException("Specify one connected player with a free, unbuckled character.");
            return player;
        }

        switch (args.FirstOrDefault())
        {
            case "routes" when args.Length == 2:
            {
                var grid = Find(1);
                if (!Vessel(grid).Demo || _routeTestRunning)
                    throw new InvalidOperationException("Choose a demo grid with no other route test running.");
                _ = CheckDemoRoutes(grid);
                return "Queued 64 routes.";
            }
            case "vents" when args.Length == 3 && args[2] is "open" or "close":
            {
                var grid = Find(1);
                var ship = Vessel(grid);
                if (!ship.Demo || ship.Grids.IndexOf(grid) != 1)
                    throw new InvalidOperationException("Choose the second deck of a demo vessel.");
                var open = args[2] == "open";
                var count = 0;
                foreach (var x in new[] { -3, -1, 1, 3 })
                foreach (var y in new[] { -2, 2 })
                {
                    var at = new Vector2i(x, y);
                    var hatch = Anchored<DeckHatchComponent>(grid, at);
                    if (hatch == null && open && Clear(grid, at) && Anchored<DeckAccessComponent>(grid, at) == null)
                        hatch = SpawnAttachedTo("PDeckHatch", new EntityCoordinates(grid, Center(at)));
                    if (hatch is not { } uid)
                        continue;
                    var comp = Comp<DeckHatchComponent>(uid);
                    comp.Open = open;
                    Dirty(uid, comp);
                    Mark(uid);
                    count++;
                }
                Flush(ship);
                return $"Vents={count} open={open}";
            }
            case "autosave" when args.Length == 3 || args.Length == 4 && args[3] == "sliced":
                return Autosave(new MapId(Number(1)),Number(2),args.Length == 4);
            case "recover" when args.Length == 1:
                return Recover();
            case "savemap" when args.Length == 3:
                return SaveStation(new MapId(Number(1)), args[2]);
            case "save" when args.Length == 3:
                return SaveShip(Vessel(Find(1)), args[2]);
            case "load" when args.Length == 5:
                return LoadShip(args[1], new MapId(Number(2)), new Vector2(Number(3), Number(4)));
            case "bench" when args.Length == 4 || args.Length == 5 && args[4] == "repeat":
                return StartStationRun(new MapId(Number(1)), Number(2), Number(3), args.Length == 5);
            case "stopbench":
                _endurance = false;
                _run = null;
                return "Benchmark stopped";
            case "observe" when args.Length == 4:
                return Observe(Find(1), Number(2), Number(3));
            case "link" or "unlink" when args.Length == 3:
                return Connect(Find(1), Find(2), args[0] == "link");
            case "risers" when args.Length == 2:
                return DescribeRisers(Vessel(Find(1)));
            case "firetest" when args.Length == 2:
                return FireTest(Vessel(Find(1)));
            case "utilitydemo" when args.Length == 2:
                return DemoUtilities(Vessel(Find(1)));
            case "duct" when args.Length == 5 && args[4] is "open" or "close":
                return Duct(Find(1),new Vector2i(Number(2),Number(3)),args[4]=="open");
            case "navigate" when args.Length == 5 || args.Length == 6 && args[5] is "stairs" or "lift":
                return Navigate(Find(1),Find(2),new Vector2i(Number(3),Number(4)),args.ElementAtOrDefault(5));
            case "courier" when args.Length == 3 && args[2] is "stairs" or "lift":
                return Courier(Vessel(Find(1)),args[2]);
            case "peaks" when args.Length is 1 or 2:
                return Robust.Server.SlowTicks.Report(args.Length == 1 ? 12 : Number(1));
            case "impact" when args.Length == 4 || args.Length == 5 && args[4] == "hard":
                return DemoImpact(new MapId(Number(1)), new Vector2(Number(2), Number(3)), args.Length == 5);
            case "demo" when args.Length == 4:
                return Demo(new MapId(Number(1)), new Vector2(Number(2), Number(3)));
            case "deckinfo" when args.Length == 3:
            {
                var ship = Vessel(Find(1));
                var level = Number(2) - 1;
                if (!ship.Demo || (uint)level >= ship.Grids.Count || TerminatingOrDeleted(ship.Grids[level]))
                    throw new ArgumentException("Choose an existing level of a demo vessel.");
                var revision = _fullPlans ? GetPlan(ship, level).Revision : 0;
                return $"deckgrid={GetNetEntity(ship.Grids[level])} revision={revision} builds={ship.PlanBuilds} generation={ship.Generation}";
            }
            case "stats" when args.Length == 2:
            {
                var ship = Vessel(Find(1));
                return FormattableString.Invariant($"levels={ship.Grids.Count} tiles={ship.Layout.Count} mass={ship.Layout.Mass:F1} rebuilds={ship.Rebuilds} openings={ship.Openings.Count} falls={ship.Falls.Count} landed={ship.Landed} drop={ship.LastDrop:F2} gasMoles={ship.Exchanged:F3} lifts={ship.Trips.Count} cabinKPa={Air(ship.Root, Vector2i.Zero)?.Pressure:F2} regions={ship.Layout.RegionCount} shapes={ship.Layout.ShapeCount} contacts={ship.Contacts} upperMass={ship.Upper.Mass} impactJ={ship.LastImpactJoules:F0} breaches={ship.Breaches} ducts={ship.Ducts.Count} ignitions={ship.Ignitions} idleShaftScans={ship.IdleShaftScans} balancedVents={ship.BalancedVents} planBuilds={ship.PlanBuilds} planHits={ship.PlanHits} localPlans={ship.LocalPlans} viewSent={ship.SightSent} viewSkipped={ship.SightSkipped} repairs={ship.Repairs} hullBatches={Robust.Server.Physics3D.UpperHull.NativePairBatches}");
            }
            case "board" when args.Length is 2 or 3:
            {
                var grid = Find(1);
                var ship = Vessel(grid);
                var player = Player(args.ElementAtOrDefault(2));
                var xf = Transform(player);
                if (!ship.Demo || !Clear(grid, new Vector2i(-2, 1)) ||
                    (xf.ParentUid != xf.GridUid && xf.ParentUid != xf.MapUid))
                    throw new InvalidOperationException("Expected a demo grid and a character outside containers.");

                ship.Returns.TryAdd(player, xf.Coordinates);
                Transfer(player, grid, new Vector2i(-2, 1));
                return $"Boarded {GetNetEntity(player)}.";
            }
            case "leave" when args.Length is 1 or 2:
            {
                var player = Player(args.ElementAtOrDefault(1));
                var xf = Transform(player);
                if (xf.GridUid is not { } grid || !Vessel(grid).Demo || xf.ParentUid != grid ||
                    !Vessel(grid).Returns.TryGetValue(player, out var saved) || !saved.IsValid(EntityManager) ||
                    TerminatingOrDeleted(saved.EntityId))
                    throw new InvalidOperationException("The original boarding location is unavailable.");
                if (HasComp<MapGridComponent>(saved.EntityId) && !Clear(saved.EntityId, CellAt(saved.Position)))
                    throw new InvalidOperationException("The original boarding location is blocked.");

                _transform.SetCoordinates(player, saved);
                Vessel(grid).Returns.Remove(player);
                return $"Returned {GetNetEntity(player)}.";
            }
            case "sample" when args.Length == 2:
            {
                var ship = Vessel(Find(1));
                if (!ship.Demo)
                    throw new InvalidOperationException("Only a demo vessel accepts sample passengers.");
                var crew = SpawnAttachedTo("MobHuman", new EntityCoordinates(ship.Root, Center(new Vector2i(-2, 1))));
                var cargo = SpawnAttachedTo("Crowbar", new EntityCoordinates(ship.Root, Center(new Vector2i(2, 0))));
                return $"crew={GetNetEntity(crew)} cargo={GetNetEntity(cargo)}";
            }
            case "use" when args.Length == 3:
            {
                var pad = Find(1);
                var user = Find(2);
                if ((!HasComp<DeckAccessComponent>(pad) && !HasComp<DeckHatchComponent>(pad)) ||
                    Transform(pad).GridUid is not { } grid || !Vessel(grid).Demo ||
                    !Near(user, grid, CellAt(Transform(pad).LocalPosition)))
                    throw new InvalidOperationException("Move the passenger next to a demo device.");
                var ev = new InteractHandEvent(user, pad);
                RaiseLocalEvent(pad, ev);
                return $"handled={ev.Handled}";
            }
            case "inspect" when args.Length == 2:
            {
                var uid = Find(1);
                var xf = Transform(uid);
                var level = TryComp<DeckLevelComponent>(xf.GridUid, out var deck) ? deck.Index + 1 : 0;
                return $"level={level} falling={HasComp<DeckFallingComponent>(uid)} local={xf.LocalPosition} grid={GetNetEntity(xf.GridUid)} mobile={_blocker.CanMove(uid)}";
            }
            case "put" when args.Length == 5:
            {
                var uid = Find(1);
                var grid = Find(2);
                var at = new Vector2i(Number(3), Number(4));
                if (!Vessel(grid).Demo || Transform(uid).GridUid is not { } current ||
                    Vessel(current) != Vessel(grid) || !CanTravel(uid, current) || !Solid(grid, at) ||
                    HasComp<DeckFallingComponent>(uid))
                    throw new InvalidOperationException("Expected a loose object on this test vessel and a floor.");
                Transfer(uid, grid, at);
                return $"Moved {GetNetEntity(uid)}.";
            }
            case "tile" when args.Length == 5 && args[4] is "floor" or "empty":
            {
                var grid = Find(1);
                var at = new Vector2i(Number(2), Number(3));
                if (!Vessel(grid).Demo || Math.Abs(at.X) > 3 || Math.Abs(at.Y) > 3 ||
                    Anchored<DeckAccessComponent>(grid, at) != null || Anchored<DeckHatchComponent>(grid, at) != null)
                    throw new InvalidOperationException("Choose a free interior cell of a demo grid.");
                _map.SetTile(grid, Comp<MapGridComponent>(grid), at,
                    args[4] == "empty" ? Tile.Empty : new Tile(_tiles["FloorSteel"].TileId));
                return $"Set {args[4]}.";
            }
            default:
                return null;
        }
    }

    [Dependency] private PathfindingSystem _paths = default!;
    private bool _routeTestRunning;

    private async Task CheckDemoRoutes(EntityUid grid)
    {
        _routeTestRunning = true;
        try
        {
            var requests = new Task<PathResultEvent>[64];
            for (var i = 0; i < requests.Length; i++)
            {
                var start = new EntityCoordinates(grid, Center(new Vector2i(-3, i % 7 - 3)));
                var end = new EntityCoordinates(grid, Center(new Vector2i(3, (i / 7) % 7 - 3)));
                requests[i] = _paths.GetPath(start, end, 0, 0, 0, CancellationToken.None);
            }
            var paths = await Task.WhenAll(requests);
            var found = paths.Count(p => p.Result == PathResult.Path && p.Path.Count > 0);
            Log.Info($"Demo routes found={found} total={paths.Length}");
        }
        catch (Exception e)
        {
            Log.Error($"Demo routes failed: {e}");
        }
        finally
        {
            _routeTestRunning = false;
        }
    }

    private string Demo(MapId id, Vector2 position)
    {
        if (!Enabled || id == MapId.Nullspace || !_map.TryGetMap(id, out _) || _map.IsPaused(id))
            throw new InvalidOperationException("Enable physics3d and choose a running map.");
        if (_lookup.GetEntitiesInRange(new MapCoordinates(position, id), 8).Count != 0)
            throw new InvalidOperationException("Choose an empty area at least 8 metres from other objects.");

        var root = _map.CreateGridEntity(id).Owner;
        _transform.SetWorldPosition(root, position);
        BuildPlatform(root, Vector2i.Zero, 4);
        var gravity = EnsureComp<GravityComponent>(root);
        gravity.Inherent = true;
        gravity.Enabled = true;
        Dirty(root, gravity);

        var ship = Register(root);
        ship.Demo = true;
        var top = AddDeck(ship, Vector2i.Zero, 4);
        EntityUid Spawn(EntityUid grid, string prototype, int x, int y)
            => SpawnAttachedTo(prototype, new EntityCoordinates(grid, Center(new Vector2i(x, y))));
        foreach (var grid in ship.Grids)
        {
            Spawn(grid, "AlwaysPoweredLightLED", 0, 3);
            for (var x = -4; x <= 4; x++)
            for (var y = -4; y <= 4; y++)
            {
                if (Math.Abs(x) == 4 || Math.Abs(y) == 4)
                    Spawn(grid, "WallSolid", x, y);
            }
        }

        var up = Spawn(root, "PDeckStairs", -2, 0);
        var down = Spawn(top, "PDeckStairsDown", -2, 0);
        var lift = Spawn(root, "PDeckLift", 2, 0);
        var back = Spawn(top, "PDeckLiftDown", 2, 0);
        var hatch = Spawn(top, "PDeckHatch", 0, 0);
        var build = Spawn(top, "PDeckStairs", -2, 2);
        return $"base={GetNetEntity(root)} upper={GetNetEntity(top)} up={GetNetEntity(up)} down={GetNetEntity(down)} lift={GetNetEntity(lift)} back={GetNetEntity(back)} hatch={GetNetEntity(hatch)} build={GetNetEntity(build)}";
    }

    /// <summary>Initial air is supplied only once in the sealed operator demo, never by a construction recipe.</summary>
    private void PrimeCabins(Ship ship)
    {
        foreach (var grid in ship.Grids.Take(2))
        for (var x = -3; x <= 3; x++)
        for (var y = -3; y <= 3; y++)
        {
            if (Air(grid, new Vector2i(x, y), true) is not { Immutable: false } gas)
                continue;
            gas.Temperature = Atmospherics.T20C;
            gas.SetMoles(Gas.Oxygen, Atmospherics.OxygenMolesStandard);
            gas.SetMoles(Gas.Nitrogen, Atmospherics.NitrogenMolesStandard);
        }
    }
}
