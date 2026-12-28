using System.Numerics;
using Content.Shared.MultiDeck;
using Robust.Client.GameObjects;
using Robust.Client.Graphics;
using Robust.Client.ResourceManagement;
using Robust.Shared.Enums;
using Robust.Shared.Map;
using Robust.Shared.Prototypes;

namespace Content.Client.MultiDeck;

/// <summary>Draw inside the local tile before mobs and the FOV mask. No secondary viewport.</summary>
public sealed partial class DeckOverlay : Overlay
{
    [Dependency] private IEntityManager _entities = default!;
    [Dependency] private IResourceCache _resources = default!;
    [Dependency] private ITileDefinitionManager _tiles = default!;
    [Dependency] private IPrototypeManager _protos = default!;
    private readonly SpriteSystem _sprites;
    private readonly SharedTransformSystem _transform;
    private readonly DeckDisplaySystem _decks;
    private readonly Dictionary<(string, byte), Texture> _floors = new();
    private readonly Dictionary<string, Texture> _icons = new();

    private static readonly Color Void = Color.FromHex("#071018");
    private static readonly Color Shaft = Color.FromHex("#283847");
    private static readonly Color Edge = Color.FromHex("#80B5C9");
    private static readonly Color Amber = Color.FromHex("#FAC97D");
    private static readonly Color Flame = Color.FromHex("#FB743C");
    private static readonly Color Smoke = Color.FromHex("#ACB8BF");

    public override OverlaySpace Space => OverlaySpace.WorldSpaceEntities | OverlaySpace.ScreenSpace;

    public DeckOverlay(DeckDisplaySystem decks)
    {
        IoCManager.InjectDependencies(this);
        _decks = decks;
        _sprites = _entities.System<SpriteSystem>();
        _transform = _entities.System<SharedTransformSystem>();
        ZIndex = (int)Content.Shared.DrawDepth.DrawDepth.Puddles;
    }

    private Texture? Floor(string id, byte variant)
    {
        if (_floors.TryGetValue((id, variant), out var saved)) return saved;
        if (!_tiles.TryGetDefinition(id, out var tile) || tile.Sprite is not { } path)
            return null;
        var sheet = _resources.GetResource<TextureResource>(path).Texture;
        var side = sheet.Height;
        if (side == 0 || sheet.Width < side) return null;
        var x = Math.Min(variant, sheet.Width / side - 1) * side;
        var image = new AtlasTexture(sheet, UIBox2.FromDimensions(new Vector2(x, 0), new Vector2(side)));
        if (_floors.Count >= 128) _floors.Clear();
        return _floors[(id, variant)] = image;
    }

    private Texture? Icon(string? name)
    {
        if (name == null) return null;
        if (_icons.TryGetValue(name, out var image)) return image;
        if (!_protos.TryIndex<EntityPrototype>(name, out var proto)) return null;
        if (_icons.Count >= 128) _icons.Clear();
        return _icons[name] = _sprites.GetPrototypeIcon(proto).Default;
    }

    protected override void Draw(in OverlayDrawArgs args)
    {
        if (_decks.Grid is not { } grid || !_entities.TryGetComponent<TransformComponent>(grid, out var xf) ||
            xf.MapID != args.MapId)
            return;
        if (args.Space == OverlaySpace.ScreenSpace)
        {
            if (_decks.MotionAlpha > .001f)
                Transit(args.ScreenHandle, args.ViewportBounds);
            return;
        }
        if (_decks.Cells.Length == 0) return;
        var matrix = _transform.GetWorldMatrix(xf);
        var handle = args.WorldHandle;
        var bounds = args.WorldAABB.Enlarged(1.2f);
        handle.SetTransform(matrix);
        try
        {
            foreach (var cell in _decks.Cells)
            {
                var center = new Vector2(cell.X + .5f, cell.Y + .5f);
                if (!bounds.Contains(Vector2.Transform(center, matrix))) continue;
                DrawCell(handle, cell, center);
            }
        }
        finally
        {
            handle.SetTransform(Matrix3x2.Identity);
        }
    }

    private static Box2 Square(Vector2 center, float width)
        => Box2.FromDimensions(center - new Vector2(width * .5f), new Vector2(width));

    private void DrawCell(DrawingHandleWorld handle, DeckViewCell cell, Vector2 center)
    {
        var time = _decks.Time;
        var above = cell.Depth > 0;
        var lit = cell.Light / 255f;
        var phase = time * 2.4f + cell.X * .71f + cell.Y;
        var icon = Icon(cell.Icon);
        if (!above)
        {
            var depth = Math.Min(7, -cell.Depth);
            var extent = .85f - .046f * depth;
            var lower = center + new Vector2(.025f, -.044f);
            handle.DrawRect(Square(center, .99f), Shaft);
            handle.DrawRect(Square(center, .94f), Void);
            handle.DrawRect(Square(center, .94f), Edge.WithAlpha(.78f), false);
            var dim = .62f / (1 + (depth - 1) * .32f) + .27f * lit;
            if (cell.Tile is { } id && Floor(id, cell.Variant) is { } floor)
                handle.DrawTextureRect(floor, Square(lower, extent), new Color(dim * .87f, dim * .95f, dim, 1));
            if ((cell.Details & DeckDetail.Wall) != 0)
                handle.DrawRect(Square(lower, extent), Shaft);
            for (var i = 0; i < 4; i++)
            {
                var corner = new Vector2((i & 1) == 0 ? -1 : 1, (i & 2) == 0 ? -1 : 1);
                handle.DrawLine(center + corner * .46f, lower + corner * extent * .5f, Edge.WithAlpha(.55f));
            }
            if (icon != null)
                handle.DrawTextureRect(icon, Square(lower, extent * .84f), new Color(dim, dim, dim, 1));
            handle.DrawLine(center + new Vector2(-.43f,.43f), center + new Vector2(-.16f,.43f), Amber);
        }
        else
        {
            // Light projected through the ceiling plus an upward chevron.
            handle.DrawRect(Square(center, .9f), Edge.WithAlpha(.09f));
            var top = center + new Vector2(0, .34f + .035f * MathF.Sin(phase));
            handle.DrawLine(top + new Vector2(-.14f, -.11f), top, Edge);
            handle.DrawLine(top, top + new Vector2(.14f, -.11f), Edge);
            if (icon != null)
            {
                var progress = cell.Drop / 255f;
                handle.DrawTextureRect(icon, Square(center, .46f + progress * .38f),
                    Color.White.WithAlpha(.48f + progress * .46f));
            }
        }
        if (lit > 0)
        {
            handle.DrawCircle(center, .52f, Amber.WithAlpha(lit * .14f));
            handle.DrawCircle(center, .38f, Amber.WithAlpha(lit * .12f));
        }
        if ((cell.Details & DeckDetail.Fire) != 0)
        {
            handle.DrawCircle(center, .46f, Flame.WithAlpha(.23f + .08f * MathF.Sin(phase * 7)));
            for (var i = 0; i < 4; i++)
            {
                var t = (time * 1.65f + i * .25f) % 1;
                var p = center + new Vector2(.14f * MathF.Sin(phase * 2 + i * 4), t * .6f - .25f);
                handle.DrawCircle(p, .13f * (1 - t) + .035f, (i % 2 == 0 ? Amber : Flame).WithAlpha(1 - t));
            }
        }
        if ((cell.Details & DeckDetail.Smoke) != 0)
        {
            for (var i = 0; i < 5; i++)
            {
                var t = (time * .62f + i * .2f) % 1;
                handle.DrawCircle(center + new Vector2(.16f * MathF.Sin(phase + i), t * .58f - .28f),
                    .12f + t * .17f, Smoke.WithAlpha(.56f * (1 - t)));
            }
        }
    }

    private void Transit(DrawingHandleScreen handle, UIBox2i viewport)
    {
        var alpha = _decks.MotionAlpha;
        var size = new Vector2(viewport.Width, viewport.Height);
        var pos = new Vector2(viewport.Left, viewport.Top);
        var falling = _decks.Kind == DeckMotion.Fall;
        var tint = falling ? Flame : Edge;
        var height = size.Y * (.012f + .065f * alpha);
        for (var i = 0; i < 8; i++)
        {
            var h = height * (1 + i * .42f);
            var strip = new Vector2(size.X, h);
            handle.DrawRect(UIBox2.FromDimensions(pos, strip), Void.WithAlpha(alpha * .12f));
            handle.DrawRect(UIBox2.FromDimensions(pos + new Vector2(0, size.Y - h), strip), Void.WithAlpha(alpha * .12f));
        }
        var dir = _decks.MotionDirection;
        for (var i = 0; i < 16; i++)
        {
            var t = (_decks.Time * (falling ? 2f : .8f) + i * .37f) % 1;
            var offset = new Vector2(12 + i * 7, size.Y * (dir > 0 ? t : 1 - t));
            var stick = new Vector2(1.5f, size.Y * (.025f + (i % 4) * .01f));
            handle.DrawRect(UIBox2.FromDimensions(pos + offset, stick), tint.WithAlpha(alpha * .47f));
            handle.DrawRect(UIBox2.FromDimensions(pos + new Vector2(size.X - offset.X, offset.Y), stick), tint.WithAlpha(alpha * .47f));
        }
    }
}
