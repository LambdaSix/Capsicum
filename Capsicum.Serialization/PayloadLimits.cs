using System.Text;

namespace Capsicum.Serialization;

internal struct PayloadLimits {
    internal const int DefaultMaxElements = 4096;
    internal const int DefaultMaxStringBytes = 16384;
    internal static readonly UTF8Encoding Utf8 = new(false, true);

    private readonly int _maxElements;
    private readonly int _maxStringBytes;
    private int _remainingElements;

    internal PayloadLimits(int maxElements, int maxStringBytes) {
        ArgumentOutOfRangeException.ThrowIfNegative(maxElements);
        ArgumentOutOfRangeException.ThrowIfNegative(maxStringBytes);
        _maxElements = maxElements;
        _maxStringBytes = maxStringBytes;
        _remainingElements = maxElements;
    }

    internal void Reset() => _remainingElements = _maxElements;

    internal readonly void CheckStringLength(int byteCount) {
        if (byteCount > _maxStringBytes)
            throw new InvalidDataException($"String length {byteCount} exceeds the {_maxStringBytes}-byte limit.");
    }

    internal void ConsumeArrayLength(int count) {
        if ((uint)count > (uint)_remainingElements || count > Array.MaxLength)
            throw new InvalidDataException($"Invalid array length {count} with {_remainingElements} elements remaining.");
        _remainingElements -= count;
    }
}
