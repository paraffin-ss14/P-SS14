using Robust.Shared.Serialization;

namespace Content.Shared.MultiDeck;

[Flags, Serializable, NetSerializable]
public enum DeckDetail : byte
{
    None = 0, Floor = 1, Wall = 2, Stairs = 4, Lift = 8, Opening = 16,
    Smoke = 32, Fire = 64, Light = 128
}

// Only the appearance of an object crosses an opening. A remote entity never
// becomes a local interaction target, and no remote entity IDs are exposed.
[Serializable, NetSerializable]
public readonly record struct DeckViewCell(int X, int Y, int Depth, string? Tile,
    byte Variant, string? Icon, DeckDetail Details, byte Light, byte Drop);

[Serializable, NetSerializable]
public sealed class DeckViewEvent(NetEntity grid, DeckViewCell[] cells) : EntityEventArgs
{
    public readonly NetEntity Grid = grid;
    public readonly DeckViewCell[] Cells = cells;
}

[Serializable, NetSerializable]
public sealed class DeckPlanRequest(int level) : EntityEventArgs
{
    public readonly int Level = level;
}

[Serializable, NetSerializable]
public sealed class DeckPlanEvent(NetEntity grid, int level, int x, int y, int width, int height, int scale,
    byte[] cells) : EntityEventArgs
{
    public readonly NetEntity Grid = grid;
    public readonly int Level = level;
    public readonly int X = x;
    public readonly int Y = y;
    public readonly int Width = width;
    public readonly int Height = height;
    public readonly int Scale = scale;
    public readonly byte[] Cells = cells;
}

[Serializable, NetSerializable]
public sealed class DeckLiftMenuEvent(NetEntity pad, int floor, int stops) : EntityEventArgs
{
    public readonly NetEntity Pad = pad;
    public readonly int Floor = floor;
    public readonly int Stops = stops;
}

[Serializable, NetSerializable]
public sealed class DeckLiftSelectEvent(NetEntity pad, int target) : EntityEventArgs
{
    public readonly NetEntity Pad = pad;
    public readonly int Target = target;
}

[Serializable, NetSerializable]
public enum DeckMotion : byte { Stairs, Lift, Fall, Cancel }

[Serializable, NetSerializable]
public sealed class DeckMotionEvent(DeckMotion kind, int from, int to, float duration) : EntityEventArgs
{
    public readonly DeckMotion Kind = kind;
    public readonly int From = from;
    public readonly int To = to;
    public readonly float Duration = duration;
}
