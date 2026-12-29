using System.Collections.Immutable;
using Capsicum.Interfaces;

namespace Capsicum.Serialization.Test;

[RegisterComponent("Cache", Unsaved = true)]
internal struct Cache : IComponent;

internal enum Mode { Off, On = 3 }
internal readonly record struct Pair([property: DataField(0)] int X, [property: DataField(1)] bool Y);

[RegisterComponent("data")]
internal record struct Data : IComponent {
    [DataField(0)] public Mode Mode;
    [DataField(1)] public string? Name;
    [DataField(2)] public Pair? Pair;
    [DataField(3)] public int?[]? Items;
    [DataField(4)] public ImmutableArray<string> Labels;
}

[RegisterComponent("numbers")]
internal record struct Numbers : IComponent {
    [DataField(0)] public sbyte A;
    [DataField(1)] public byte B;
    [DataField(2)] public short C;
    [DataField(3)] public ushort D;
    [DataField(4)] public int E;
    [DataField(5)] public uint F;
    [DataField(6)] public long G;
    [DataField(7)] public ulong H;
    [DataField(8)] public float I;
    [DataField(9)] public double J;
    [DataField(10)] public decimal K;
}
