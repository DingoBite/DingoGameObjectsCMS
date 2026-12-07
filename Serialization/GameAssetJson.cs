#if NEWTONSOFT_EXISTS
using DingoGameObjectsCMS.AssetObjects;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace DingoGameObjectsCMS.Serialization
{
    public static class GameAssetJson
    {
        public static readonly JsonSerializerSettings Settings = new();
        public static readonly JsonSerializerSettings DataSettings = new();
        public static readonly JsonSerializer JsonSerializer;

        static GameAssetJson()
        {
            ConfigureBaseSettings(Settings);
            Settings.TypeNameHandling = TypeNameHandling.Auto;
            Settings.SerializationBinder = new TypeAliasBinder();
            ConfigureBaseSettings(DataSettings);
            DataSettings.TypeNameHandling = TypeNameHandling.None;
            DataSettings.SerializationBinder = Settings.SerializationBinder;
            JsonSerializer = JsonSerializer.Create(Settings);
        }

        public static string ToJson(this GameAssetScriptableObject asset, bool pretty = true)
        {
            var formatting = pretty ? Formatting.Indented : Formatting.None;
            if (asset is null)
                return JsonConvert.SerializeObject(asset, typeof(GameAssetScriptableObject), formatting, Settings);

            using var writer = new JTokenWriter();
            JsonSerializer.CreateDefault(Settings).Serialize(writer, asset, typeof(GameAssetScriptableObject));
            var document = GameAssetDocumentComposer.NormalizeTypeNames((JObject)writer.Token);
            return document.ToString(formatting);
        }

        public static GameAssetScriptableObject FromJson(string json) => JsonConvert.DeserializeObject<GameAssetScriptableObject>(json, Settings);
        public static GameAssetScriptableObject FromJObject(JObject json) => json?.ToObject<GameAssetScriptableObject>(JsonSerializer);

        public static T FromJson<T>(this string json) where T : GameAssetScriptableObject
        {
            return JsonConvert.DeserializeObject<T>(json, Settings);
        }

        private static void ConfigureBaseSettings(JsonSerializerSettings settings)
        {
            settings.ReferenceLoopHandling = ReferenceLoopHandling.Ignore;
            settings.NullValueHandling = NullValueHandling.Ignore;
            settings.MetadataPropertyHandling = MetadataPropertyHandling.ReadAhead;
            settings.ObjectCreationHandling = ObjectCreationHandling.Replace;
            settings.ContractResolver = new UnitySerializeFieldContractResolver();
            settings.Converters.Add(new UnityFixedStringJsonConverter());
            GameRuntimeJson.AddUnityConverters(settings);
        }
    }
}
#endif
