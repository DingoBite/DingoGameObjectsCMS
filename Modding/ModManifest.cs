using System;
using System.Collections.Generic;
using DingoGameObjectsCMS.RuntimeObjects;
using DingoGameObjectsCMS.RuntimeObjects.Objects;
using Newtonsoft.Json;
using UnityEngine;
using UnityEngine.Scripting;

namespace DingoGameObjectsCMS.Modding
{
    [Serializable, Preserve]
    public sealed class ModManifest
    {
        public const string FILE_NAME = "manifest.json";
        public const int CURRENT_VERSION = 2;

        public string Mod;
        public string GeneratedUtc;
        public int ManifestVersion = 1;

        public string ContentHash;

        public List<ModManifestEntry> Assets = new();

        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public List<string> ContentTypes;
    }

    [Serializable, Preserve]
    public sealed class ModManifestEntry
    {
        public GameAssetKey Key;
        public Hash128 GUID;
        public string RelativeJsonPath;
    }
}
