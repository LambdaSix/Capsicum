using System.Collections.Immutable;
using Capsicum.Interfaces;

namespace Capsicum.Serialization.Test;

[RegisterComponent("Cache", Unsaved = true)]
internal struct Cache : IComponent;

internal enum Mode { Off, On = 3 }
internal readonly record struct Pair(int X, bool Y);

[RegisterComponent("data")]
internal record struct Data : IComponent {
    public Mode Mode;
    public string? Name;
    public Pair? Pair;
    public int?[]? Items;
    public ImmutableArray<string> Labels;
}

[RegisterComponent("numbers")]
internal record struct Numbers : IComponent {
    public sbyte A;
    public byte B;
    public short C;
    public ushort D;
    public int E;
    public uint F;
    public long G;
    public ulong H;
    public float I;
    public double J;
    public decimal K;
}
