using Content.Shared.Interaction;
using Content.Shared.MultiDeck;
using Robust.Shared.Player;
using Robust.Shared.Timing;

namespace Content.Server.MultiDeck;

public sealed partial class DeckSystem
{
    [Dependency] private SharedInteractionSystem _interaction = default!;
    [Dependency] private IGameTiming _deckTiming = default!;

    private uint _nextTicket;
    private void CancelMotion(EntityUid uid)
    {
        if (!TerminatingOrDeleted(uid))
            Motion(uid, DeckMotion.Cancel, 0, 0, 0);
    }

    private void Motion(EntityUid user, DeckMotion kind, int from, int to, float duration)
    {
        if (_players.TryGetSessionByEntity(user, out var session))
            RaiseNetworkEvent(new DeckMotionEvent(kind, from, to, duration), session);
    }

    private EntityUid? Stop(Ship ship, int level, Vector2i at)
    {
        if ((uint)level >= ship.Grids.Count)
            return null;
        var grid = ship.Grids[level];
        return !TerminatingOrDeleted(grid) && Clear(grid, at) &&
            Anchored<DeckAccessComponent>(grid, at) is { } pad && Comp<DeckAccessComponent>(pad).Lift ? pad : null;
    }

    private int LiftStops(Ship ship, int from, Vector2i at)
    {
        var mask = 1 << from;
        for (var i = from + 1; Stop(ship, i, at) != null; i++)
            mask |= 1 << i;
        for (var i = from - 1; Stop(ship, i, at) != null; i--)
            mask |= 1 << i;
        return mask;
    }

    private bool OpenLift(EntityUid pad, EntityUid user)
    {
        if (!_players.TryGetSessionByEntity(user, out var session) || !Enabled ||
            Transform(pad).GridUid is not { } grid || !_byGrid.TryGetValue(grid, out var ship))
            return false;

        var from = ship.Grids.IndexOf(grid);
        var at = CellAt(Transform(pad).LocalPosition);
        if (!Near(user, grid, at) || Stop(ship, from, at) != pad)
            return false;
        var stops = LiftStops(ship, from, at);
        // Keep the existing construction interaction for unpaired platforms.
        if (stops == (1 << from))
            return false;

        var viewer = Viewer(user);
        viewer.Pad = pad;
        viewer.Ticket = ++_nextTicket;
        viewer.Generation = ship.Generation;
        viewer.MenuUntil = _deckTiming.CurTime + TimeSpan.FromSeconds(15);
        RaiseNetworkEvent(new DeckLiftMenuEvent(GetNetEntity(pad), from, stops, viewer.Ticket), session);
        return true;
    }

    private void OnLiftChoice(DeckLiftSelectEvent msg, EntitySessionEventArgs args)
    {
        if (!Enabled || args.SenderSession.AttachedEntity is not { } user ||
            !_viewers.TryGetValue(user, out var viewer) || viewer.Pad is not { } pad ||
            viewer.Ticket != msg.Ticket || TerminatingOrDeleted(pad) || GetNetEntity(pad) != msg.Pad)
            return;

        viewer.Pad = null;
        var result = "multi-deck-blocked";
        if (viewer.MenuUntil >= _deckTiming.CurTime && Transform(pad).GridUid is { } grid &&
            _byGrid.TryGetValue(grid, out var ship) && viewer.Generation == ship.Generation && (uint)msg.Target < ship.Grids.Count &&
            _blocker.CanInteract(user, pad) && _interaction.InRangeUnobstructed(user, pad))
        {
            var from = ship.Grids.IndexOf(grid);
            var at = CellAt(Transform(pad).LocalPosition);
            if (msg.Target != from && Near(user, grid, at) && Stop(ship, from, at) == pad &&
                (LiftStops(ship, from, at) & (1 << msg.Target)) != 0 &&
                Stop(ship, msg.Target, at) is { } peer)
                result = StartLift(ship, pad, peer, user, new Cell(from, at), msg.Target);
        }
        _popups.PopupEntity(Loc.GetString(result), user, user);
    }

    private string StartLift(Ship ship, EntityUid pad, EntityUid peer, EntityUid user, Cell from, int target)
    {
        foreach (var active in ship.Trips)
            if (active.From.At == from.At || active.User == user)
                return "multi-deck-busy";
        var trip = new LiftTrip(pad, peer, user, from, target);
        BoardLift(ship, trip);
        ship.Trips.Add(trip);
        Motion(user, DeckMotion.Lift, from.Level, target, trip.Remaining);
        return "multi-deck-travelling";
    }
}
