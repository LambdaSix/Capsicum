using Capsicum;
using Capsicum.Serialization;

[assembly: ValueSerializer(typeof(EntityHandle), typeof(EntityHandleCodec), "capsicum.entity-reference")]

namespace Capsicum.Serialization;

/// <summary>Translates pool-local handles using the caller's reference representation and lookup tables.</summary>
public interface IEntityReferenceContext {
    void WriteReference(ComponentWriter writer, EntityHandle handle);
    EntityHandle ReadReference(ref ComponentReader reader);
}

/// <summary>Delegates reference translation to the current operation. Never persists pool slots implicitly.</summary>
public readonly struct EntityHandleCodec : IValueCodec<EntityHandle> {
    public static void Write(ComponentWriter writer, EntityHandle value) =>
        RequireContext(writer.Context).WriteReference(writer, value);

    public static EntityHandle Read(ref ComponentReader reader) =>
        RequireContext(reader.Context).ReadReference(ref reader);

    private static IEntityReferenceContext RequireContext(object? context) =>
        context as IEntityReferenceContext ??
        throw new InvalidOperationException("EntityHandle translation requires an IEntityReferenceContext.");
}
