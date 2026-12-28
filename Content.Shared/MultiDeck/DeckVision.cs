using Content.Shared.Eye.Blinding.Components;

namespace Content.Shared.Eye.Blinding.Systems;

public sealed partial class BlindableSystem
{
    public bool CanViewDeck(EntityUid eye)
        => !TryComp<BlindableComponent>(eye, out var vision) || !vision.IsBlind;
}
