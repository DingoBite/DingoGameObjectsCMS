using System;
using System.Collections.Generic;
using DingoGameObjectsCMS.Serialization;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityObject = UnityEngine.Object;

namespace DingoGameObjectsCMS.AssetObjects.Authoring
{
    public class NativePrefabValueDocument
    {
        private readonly JsonSerializer _serializer;

        public NativePrefabValueDocument()
        {
            _serializer = JsonSerializer.Create(GameAssetJson.Settings);
            _serializer.NullValueHandling = NullValueHandling.Include;
            _serializer.Converters.Insert(0, new NativePrefabResourceTokenConverter());
        }

        public JObject Capture(IReadOnlyList<GameAssetComponent> components)
        {
            var captured = new JArray();
            foreach (var component in components)
            {
                var value = JObject.FromObject(component, _serializer);
                _serializer.SerializationBinder.BindToName(component.GetType(), out _, out var type);
                value[GameAssetDocumentComposer.TYPE_PROPERTY] = type;
                captured.Add(value);
            }
            return new JObject { [GameAssetDocumentComposer.COMPONENTS_PROPERTY] = captured };
        }

        public GameAssetComponent[] Read(JObject document) =>
            document[GameAssetDocumentComposer.COMPONENTS_PROPERTY]?.ToObject<GameAssetComponent[]>(_serializer)
            ?? throw new JsonSerializationException("A native prefab value document requires a component array.");

        public static bool IsResourceToken(JToken value) => value?.Annotation<UnityObject>() != null;
    }

    public class NativePrefabResourceTokenConverter : JsonConverter
    {
        private const string RESOURCE_ID = "NativePrefabResource";
        private readonly Dictionary<UnityObject, int> _ids = new();

        public override bool CanConvert(Type objectType) => typeof(UnityObject).IsAssignableFrom(objectType);

        public override void WriteJson(JsonWriter writer, object value, JsonSerializer serializer)
        {
            if (value is not UnityObject resource || resource == null)
            {
                writer.WriteNull();
                return;
            }
            if (writer is not JTokenWriter tokens)
                throw new JsonSerializationException("A native prefab resource must be captured into an in-memory document.");

            if (!_ids.TryGetValue(resource, out var id))
            {
                id = _ids.Count;
                _ids.Add(resource, id);
            }

            tokens.WriteStartObject();
            // Cloning a document keeps the annotation. A JSON value from a mounted module cannot supply it.
            tokens.CurrentToken.AddAnnotation(resource);
            tokens.WritePropertyName(RESOURCE_ID);
            tokens.WriteValue(id);
            tokens.WriteEndObject();
        }

        public override object ReadJson(JsonReader reader, Type objectType, object existingValue, JsonSerializer serializer)
        {
            if (reader.TokenType == JsonToken.Null)
                return null;

            var token = (reader as JTokenReader)?.CurrentToken as JObject;
            var reference = token?.Annotation<UnityObject>();
            if (token == null || reference == null || token.Count != 1
                || token[RESOURCE_ID] is not JValue idToken || idToken.Type != JTokenType.Integer
                || !_ids.TryGetValue(reference, out var id) || !JToken.DeepEquals(idToken, new JValue(id))
                || !objectType.IsInstanceOfType(reference))
                throw new JsonSerializationException($"Field '{reader.Path}' requires a captured {objectType.Name} reference.");

            reader.Skip();
            return reference;
        }
    }
}
