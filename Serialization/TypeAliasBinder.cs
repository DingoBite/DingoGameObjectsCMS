using System;
using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;

namespace DingoGameObjectsCMS.Serialization
{
    public sealed class TypeAliasBinder : ISerializationBinder
    {
        public void BindToName(Type serializedType, out string assemblyName, out string typeName)
        {
            if (serializedType == null)
                throw new ArgumentNullException(nameof(serializedType));
            if (!ContentTypeCatalog.TryGetEntry(serializedType, out var entry) || !IsAssetType(entry.Kind))
                throw new JsonSerializationException($"Type '{serializedType.FullName}' is not registered for polymorphic serialization.");

            assemblyName = null;
            typeName = entry.Name;
        }

        public Type BindToType(string assemblyName, string typeName)
        {
            if (assemblyName != null)
                throw new JsonSerializationException($"Content type name '{typeName}' must not specify an assembly.");
            if (string.IsNullOrWhiteSpace(typeName))
                throw new JsonSerializationException("A registered content type name is required for polymorphic deserialization.");
            if (ContentTypeCatalog.TryResolve(typeName, out var entry, out _) && IsAssetType(entry.Kind))
                return entry.Type;

            throw new JsonSerializationException($"Content type name '{typeName}' is not registered for polymorphic deserialization.");
        }

        private static bool IsAssetType(ContentTypeKind kind) => kind is ContentTypeKind.Root or ContentTypeKind.Component;
    }
}
