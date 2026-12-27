using System.Linq;
using Content.Server.NodeContainer.EntitySystems;
using Content.Server.NodeContainer.Nodes;
using Content.Server.Power.Nodes;
using Content.Shared.NodeContainer;
using Content.Shared.Atmos;
using Robust.Shared.Map;

namespace Content.Server.MultiDeck;

public sealed partial class DeckSystem
{
    [Dependency] private NodeGroupSystem _networks = default!;
    private sealed record Riser(Ship Ship, Node Lower, Node Upper);
    private readonly List<Riser> _risers = new();

    private bool Aligned(Ship ship, Node a, Node b)
    {
        if (TerminatingOrDeleted(a.Owner) || TerminatingOrDeleted(b.Owner) ||
            !TryComp<NodeContainerComponent>(a.Owner, out var first) || !first.Nodes.ContainsValue(a) ||
            !TryComp<NodeContainerComponent>(b.Owner, out var second) || !second.Nodes.ContainsValue(b) ||
            !TryComp(a.Owner,out TransformComponent? x) || !TryComp(b.Owner,out TransformComponent? y) ||
            !x.Anchored || !y.Anchored || x.GridUid is not { } bottom || y.GridUid is not { } top ||
            !_byGrid.TryGetValue(bottom,out var vessel) || vessel != ship ||
            ship.Grids.IndexOf(top) != ship.Grids.IndexOf(bottom) + 1 ||
            CellAt(x.LocalPosition) != CellAt(y.LocalPosition) || !Solid(bottom, CellAt(x.LocalPosition)) ||
            !Solid(top, CellAt(y.LocalPosition)) || a.NodeGroupID != b.NodeGroupID) return false;
        return a is CableNode && b is CableNode ||
               a is PipeNode p && b is PipeNode q && p.ConnectionsEnabled && q.ConnectionsEnabled &&
               p.CurrentPipeLayer == q.CurrentPipeLayer;
    }

    private string Connect(EntityUid lower, EntityUid upper, bool connect)
    {
        var existing = _risers.Find(r => r.Lower.Owner == lower && r.Upper.Owner == upper);
        if (!connect)
        {
            if (existing == null) throw new InvalidOperationException("No such riser.");
            _networks.SetRiser(existing.Lower, existing.Upper, false);
            _risers.Remove(existing);
            return "Riser removed";
        }
        if (existing != null || Transform(lower).GridUid is not { } grid ||
            !_byGrid.TryGetValue(grid, out var ship) ||
            !TryComp<NodeContainerComponent>(lower, out var a) || !TryComp<NodeContainerComponent>(upper, out var b) ||
            a.Nodes.Count != 1 || b.Nodes.Count != 1 ||
            !Aligned(ship, a.Nodes.Values.First(), b.Nodes.Values.First()))
            throw new InvalidOperationException("Align two anchored single-node cables of the same voltage or pipes of the same layer on adjacent decks.");
        var link = new Riser(ship,a.Nodes.Values.First(),b.Nodes.Values.First());
        _networks.SetRiser(link.Lower, link.Upper, true);
        _risers.Add(link);
        return $"Riser connected type={link.Lower.NodeGroupID}";
    }

    private void CheckRisers()
    {
        for (var i = _risers.Count-1; i >= 0; i--)
        {
            var r = _risers[i];
            if (Aligned(r.Ship,r.Lower,r.Upper)) continue;
            _networks.SetRiser(r.Lower,r.Upper,false);
            _risers.RemoveAt(i);
        }
    }

    private string DescribeRisers(Ship ship)
    {
        var power = 0;
        var pipes = 0;
        foreach (var r in _risers)
        {
            if (r.Ship != ship || r.Lower.NodeGroup == null || r.Lower.NodeGroup != r.Upper.NodeGroup) continue;
            if (r.Lower is CableNode) power++;
            if (r.Lower is PipeNode p && r.Upper is PipeNode q && ReferenceEquals(p.Air,q.Air)) pipes++;
        }
        return $"Connected power={power} pipes={pipes} ducts={ship.Ducts.Count} ignitions={ship.Ignitions}";
    }

    private string Duct(EntityUid upper, Vector2i at, bool open)
    {
        if (!_byGrid.TryGetValue(upper,out var ship)) throw new ArgumentException("Expected a registered grid.");
        var level = ship.Grids.IndexOf(upper);
        if (level < 1 || open && (!Clear(upper,at) || !Clear(ship.Grids[level-1],at)))
            throw new InvalidOperationException("Choose two unobstructed adjacent decks.");
        var cell = new Cell(level,at);
        if (open) ship.Ducts.Add(cell);
        else ship.Ducts.Remove(cell);
        return $"Duct open={open}";
    }

    private string FireTest(Ship ship)
    {
        if (!ship.Demo || ship.Grids.Count < 2 || Environment.GetEnvironmentVariable("P_DECK_LAB") != "1" ||
            _players.PlayerCount > 0) throw new InvalidOperationException("Use an empty P_DECK_LAB demo.");
        var at = new Vector2i(0,-2);
        Duct(ship.Grids[1],at,true);
        foreach (var grid in ship.Grids.Take(2))
        {
            var gas = Air(grid,at,true);
            if (gas is not { Immutable: false }) throw new InvalidOperationException("No cabin air.");
            gas.SetMoles(Gas.Oxygen,30);
            gas.SetMoles(Gas.Plasma,10);
        }
        _atmos.HotspotExpose(ship.Root,at,1600,200);
        ship.Scan = 0;
        return $"Test fire started={_atmos.IsHotspotActive(ship.Root,at)}";
    }

    private string DemoUtilities(Ship ship)
    {
        if (!ship.Demo || ship.Grids.Count < 2 || _risers.Any(r=>r.Ship == ship))
            throw new InvalidOperationException("Choose an unused demo.");
        EntityUid Add(int level, string id, int x)
            => SpawnAttachedTo(id,new EntityCoordinates(ship.Grids[level],Center(new Vector2i(x,-2))));
        var c = Add(0,"CableMV",-1);
        var d = Add(1,"CableMV",-1);
        var a = Add(0,"GasPipeStraight",1);
        var b = Add(1,"GasPipeStraight",1);
        Connect(c,d,true);
        Connect(a,b,true);
        Duct(ship.Grids[1],new Vector2i(0,-2),true);
        return $"Utilities cable={GetNetEntity(c)} {GetNetEntity(d)} pipe={GetNetEntity(a)} {GetNetEntity(b)}";
    }
}
