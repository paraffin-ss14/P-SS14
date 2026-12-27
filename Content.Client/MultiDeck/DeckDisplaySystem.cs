using Content.Shared.MultiDeck;
using Robust.Client.GameObjects;
using Robust.Client.Player;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.GameStates;

namespace Content.Client.MultiDeck;

/// <summary>The server selects the destination. This display follows replicated grid changes.</summary>
public sealed partial class DeckDisplaySystem : EntitySystem
{
    [Dependency] private IUserInterfaceManager _ui = default!;
    [Dependency] private IPlayerManager _players = default!;
    [Dependency] private SpriteSystem _sprites = default!;

    private readonly Label _label = new()
    {
        Visible = false,
        MouseFilter = Control.MouseFilterMode.Ignore,
        FontColorOverride = Color.FromHex("#B6E9FF"),
    };
    private (int Index, int Count, bool Falling)? _last;

    public override void Initialize()
    {
        base.Initialize();
        SubscribeLocalEvent<DeckHatchComponent, AfterAutoHandleStateEvent>(OnHatch);
        _ui.RootControl.AddChild(_label);
        LayoutContainer.SetAnchorPreset(_label, LayoutContainer.LayoutPreset.CenterTop);
        LayoutContainer.SetMarginTop(_label, 50);
        LayoutContainer.SetMarginLeft(_label, -65);
    }

    private void OnHatch(Entity<DeckHatchComponent> ent, ref AfterAutoHandleStateEvent args)
    {
        if (TryComp<SpriteComponent>(ent.Owner, out var sprite))
            _sprites.SetColor((ent.Owner, sprite), ent.Comp.Open ? Color.FromHex("#FF7458") : Color.White);
    }

    public override void FrameUpdate(float frameTime)
    {
        base.FrameUpdate(frameTime);
        if (_players.LocalEntity is not { } player ||
            !TryComp(player, out TransformComponent? transform) ||
            !TryComp<DeckLevelComponent>(transform.GridUid, out var deck))
        {
            _label.Visible = false;
            _last = null;
            return;
        }

        var falling = HasComp<DeckFallingComponent>(player);
        if (_last == (deck.Index, deck.Count, falling))
            return;

        _last = (deck.Index, deck.Count, falling);
        _label.Text = Loc.GetString(falling ? "multi-deck-falling" : "multi-deck-current",
            ("level", deck.Index + 1), ("count", deck.Count));
        _label.Visible = true;
    }

    public override void Shutdown()
    {
        _label.Orphan();
        base.Shutdown();
    }
}
