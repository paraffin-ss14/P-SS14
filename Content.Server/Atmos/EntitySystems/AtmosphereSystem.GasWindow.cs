using Content.Shared.Atmos;
using Content.Shared.Atmos.Components;
using Robust.Server;
using Robust.Shared.Utility;

namespace Content.Server.Atmos.EntitySystems;

public sealed partial class AtmosphereSystem
{
    private readonly ServerBatch.GasWindow _window = new(Atmospherics.TotalNumberOfGases);
    private readonly int[] _rows = new int[(LagCheckIterations + 1) * Atmospherics.Directions];
    private readonly bool _parallelGas = Environment.GetEnvironmentVariable("P_DECK_PARALLEL_GAS") == "1";

    private void PreviewGas(GridAtmosphereComponent grid)
    {
        _window.Reset();
        Array.Fill(_rows, -1);
        if (!ServerBatch.Native || grid.CurrentRunTiles.Count < 4)
            return;

        var index = 0;
        foreach (var tile in grid.CurrentRunTiles)
        {
            if (index >= _rows.Length) break;
            if (tile.Air is { } a)
            {
                var divisor = 1 + System.Numerics.BitOperations.PopCount((uint)tile.AdjacentBits);
                for (var i = 0; i < Atmospherics.Directions; i++)
                {
                    if (!tile.AdjacentBits.IsFlagSet((AtmosDirection)(1 << i)) ||
                        tile.AdjacentTiles[i] is not { Air: { } b } other || other.CurrentCycle >= grid.UpdateCounter)
                        continue;
                    if ((!ExcitedGroups || tile.ExcitedGroup == null || other.ExcitedGroup == null) &&
                        CompareExchange(a, b) == GasCompareResult.NoExchange)
                        continue;
                    _rows[index + i] = _window.Add(a.Moles, b.Moles, divisor);
                }
            }
            index += Atmospherics.Directions;
        }
        _window.Compute(GasMolarHeatCapacities, Atmospherics.GasMinMoles, _parallelGas);
    }
}
