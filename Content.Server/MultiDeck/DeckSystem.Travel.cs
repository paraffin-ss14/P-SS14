using System.Linq;
using System.Numerics;
using Content.Shared.Interaction;
using Content.Shared.Item;
using Content.Shared.Mobs.Components;
using Content.Shared.Movement.Pulling.Components;
using Content.Shared.MultiDeck;
using Content.Shared.Wall;
using Robust.Server.Physics3D;
using Robust.Shared.Map;
using Robust.Shared.Physics.Components;

namespace Content.Server.MultiDeck;

public sealed partial class DeckSystem
{
    private sealed class LiftTrip(EntityUid pad, EntityUid peer, EntityUid user, Cell from, int target)
    {
        public readonly EntityUid Pad = pad;
        public readonly EntityUid Peer = peer;
        public readonly EntityUid User = user;
        public readonly Cell From = from;
        public readonly int Target = target;
        public List<EntityUid>? Passengers;
        public float Remaining = 1.5f * Math.Abs(target - from.Level);
    }

    private Vector2 Local(EntityUid uid, EntityUid grid)
        => Vector2.Transform(_transform.GetWorldPosition(uid), _transform.GetInvWorldMatrix(grid));

    private bool CanTravel(EntityUid uid, EntityUid grid)
    {
        if (TerminatingOrDeleted(uid) || !TryComp(uid, out TransformComponent? xf) ||
            xf.Anchored || xf.MapID != Transform(grid).MapID ||
            (xf.ParentUid != grid && xf.ParentUid != xf.MapUid) ||
            _buckle.IsBuckled(uid) || HasComp<Physics3DComponent>(uid))
            return false;

        return HasComp<MobStateComponent>(uid) || HasComp<ItemComponent>(uid) || HasComp<PullableComponent>(uid);
    }

    private bool Near(EntityUid uid, EntityUid grid, Vector2i at)
        => CanTravel(uid, grid) && Transform(uid).GridUid == grid && !HasComp<DeckFallingComponent>(uid) &&
           Vector2.DistanceSquared(Local(uid, grid), Center(at)) <= 2.56f;

    private void Transfer(EntityUid uid, EntityUid grid, Vector2i at)
    {
        _transform.SetCoordinates(uid, new EntityCoordinates(grid, Center(at)));
        if (TryComp<PhysicsComponent>(uid, out var physics))
            _physics.SetLinearVelocity(uid, Vector2.Zero, body: physics);
    }

    private void OnAccess(Entity<DeckAccessComponent> ent, ref InteractHandEvent ev)
    {
        if (ev.Handled)
            return;
        ev.Handled = true;
        if (ent.Comp.Lift && OpenLift(ent.Owner, ev.User))
            return;
        var message = UseAccess(ent.Owner, ev.User);
        _popups.PopupEntity(Loc.GetString(message), ev.User, ev.User);
    }

    private string UseAccess(EntityUid pad, EntityUid user)
    {
        const string blocked = "multi-deck-blocked";
        if (!TryComp<DeckAccessComponent>(pad, out var access) || (!Enabled && !access.Down) ||
            !TryComp(pad, out TransformComponent? xf) || !xf.Anchored ||
            xf.GridUid is not { } grid)
            return blocked;
        var at = CellAt(xf.LocalPosition);
        if (!Near(user, grid, at) || !Clear(grid, at))
            return blocked;

        if (!_byGrid.TryGetValue(grid, out var ship))
        {
            if (access.Down || !IsDeckBase(grid))
                return blocked;
            ship = Register(grid);
        }
        var from = ship.Grids.IndexOf(grid);
        var target = from + (access.Down ? -1 : 1);
        if (target < 0 || target >= MaxDecks)
            return blocked;

        // A newly constructed upper landing starts with a 3x3 open platform.
        // Leave the builder on the safe side until they deliberately use the stairs again.
        var built = target == ship.Grids.Count;
        var dest = built ? AddDeck(ship, at, 1) : ship.Grids[target];
        if (!Clear(dest, at) || Anchored<DeckHatchComponent>(dest, at) != null)
            return blocked;
        var peer = Anchored<DeckAccessComponent>(dest, at);
        if (peer == null)
        {
            if (access.Down)
                return blocked;
            peer = SpawnAttachedTo(access.Lift ? "PDeckLiftDown" : "PDeckStairsDown",
                new EntityCoordinates(dest, Center(at)));
        }
        var other = Comp<DeckAccessComponent>(peer.Value);
        if (other.Down == access.Down || other.Lift != access.Lift)
            return blocked;
        if (built)
            return "multi-deck-built";

        if (!access.Lift)
        {
            Motion(user, DeckMotion.Stairs, from, target, .46f);
            Transfer(user, dest, at);
            return "multi-deck-arrived";
        }

        return StartLift(ship, pad, peer.Value, user, new Cell(from, at), target);
    }

    private bool OnPlatform(EntityUid uid, EntityUid grid, Vector2i at)
        => CanTravel(uid, grid) && !HasComp<DeckFallingComponent>(uid) &&
           Transform(uid).GridUid == grid && CellAt(Local(uid, grid)) == at;

    private void BoardLift(Ship ship, LiftTrip trip)
    {
        var grid = ship.Grids[trip.From.Level];
        _nearby.Clear();
        _lookup.GetEntitiesInRange(new EntityCoordinates(grid, Center(trip.From.At)), .76f, _nearby, LookupFlags.Uncontained);
        foreach (var uid in _nearby)
            if (uid != trip.User && OnPlatform(uid, grid, trip.From.At))
                (trip.Passengers ??= new()).Add(uid);
    }

    private void CompleteLift(Ship ship, LiftTrip trip)
    {
        var at = trip.From.At;
        var src = ship.Grids[trip.From.Level];
        var dest = ship.Grids[trip.Target];
        if (!Enabled || !Near(trip.User, src, at) || !Clear(src, at) || !Clear(dest, at) ||
            (_players.TryGetSessionByEntity(trip.User, out _) &&
             (TerminatingOrDeleted(trip.Pad) || !_blocker.CanInteract(trip.User, trip.Pad) ||
              !_interaction.InRangeUnobstructed(trip.User, trip.Pad))) ||
            Stop(ship, trip.From.Level, at) != trip.Pad || Stop(ship, trip.Target, at) != trip.Peer ||
            (LiftStops(ship, trip.From.Level, at) & (1 << trip.Target)) == 0)
        {
            CancelMotion(trip.User);
            return;
        }

        // A late arrival is waiting for the next trip.
        if (trip.Passengers != null)
        {
            foreach (var uid in trip.Passengers)
                if (OnPlatform(uid, src, at))
                    Transfer(uid, dest, at);
        }
        Transfer(trip.User, dest, at);
    }

    private void OnHatch(Entity<DeckHatchComponent> ent, ref InteractHandEvent ev)
    {
        if (ev.Handled)
            return;
        ev.Handled = true;
        var result = ToggleHatch(ent.Owner);
        _popups.PopupEntity(Loc.GetString(result), ent.Owner, ev.User);
    }

    private string ToggleHatch(EntityUid uid)
    {
        var xf = Transform(uid);
        var at = CellAt(xf.LocalPosition);
        if (!Enabled || !xf.Anchored || xf.GridUid is not { } grid ||
            !_byGrid.TryGetValue(grid, out var ship) || ship.Root == grid ||
            Anchored<DeckAccessComponent>(grid, at) != null)
            return "multi-deck-blocked";

        var hatch = Comp<DeckHatchComponent>(uid);
        if (hatch.Open && ship.Falls.Values.Any(f => f.At == at))
            return "multi-deck-busy";
        if (!hatch.Open && Landing(ship, ship.Grids.IndexOf(grid), at) == null)
            return "multi-deck-blocked";

        hatch.Open = !hatch.Open;
        Dirty(uid, hatch);
        Mark(uid);
        return hatch.Open ? "multi-deck-open" : "multi-deck-closed";
    }

    private int? Landing(Ship ship, int level, Vector2i at)
    {
        for (var i = level - 1; i >= 0; i--)
        {
            var grid = ship.Grids[i];
            if (Anchored<WallComponent>(grid, at) != null)
                return null;
            if (!IsHole(grid, at))
                return i;
        }
        return null;
    }
}
