namespace Capsicum.Serialization;

/// <summary>Defines a typed wire representation selected by a field or an assembly export.</summary>
public interface IValueCodec<T> {
    static abstract T Read(ref ComponentReader reader);
    static abstract void Write(ComponentWriter writer, T value);
}
