using System.Numerics;
using Content.Shared.Camera;
using Content.Shared.Eye.Blinding.Systems;
using Content.Shared.MultiDeck;
using Robust.Client.GameObjects;
using Robust.Client.Graphics;
using Robust.Client.Player;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controls;
using Robust.Client.UserInterface.CustomControls;
using Robust.Shared.GameStates;

namespace Content.Client.MultiDeck;

/// <summary>Local view of the current grid. No camera movement changes the player's transform.</summary>
public sealed partial class DeckDisplaySystem : EntitySystem
{
    [Dependency] private IUserInterfaceManager _ui = default!;
    [Dependency] private IPlayerManager _players = default!;
    [Dependency] private SpriteSystem _sprites = default!;
    [Dependency] private IOverlayManager _overlays = default!;

    [Dependency] private BlindableSystem _vision = default!;
    private readonly BoxContainer _hud = new()
    {
        Orientation = BoxContainer.LayoutOrientation.Vertical,
        Visible = false,
        HorizontalAlignment = Control.HAlignment.Center,
        VerticalAlignment = Control.VAlignment.Top,
        Margin = new Thickness(0, 40, 0, 0),
        SetWidth = 232,
    };
    private readonly Button _floor = new() { MinWidth = 210 };
    private readonly ProgressBar _progress = new() { MinValue = 0, MaxValue = 1, Visible = false, SetHeight = 5 };
    private readonly Dictionary<int, DeckPlanEvent> _plans = new();
    private DeckOverlay _view = default!;
    private DefaultWindow? _atlas;
    private DefaultWindow? _lift;
    private DeckChart? _chart;
    private Label? _title;
    private int _selected;
    private int _level = -1;
    private int _levels;
    private uint _generation;
    private bool _fullPlans;
    private float _refresh;
    private float _liftTime;
    private float _duration;
    private float _elapsed;
    private int _sign;
    private DeckMotion _kind;
    private EntityUid? _viewer;
    internal EntityUid? Grid { get; private set; }
    internal DeckViewCell[] Cells { get; private set; } = [];
    internal float Time { get; private set; }
    internal float MotionAlpha { get; private set; }
    internal int MotionDirection => _sign;
    internal DeckMotion Kind => _kind;
    private float _lastView;
    private readonly Dictionary<EntityUid, DropVisual> _falling = new();
    private sealed class DropVisual(Vector2 scale)
    {
        public readonly Vector2 Scale = scale;
        public float Depth;
    }

    public override void Initialize()
    {
        base.Initialize();
        SubscribeLocalEvent<DeckHatchComponent, AfterAutoHandleStateEvent>(OnHatch);
        SubscribeLocalEvent<EyeComponent, GetEyeOffsetEvent>(OnEye);
        SubscribeLocalEvent<DeckFallingComponent, ComponentRemove>(OnLanded);
        SubscribeNetworkEvent<DeckViewEvent>(OnView);
        SubscribeNetworkEvent<DeckPlanEvent>(OnPlan);
        SubscribeNetworkEvent<DeckLiftMenuEvent>(OnLift);
        SubscribeNetworkEvent<DeckMotionEvent>(OnMotion);
        _view = new DeckOverlay(this);
        _overlays.AddOverlay(_view);
        _floor.OnPressed += _ => ToggleAtlas();
        _floor.ToolTip = Loc.GetString("multi-deck-atlas");
        _hud.AddChild(_floor);
        _hud.AddChild(_progress);
        _ui.RootControl.AddChild(_hud);
    }

    private void OnHatch(Entity<DeckHatchComponent> ent, ref AfterAutoHandleStateEvent args)
    {
        if (TryComp<SpriteComponent>(ent.Owner, out var sprite))
            _sprites.SetColor((ent.Owner, sprite), ent.Comp.Open ? Color.FromHex("#FF7458") : Color.White);
    }

    private void OnView(DeckViewEvent msg)
    {
        if (Grid is not { } grid || msg.Grid != GetNetEntity(grid)) return;
        _lastView = Time;
        Cells = msg.Cells;
    }

    private void OnLanded(Entity<DeckFallingComponent> ent, ref ComponentRemove args)
    {
        if (_falling.Remove(ent.Owner, out var saved) && TryComp<SpriteComponent>(ent.Owner, out var sprite))
            _sprites.SetScale((ent.Owner, sprite), saved.Scale);
    }

    private void UpdateDrops(float dt)
    {
        var query = EntityQueryEnumerator<DeckFallingComponent, SpriteComponent>();
        while (query.MoveNext(out var uid, out var falling, out var sprite))
        {
            if (!_falling.TryGetValue(uid, out var saved))
                _falling.Add(uid, saved = new DropVisual(sprite.Scale));
            saved.Depth += (falling.Descent / 16f - saved.Depth) * (1 - MathF.Exp(-24 * dt));
            _sprites.SetScale((uid, sprite), saved.Scale / (1 + saved.Depth * .85f));
        }
    }

    private void OnEye(Entity<EyeComponent> ent, ref GetEyeOffsetEvent args)
    {
        if (ent.Owner != _viewer || MotionAlpha <= 0) return;
        var distance = _kind == DeckMotion.Fall ? .48f : _kind == DeckMotion.Lift ? .16f : .28f;
        args.Offset += Vector2.UnitY * (_sign * MotionAlpha * distance);
    }

    private void OnMotion(DeckMotionEvent msg)
    {
        if (msg.Kind == DeckMotion.Cancel)
        {
            FinishMotion();
            return;
        }
        _duration = Math.Clamp(msg.Duration, .1f, 12f);
        _elapsed = 0;
        _kind = msg.Kind;
        _sign = Math.Sign(msg.To - msg.From);
        _progress.Visible = true;
        _floor.Text = Loc.GetString(msg.Kind switch
        {
            DeckMotion.Fall => "multi-deck-drop",
            DeckMotion.Lift => "multi-deck-ride",
            _ => "multi-deck-walk",
        }, ("from", msg.From + 1), ("to", msg.To + 1));
    }

    private void FinishMotion()
    {
        _progress.Visible = false;
        MotionAlpha = _duration = 0;
        _floor.Text = Loc.GetString("multi-deck-hud", ("level", _level + 1), ("count", _levels));
    }

    private void OnLift(DeckLiftMenuEvent msg)
    {
        if (Grid == null || _level != msg.Floor) return;
        _lift?.Close();
        _atlas?.Close();
        var window = new DefaultWindow { Title = Loc.GetString("multi-deck-elevator"), MinWidth = 270 };
        var body = new BoxContainer { Orientation = BoxContainer.LayoutOrientation.Vertical, SeparationOverride = 6 };
        body.AddChild(new Label { Text = Loc.GetString("multi-deck-select"), FontColorOverride = Color.FromHex("#A0D4DF") });
        for (var level = _levels - 1; level >= 0; level--)
        {
            if ((msg.Stops & (1 << level)) == 0) continue;
            var target = level;
            var here = target == msg.Floor;
            var button = new Button
            {
                Text = Loc.GetString(here ? "multi-deck-here" : "multi-deck-stop", ("level", target + 1)),
                Disabled = here,
                MinHeight = 36,
                HorizontalExpand = true,
            };
            button.OnPressed += _ =>
            {
                if (_lift != window) return;
                window.Close();
                RaiseNetworkEvent(new DeckLiftSelectEvent(msg.Pad, target, msg.Ticket));
            };
            body.AddChild(button);
        }
        window.Contents.AddChild(body);
        _lift = window;
        _liftTime = Time + 14;
        window.OnClose += () => { if (_lift == window) _lift = null; };
        window.OpenCentered();
    }

    private void ToggleAtlas()
    {
        if (_atlas != null) { _atlas.Close(); return; }
        if (Grid == null) return;
        _lift?.Close();
        var window = new DefaultWindow { Title = Loc.GetString("multi-deck-atlas") };
        var layout = new BoxContainer { Orientation = BoxContainer.LayoutOrientation.Vertical, SeparationOverride = 6 };
        var buttons = new BoxContainer { HorizontalExpand = true, SeparationOverride = 4 };
        for (var i = 0; i < _levels; i++)
        {
            var index = i;
            var button = new Button
            {
                Text = (i + 1).ToString("00"),
                HorizontalExpand = true,
                MinHeight = 32,
                Disabled = !_fullPlans && i != _level,
            };
            button.OnPressed += _ => SelectLevel(index);
            buttons.AddChild(button);
        }
        layout.AddChild(buttons);
        _title = new Label { FontColorOverride = Color.FromHex("#C1E2F0") };
        layout.AddChild(_title);
        _chart = new DeckChart();
        layout.AddChild(_chart);
        var key = new BoxContainer { SeparationOverride = 12 };
        void Legend(string text, Color color) => key.AddChild(new Label { Text = Loc.GetString(text), FontColorOverride = color });
        Legend("multi-deck-key-you", DeckChart.You);
        Legend("multi-deck-key-stairs", DeckChart.Stairs);
        Legend("multi-deck-key-lift", DeckChart.Lift);
        Legend("multi-deck-key-hole", DeckChart.Hole);
        layout.AddChild(key);
        window.Contents.AddChild(layout);
        window.OnClose += () =>
        {
            if (_atlas != window) return;
            _atlas = null;
            _chart = null;
            _title = null;
        };
        _atlas = window;
        window.OpenCentered();
        SelectLevel(_level);
    }

    private void SelectLevel(int index)
    {
        if (_chart == null || _title == null) return;
        _selected = index;
        _chart.Plan = _plans.GetValueOrDefault(index);
        _title.Text = Loc.GetString(_fullPlans ? "multi-deck-plan" : "multi-deck-local-plan", ("level", index + 1), ("count", _levels));
        _refresh = Math.Max(0, _refresh);
        // One request after the last click, even when rapidly changing tabs.
        _refresh = Math.Min(.22f, _refresh);
    }

    private void OnPlan(DeckPlanEvent msg)
    {
        if (Grid is not { } grid || GetNetEntity(grid) != msg.Grid ||
            msg.Generation != _generation || (_fullPlans != (msg.Revision != 0)) ||
            (!_fullPlans && msg.Level != _level) || (uint)msg.Level >= _levels || msg.Width is < 1 or > 96 || msg.Height is < 1 or > 96 ||
            msg.Width * msg.Height != msg.Cells.Length || msg.Scale <= 0)
            return;
        if (_fullPlans)
            _plans[msg.Level] = msg;
        if (_chart != null && msg.Level == _selected)
            _chart.Plan = msg;
    }

    private void ResetDeck()
    {
        _hud.Visible = false;
        _atlas?.Close();
        _lift?.Close();
        _plans.Clear();
        Cells = [];
        _level = -1;
        Grid = null;
        _viewer = null;
    }

    public override void FrameUpdate(float frameTime)
    {
        base.FrameUpdate(frameTime);
        Time += frameTime;
        UpdateDrops(frameTime);
        if (_players.LocalEntity is not { } player ||
            !TryComp(player, out TransformComponent? xf) || xf.GridUid is not { } grid ||
            !TryComp<DeckLevelComponent>(grid, out var deck))
        {
            if (Grid != null)
            {
                ResetDeck();
                FinishMotion();
            }
            return;
        }
        if (Grid != grid || _viewer != player || _levels != deck.Count || _level != deck.Index ||
            _generation != deck.Generation || _fullPlans != deck.FullPlans)
        {
            if (_viewer != null && _viewer != player) FinishMotion();
            ResetDeck();
            Grid = grid;
            _viewer = player;
            _level = deck.Index;
            _levels = deck.Count;
            _generation = deck.Generation;
            _fullPlans = deck.FullPlans;
            _hud.Visible = true;
            if (_duration <= 0) FinishMotion();
        }
        if (_lift != null && Time > _liftTime) _lift.Close();
        var canView = xf.ParentUid == grid && _vision.CanViewDeck(player);
        _floor.Disabled = !canView;
        if (!canView)
        {
            _atlas?.Close();
            _plans.Clear();
            Cells = [];
        }
        if (Cells.Length > 0 && Time - _lastView > 1.15f) Cells = [];
        if (_chart != null)
        {
            _chart.Player = _selected == _level && xf.ParentUid == grid ? xf.LocalPosition : null;
            _chart.Clock = Time;
            if ((_refresh -= frameTime) <= 0)
            {
                var revision = _plans.TryGetValue(_selected, out var saved) ? saved.Revision : 0;
                RaiseNetworkEvent(new DeckPlanRequest(GetNetEntity(grid), _selected, _generation, revision));
                _refresh = _fullPlans ? 2f : 1f;
            }
        }
        if (_duration <= 0) return;
        _elapsed += frameTime;
        var t = Math.Clamp(_elapsed / _duration, 0, 1);
        _progress.Value = t;
        MotionAlpha = MathF.Sin(MathF.PI * (_kind == DeckMotion.Fall ? t * t : t));
        if (t >= 1) FinishMotion();
    }

    public override void Shutdown()
    {
        ResetDeck();
        foreach (var (uid, saved) in _falling)
            if (TryComp<SpriteComponent>(uid, out var sprite))
                _sprites.SetScale((uid, sprite), saved.Scale);
        _falling.Clear();
        _overlays.RemoveOverlay(_view);
        _hud.Orphan();
        base.Shutdown();
    }
}
