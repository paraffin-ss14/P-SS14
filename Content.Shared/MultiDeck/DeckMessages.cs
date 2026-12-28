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
public sealed class DeckPlanRequest(NetEntity grid, int level, uint generation, ulong known) : EntityEventArgs
{
    public readonly NetEntity Grid = grid;
    public readonly uint Generation = generation;
    public readonly ulong Known = known;
    public readonly int Level = level;
}

[Serializable, NetSerializable]
public sealed class DeckPlanEvent(NetEntity grid, int level, int x, int y, int width, int height, int scale,
    byte[] cells, uint generation, ulong revision) : EntityEventArgs
{
    public readonly uint Generation = generation;
    // A zero revision is a local sight sample and must never be cached.
    public readonly ulong Revision = revision;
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
public sealed class DeckLiftMenuEvent(NetEntity pad, int floor, int stops, uint ticket) : EntityEventArgs
{
    public readonly uint Ticket = ticket;
    public readonly NetEntity Pad = pad;
    public readonly int Floor = floor;
    public readonly int Stops = stops;
}

[Serializable, NetSerializable]
public sealed class DeckLiftSelectEvent(NetEntity pad, int target, uint ticket) : EntityEventArgs
{
    public readonly uint Ticket = ticket;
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
