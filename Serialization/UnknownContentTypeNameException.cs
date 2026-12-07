#if NEWTONSOFT_EXISTS
using Newtonsoft.Json;

namespace DingoGameObjectsCMS.Serialization
{
    public class UnknownContentTypeNameException : JsonSerializationException
    {
        public string TypeName { get; }
        public string JsonPath { get; }

        public UnknownContentTypeNameException(string typeName, string jsonPath)
            : base($"Unknown content type name '{typeName ?? "<null>"}' at JSON path '{jsonPath}'.")
        {
            TypeName = typeName;
            JsonPath = jsonPath;
        }
    }
}
#endif
