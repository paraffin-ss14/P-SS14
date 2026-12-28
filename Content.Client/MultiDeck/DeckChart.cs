using System.Numerics;
using Content.Shared.MultiDeck;
using Robust.Client.Graphics;
using Robust.Client.UserInterface;

namespace Content.Client.MultiDeck;

internal sealed class DeckChart : Control
{
    internal static readonly Color Stairs = Color.FromHex("#79E3F8");
    internal static readonly Color Lift = Color.FromHex("#FBC768");
    internal static readonly Color Hole = Color.FromHex("#FF8073");
    internal static readonly Color You = Color.FromHex("#86F4AC");
    private static readonly Color Floor = Color.FromHex("#234055");
    private static readonly Color Wall = Color.FromHex("#67859C");
    private static readonly Color Background = Color.FromHex("#0B1725");
    private static readonly Color Line = Color.FromHex("#122839");

    public DeckPlanEvent? Plan;
    public Vector2? Player;
    public float Clock;

    public DeckChart()
    {
        MinSize = new Vector2(382, 306);
        HorizontalExpand = VerticalExpand = true;
        MouseFilter = MouseFilterMode.Ignore;
    }

    protected override void Draw(DrawingHandleScreen handle)
    {
        var size = new Vector2(PixelWidth, PixelHeight);
        handle.DrawRect(UIBox2.FromDimensions(Vector2.Zero, size), Background);
        for (var x = 0; x < PixelWidth; x += 22)
            handle.DrawLine(new Vector2(x, 0), new Vector2(x, size.Y), Line);
        for (var y = 0; y < PixelHeight; y += 22)
            handle.DrawLine(new Vector2(0, y), new Vector2(size.X, y), Line);
        if (Plan is not { } map) return;
        var unit = MathF.Min((size.X - 30) / map.Width, (size.Y - 30) / map.Height);
        var origin = (size - new Vector2(map.Width, map.Height) * unit) * .5f;
        for (var i = 0; i < map.Cells.Length; i++)
        {
            var flags = (DeckDetail)map.Cells[i];
            if (flags == DeckDetail.None) continue;
            var at = origin + new Vector2(i % map.Width, map.Height - 1 - i / map.Width) * unit;
            var color = (flags & DeckDetail.Opening) != 0 ? Hole : (flags & DeckDetail.Lift) != 0 ? Lift :
                (flags & DeckDetail.Stairs) != 0 ? Stairs : (flags & DeckDetail.Wall) != 0 ? Wall : Floor;
            var rect = UIBox2.FromDimensions(at, new Vector2(unit >= 7 ? unit - 1 : unit));
            handle.DrawRect(rect, color);
            if (unit < 10) continue;
            if ((flags & DeckDetail.Opening) != 0)
                handle.DrawCircle(rect.Center, unit * .28f, Background);
            else if ((flags & DeckDetail.Lift) != 0)
                handle.DrawRect(UIBox2.FromDimensions(at + new Vector2(unit * .23f), new Vector2(unit * .5f)), Background, false);
            else if ((flags & DeckDetail.Stairs) != 0)
                for (var k = 0; k < 3; k++)
                    handle.DrawLine(at + new Vector2(.18f, .32f + k * .16f) * unit,
                        at + new Vector2(.8f, .32f + k * .16f) * unit, Background);
        }
        if (Player is not { } pos) return;
        var center = origin + new Vector2((pos.X - map.X) / map.Scale, map.Height - (pos.Y - map.Y) / map.Scale) * unit;
        handle.DrawCircle(center, 9 + MathF.Sin(Clock * 3) * 2, You.WithAlpha(.55f), false);
        handle.DrawCircle(center, 6, Background);
        handle.DrawCircle(center, 4, You);
    }
}
