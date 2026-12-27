using Content.Shared.Atmos;

namespace Content.Server.Atmos.EntitySystems;

public sealed partial class AtmosphereSystem
{
    private readonly GasMixture _sampleDown = new();
    private readonly GasMixture _sampleUp = new();
    private readonly float[] _input = new float[64 * Atmospherics.AdjustedNumberOfGases];
    private readonly float[] _kept = new float[64 * Atmospherics.AdjustedNumberOfGases];
    private readonly float[] _removed = new float[64 * Atmospherics.AdjustedNumberOfGases];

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
