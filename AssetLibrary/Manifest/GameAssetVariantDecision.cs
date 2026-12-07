using System.Collections.Generic;
using DingoGameObjectsCMS.AssetObjects;
using DingoGameObjectsCMS.RuntimeObjects;
using DingoGameObjectsCMS.Serialization;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace DingoGameObjectsCMS.AssetLibrary
{
    public class GameAssetVariantDecision
    {
        private readonly JObject _overrides;

        public readonly GameAssetKey Key;
        public readonly string Profile;
        public readonly string Axis;
        public readonly IReadOnlyList<string> Chain;
        public readonly string SelectedValue;
        public readonly int FallbackIndex;
        public readonly string Source;

        internal GameAssetVariantDecision(GameAssetKey key, string profile, GameAssetVariantAxis axis, int selected, string source, JObject overrides)
        {
            Key = key;
            Profile = profile;
            Axis = axis.Name;
            Chain = axis.Values;
            SelectedValue = selected < 0 ? null : axis.Values[selected];
            FallbackIndex = selected;
            Source = source;
            _overrides = overrides;
        }

        public GameAssetOverrides CopyOverrides() => _overrides?.ToObject<GameAssetOverrides>(JsonSerializer.Create(GameAssetJson.DataSettings));
    }
}
