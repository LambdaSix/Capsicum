using System.Buffers.Binary;
using System.Text;

namespace Capsicum.Serialization;

public delegate T ReadElement<T>(ref ComponentReader reader);

/// <summary>Reads within one caller-supplied payload with a cumulative array element budget.</summary>
public ref struct ComponentReader {
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private ReadOnlySpan<byte> _bytes;
    private int _elements;
    private readonly int _stringBytes;

    public ComponentReader(ReadOnlySpan<byte> bytes, int maxElements = 4096, int maxStringBytes = 16384,
        object? context = null) {
        ArgumentOutOfRangeException.ThrowIfNegative(maxElements);
        ArgumentOutOfRangeException.ThrowIfNegative(maxStringBytes);
        _bytes = bytes;
        _elements = maxElements;
        _stringBytes = maxStringBytes;
        Context = context;
    }

    public object? Context { get; }
    public int Remaining => _bytes.Length;

    public void RequireEnd() {
        if (!_bytes.IsEmpty) throw new InvalidDataException("Unexpected trailing component data.");
    }

    public ReadOnlySpan<byte> ReadBytes(int count) {
        if ((uint)count > (uint)_bytes.Length) throw new InvalidDataException("Invalid or truncated component data.");
        ReadOnlySpan<byte> result = _bytes[..count];
        _bytes = _bytes[count..];
        return result;
    }

    public byte ReadByte() => ReadBytes(1)[0];
    public sbyte ReadSByte() => unchecked((sbyte)ReadByte());
    public bool ReadBoolean() => ReadByte() switch {
        0 => false, 1 => true, _ => throw new InvalidDataException("Expected a zero or one.")
    };
    public short ReadInt16() => BinaryPrimitives.ReadInt16LittleEndian(ReadBytes(2));
    public ushort ReadUInt16() => BinaryPrimitives.ReadUInt16LittleEndian(ReadBytes(2));
    public int ReadInt32() => BinaryPrimitives.ReadInt32LittleEndian(ReadBytes(4));
    public uint ReadUInt32() => BinaryPrimitives.ReadUInt32LittleEndian(ReadBytes(4));
    public long ReadInt64() => BinaryPrimitives.ReadInt64LittleEndian(ReadBytes(8));
    public ulong ReadUInt64() => BinaryPrimitives.ReadUInt64LittleEndian(ReadBytes(8));
    public float ReadSingle() => BinaryPrimitives.ReadSingleLittleEndian(ReadBytes(4));
    public double ReadDouble() => BinaryPrimitives.ReadDoubleLittleEndian(ReadBytes(8));

    public decimal ReadDecimal() {
        try {
            return new decimal((ReadOnlySpan<int>)[ReadInt32(), ReadInt32(), ReadInt32(), ReadInt32()]);
        } catch (ArgumentException error) {
            throw new InvalidDataException("Invalid decimal flags.", error);
        }
    }

    // BinaryWriter prefixes UTF-8 with the canonical 7-bit encoded byte count.
    public string ReadString() {
        int length = 0;
        for (int shift = 0; shift <= 28; shift += 7) {
            byte part = ReadByte();
            if ((shift == 28 && part > 7) || (shift != 0 && part == 0)) break;
            length |= (part & 127) << shift;
            if (part >= 128) continue;
            if (length > _stringBytes) throw new InvalidDataException("String exceeds byte limit.");
            try {
                return Utf8.GetString(ReadBytes(length));
            } catch (DecoderFallbackException error) {
                throw new InvalidDataException("Invalid UTF-8.", error);
            }
        }
        throw new InvalidDataException("Invalid string length.");
    }

    public T[] ReadArray<T>(ReadElement<T> read) {
        int count = ReadInt32();
        if ((uint)count > (uint)_elements || count > Array.MaxLength)
            throw new InvalidDataException($"Invalid array length {count}.");
        _elements -= count;
        if (count == 0) return [];
        var result = new T[count];
        for (int i = 0; i < count; i++) result[i] = read(ref this);
        return result;
    }

    public T ReadValue<T, TCodec>() where TCodec : IValueCodec<T> => TCodec.Read(ref this);
}
