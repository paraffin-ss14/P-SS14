using Content.Shared.Atmos;

namespace Content.Server.Atmos.EntitySystems;

public sealed partial class AtmosphereSystem
{
    internal int ExposeDeckFire(EntityUid upper, EntityUid lower, Vector2i at)
    {
        if (!TryComp<Content.Shared.Atmos.Components.GridAtmosphereComponent>(upper, out var top) ||
            !TryComp<Content.Shared.Atmos.Components.GridAtmosphereComponent>(lower, out var bottom) ||
            !top.Tiles.TryGetValue(at, out var a) || !bottom.Tiles.TryGetValue(at, out var b) ||
            a.Hotspot.Valid == b.Hotspot.Valid || a.Air is not {Immutable: false} || b.Air is not {Immutable: false})
            return 0;
        var source = a.Hotspot.Valid ? a : b;
        var destination = a.Hotspot.Valid ? b : a;
        HotspotExpose(a.Hotspot.Valid ? bottom : top, destination, source.Hotspot.Temperature * .85f,
            Math.Min(source.Hotspot.Volume, Atmospherics.CellVolume * .25f));
        return destination.Hotspot.Valid ? 1 : 0;
    }

    private readonly GasMixture _sampleDown = new();
    private readonly GasMixture _sampleUp = new();
    private readonly float[] _input = new float[64 * Atmospherics.AdjustedNumberOfGases];
    private readonly float[] _kept = new float[64 * Atmospherics.AdjustedNumberOfGases];
    private readonly float[] _removed = new float[64 * Atmospherics.AdjustedNumberOfGases];

    // Only skip a transfer if the normal 8% split, trace-gas thresholds
    // and recombination leave every species unchanged. Fire is checked separately.
    internal bool BalancedDeckAir(GasMixture a, GasMixture b)
    {
        if (a.Immutable || b.Immutable || a.Temperature != b.Temperature ||
            a.Temperature > 350 || !a.Moles.AsSpan().SequenceEqual(b.Moles))
            return false;
        foreach (var moles in a.Moles)
        {
            if (moles == 0)
                continue;
            var removed = moles * .08f;
            var kept = moles - removed;
            if (removed < Atmospherics.GasMinMoles || kept < Atmospherics.GasMinMoles || kept + removed != moles)
                return false;
        }
        return true;
    }
    internal float ExchangeDeckAir(GasMixture[] mixtures, int count, float exchanged)
    {
        if (count is < 2 or > 64 || count > mixtures.Length || (count & 1) != 0)
            throw new ArgumentOutOfRangeException(nameof(count));
        var width = Atmospherics.AdjustedNumberOfGases;
        var length = width * count;
        for (var i = 0; i < count; i++)
            mixtures[i].Moles.CopyTo(_input, i * width);
        Robust.Server.ServerBatch.AirSamples(_input.AsSpan(0, length), _kept.AsSpan(0, length),
            _removed.AsSpan(0, length), .08f, Atmospherics.GasMinMoles);

        void Take(int index, GasMixture sample)
        {
            var gas = mixtures[index];
            sample.Volume = gas.Volume;
            sample.Temperature = gas.Temperature;
            _removed.AsSpan(index * width, width).CopyTo(sample.Moles);
            if (!gas.Immutable)
                _kept.AsSpan(index * width, width).CopyTo(gas.Moles);
        }

        for (var i = 0; i < count; i += 2)
        {
            Take(i, _sampleDown);
            Take(i+1, _sampleUp);
            Merge(mixtures[i+1], _sampleDown);
            Merge(mixtures[i], _sampleUp);
            exchanged += _sampleDown.TotalMoles + _sampleUp.TotalMoles;
        }
        return exchanged;
    }
}
