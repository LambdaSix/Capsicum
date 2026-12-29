namespace Capsicum.Serialization;

/// <summary>Writes payloads to a caller-owned stream without adding any framing.</summary>
public sealed class ComponentWriter : BinaryWriter {
    private PayloadLimits _limits;

    public ComponentWriter(Stream stream, object? context)
        : this(stream, context, PayloadLimits.DefaultMaxElements, PayloadLimits.DefaultMaxStringBytes) { }

    public ComponentWriter(Stream stream, object? context = null, int maxElements = PayloadLimits.DefaultMaxElements,
        int maxStringBytes = PayloadLimits.DefaultMaxStringBytes)
        : base(stream, PayloadLimits.Utf8, leaveOpen: true) {
        _limits = new PayloadLimits(maxElements, maxStringBytes);
        Context = context;
    }

    /// <summary>Optional per-operation state for consumer codecs.</summary>
    public object? Context { get; }

    internal void BeginPayload() => _limits.Reset();

    public override void Write(string value) {
        ArgumentNullException.ThrowIfNull(value);
        _limits.CheckStringLength(PayloadLimits.Utf8.GetByteCount(value));
        base.Write(value);
    }

    /// <summary>Writes a collection count and charges it to the current payload.</summary>
    public void WriteArrayLength(int count) {
        _limits.ConsumeArrayLength(count);
        Write(count);
    }

    public void WriteValue<T, TCodec>(T value) where TCodec : IValueCodec<T> =>
        TCodec.Write(this, value);
}
