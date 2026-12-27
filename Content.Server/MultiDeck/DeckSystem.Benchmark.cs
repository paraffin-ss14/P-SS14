using System.Diagnostics;
using System.Numerics;
using Content.Server.NPC.Systems;
using Content.Server.Power.Components;
using Content.Shared.Atmos.Components;
using Content.Shared.Chemistry.EntitySystems;
using Content.Shared.FixedPoint;
using Content.Shared.NPC;
using Robust.Server;
using Robust.Shared.Map;

namespace Content.Server.MultiDeck;

public sealed partial class DeckSystem
{
    [Dependency] private NPCSystem _npc = default!;
    [Dependency] private SharedSolutionContainerSystem _solutions = default!;

    private sealed class StationRun(Ship[] ships, int ticks)
    {
        public readonly Ship[] Ships = ships;
        public readonly double[] Intervals = new double[ticks];
        public int Position = -90;
        public long Last;
        public long Allocated;
        public long Shares;
        public long Routes;
        public int Reactions;
        public int PeakNpc;
        public int PeakTiles;
        public long Sleeping;
        public long IdleNav;
        public double Sum;
    }

    private StationRun? _run;
    private bool _endurance;

    private string StartStationRun(MapId map, int vessels, int ticks, bool repeat = false)
    {
        if (_run != null || vessels is < 1 or > 12 || ticks is < 120 or > 3600 ||
            !_map.TryGetMap(map, out _) || _map.IsPaused(map) || !Enabled)
            throw new InvalidOperationException("Choose an active map, 1..12 ships and 120..3600 ticks.");
        Vector2 Position(int i) => new(5000 + 32 * i, 5000);
        for (var i = 0; i < vessels; i++)
            if (_lookup.GetEntitiesInRange(new MapCoordinates(Position(i), map), 10).Count != 0)
                throw new InvalidOperationException("Test area is occupied. Run in a fresh test round.");

        var ships = new Ship[vessels];
        for (var i = 0; i < vessels; i++)
        {
            Demo(map, Position(i));
            var ship = ships[i] = _ships[^1];
            for (var j = 0; j < 8; j++)
            {
                var at = new Vector2i(j % 4 - 2, j / 4 * 3 - 1);
                var mouse = SpawnAttachedTo("MobMouse", new EntityCoordinates(ship.Root, Center(at)));
                _npc.WakeNPC(mouse);
            }
            RunCommand(["vents", GetNetEntity(ship.Grids[1]).ToString(), "open"]);
        }
        _endurance = repeat;
        _run = new StationRun(ships, ticks);
        return $"Station benchmark ships={vessels} mice={vessels * 8} ticks={ticks} warmup=90";
    }

    private void StepStationRun()
    {
        if (_run is not { } run)
            return;
        foreach (var ship in run.Ships)
        {
            if (_byGrid.ContainsKey(ship.Root) && !TerminatingOrDeleted(ship.Root))
                continue;
            Log.Warning("Benchmark stopped after grid removal.");
            _run = null;
            return;
        }
        var now = Stopwatch.GetTimestamp();
        if (run.Position < 0)
        {
            if (++run.Position == 0)
            {
                run.Last = now;
                run.Allocated = GC.GetTotalAllocatedBytes(false);
                run.Shares = ServerBatch.ShareCalls;
                run.Routes = ServerBatch.PathCalls;
                run.Sleeping = _atmos.SleepingGridSteps;
                run.IdleNav = _paths.IdleNavFrames;
            }
            return;
        }

        var elapsed = Stopwatch.GetElapsedTime(run.Last, now).TotalMilliseconds;
        run.Last = now;
        run.Intervals[run.Position] = elapsed;
        run.Sum += elapsed;
        if (run.Position % 30 == 0)
        {
            var step = run.Position / 30;
            if (!_routeTestRunning)
                _ = CheckDemoRoutes(run.Ships[step % run.Ships.Length].Root);
            run.PeakNpc = Math.Max(run.PeakNpc, Count<ActiveNPCComponent>());
            var atmos = EntityQueryEnumerator<GridAtmosphereComponent>();
            var tiles = 0;
            while (atmos.MoveNext(out _, out var grid))
                tiles += grid.ActiveTiles.Count;
            run.PeakTiles = Math.Max(run.PeakTiles, tiles);
            foreach (var ship in run.Ships)
            {
                // Use the ordinary reagent and reaction systems for a real recipe.
                var beaker = SpawnAttachedTo("Beaker", new EntityCoordinates(ship.Root, new Vector2(1.5f,1.5f)));
                if (_solutions.TryGetSolution(beaker, "beaker", out var solution, out var contents))
                {
                    _solutions.TryAddReagent(solution.Value, "Coffee", FixedPoint2.New(2), out _);
                    _solutions.TryAddReagent(solution.Value, "Milk", FixedPoint2.New(2), out _);
                    if (contents.GetTotalPrototypeQuantity("CafeLatte") > FixedPoint2.Zero)
                        run.Reactions++;
                }
                QueueDel(beaker);
            }
        }
        if (++run.Position < run.Intervals.Length)
            return;
        _run = null;
        var count = run.Intervals.Length;
        if (_endurance) _run = new StationRun(run.Ships, count);
        var bytes = GC.GetTotalAllocatedBytes(false) - run.Allocated;
        Array.Sort(run.Intervals);
        var power = EntityQueryEnumerator<ApcPowerReceiverComponent>();
        var powered = 0;
        while (power.MoveNext(out _, out var receiver))
            if (receiver.Powered)
                powered++;

        Log.Info(FormattableString.Invariant($"Station result ticks={count} meanMs={run.Sum/count:F3} p95Ms={run.Intervals[(count*95-1)/100]:F3} maxMs={run.Intervals[^1]:F3} bytesPerTick={bytes/count} entities={EntityManager.EntityCount} activeNPC={run.PeakNpc} powered={powered} activeAir={run.PeakTiles} reactions={run.Reactions} gasShares={ServerBatch.ShareCalls-run.Shares} paths={ServerBatch.PathCalls-run.Routes} sleepingSteps={_atmos.SleepingGridSteps-run.Sleeping} idleNavFrames={_paths.IdleNavFrames-run.IdleNav} contacts={_deckContacts}"));
    }
}
