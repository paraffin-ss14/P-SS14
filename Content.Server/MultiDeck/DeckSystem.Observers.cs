using System.Diagnostics;
using System.Numerics;
using Robust.Server.GameStates;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;

namespace Content.Server.MultiDeck;

public sealed partial class DeckSystem
{
#if FULL_RELEASE
    private static readonly EntityUid[] _observers = [];
    private static string Observe(EntityUid grid, int count, int ticks)
        => throw new InvalidOperationException("Use a development build.");
    private static void StepObservers() { }
#else
    [Dependency] private IServerGameStateManager _stateManager = default!;
    private EntityUid[] _observers = [];
    private EntityUid _observerGrid;
    private double[] _times = [];
    private long _previous;
    private int _sample;

    private string Observe(EntityUid grid, int count, int ticks)
    {
        if (_observers.Length > 0 || !HasComp<MapGridComponent>(grid) || count is < 1 or > 300 ||
            ticks is < 60 or > 3600 || _stateManager is not ServerGameStateManager server ||
            Environment.GetEnvironmentVariable("P_DECK_LAB") != "1")
            throw new InvalidOperationException("Use an isolated P_DECK_LAB=1 development server, a grid and 1..300 observers for 60..3600 ticks.");
        var eyes = new List<EntityUid>();
        try
        {
            for (var i = 0; i < count; i++)
                eyes.Add(SpawnAttachedTo(null, new EntityCoordinates(grid, EyePosition(i, 0))));
            server.BeginObservers(eyes);
            _observers = eyes.ToArray();
            _observerGrid = grid;
            _times = new double[ticks];
            _sample = -61;
            return $"Started observers={count} ticks={ticks} warmup=60";
        }
        catch
        {
            foreach (var eye in eyes) QueueDel(eye);
            throw;
        }
    }

    private static Vector2 EyePosition(int index, int tick)
        => new((index * 7 + tick) % 40 - 19.5f, (index / 8 + tick / 5) % 40 - 19.5f);

    private void StepObservers()
    {
        if (_observers.Length == 0) return;
        var now = Stopwatch.GetTimestamp();
        var done = TerminatingOrDeleted(_observerGrid);
        if (!done)
        {
            if (_sample >= 0)
                _times[_sample] = Stopwatch.GetElapsedTime(_previous, now).TotalMilliseconds;
            _previous = now;
            if (++_sample < _times.Length)
            {
                var t = _sample + 61;
                for (var i = t % 6; i < _observers.Length; i += 6)
                    if (!TerminatingOrDeleted(_observers[i]))
                        _transform.SetCoordinates(_observers[i], new EntityCoordinates(_observerGrid, EyePosition(i,t / 6)));
                return;
            }
        }

        var (states, bytes) = ((ServerGameStateManager)_stateManager).EndObservers();
        if (!done)
        {
            Array.Sort(_times);
            var mean = 0d;
            foreach (var ms in _times) mean += ms;
            Log.Info(FormattableString.Invariant($"Observer result eyes={_observers.Length} ticks={_sample} meanMs={mean/_sample:F3} p95Ms={_times[(_sample*95-1)/100]:F3} maxMs={_times[^1]:F3} states={states} bytes={bytes}"));
        }
        foreach (var eye in _observers)
            if (!TerminatingOrDeleted(eye))
                QueueDel(eye);
        _observers = [];
        _times = [];
    }
#endif
}
