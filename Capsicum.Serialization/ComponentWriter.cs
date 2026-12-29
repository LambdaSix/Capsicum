using System.Text;

namespace Capsicum.Serialization;

/// <summary>Writes payloads to a caller-owned stream without adding any framing.</summary>
public sealed class ComponentWriter(Stream stream, object? context = null)
    : BinaryWriter(stream, new UTF8Encoding(false, true), leaveOpen: true) {
    /// <summary>Optional per-operation state for consumer codecs.</summary>
    public object? Context { get; } = context;

    public void WriteValue<T, TCodec>(T value) where TCodec : IValueCodec<T> =>
        TCodec.Write(this, value);
}
