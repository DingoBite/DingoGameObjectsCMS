using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using DingoGameObjectsCMS.AssetLibrary.Manifest;
using DingoGameObjectsCMS.Modding;
using DingoGameObjectsCMS.RuntimeObjects;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace DingoGameObjectsCMS.AssetLibrary
{
    public readonly struct GameAssetTextResult
    {
        public readonly string Text, Language, Module, Diagnostic;
        public bool Found => Module != null;

        public GameAssetTextResult(string text, string language, string module, string diagnostic = null)
        {
            Text = text;
            Language = language;
            Module = module;
            Diagnostic = diagnostic;
        }
    }

    public class GameAssetTextCatalog
    {
        public const string FILE_NAME = "content-strings.json";
        public const string LANGUAGE_AXIS = "language";
        public const string BASE_LANGUAGE = "base";
        public const string REFERENCE_PREFIX = "@text:";

        private readonly Dictionary<(string Language, string Key), GameAssetTextResult> _entries = new();
        public IReadOnlyList<string> Languages { get; }

        public GameAssetTextCatalog(IReadOnlyList<ModPackage> modules, GameAssetContentRequest request)
        {
            var axis = request.Axes.FirstOrDefault(value => value.Name == LANGUAGE_AXIS);
            var languages = (axis?.Values ?? Array.Empty<string>()).Append(BASE_LANGUAGE).Distinct(StringComparer.Ordinal);
            Languages = Array.AsReadOnly(languages.ToArray());
            foreach (var module in modules)
            {
                if (!module.Contains(FILE_NAME))
                    continue;

                var file = new GameAssetResourceRef(module.ModuleId, FILE_NAME);
                var document = JObject.Parse(module.ReadAllText(file), new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error });
                foreach (var language in document.Properties())
                {
                    if (string.IsNullOrWhiteSpace(language.Name) || language.Value is not JObject table)
                        throw new InvalidDataException($"CMS text table '{file}' requires an object of strings for language '{language.Name}'.");
                    foreach (var entry in table.Properties())
                    {
                        if (string.IsNullOrWhiteSpace(entry.Name) || entry.Value.Type != JTokenType.String)
                            throw new InvalidDataException($"CMS text table '{file}' requires a string for '{language.Name}/{entry.Name}'.");
                        var key = (language.Name, entry.Name);
                        if (_entries.TryGetValue(key, out var previous))
                            throw new InvalidDataException($"CMS text '{language.Name}/{entry.Name}' is declared by both '{previous.Module}' and '{module.ModuleId}'.");
                        _entries.Add(key, new GameAssetTextResult(entry.Value.Value<string>(), language.Name, module.ModuleId));
                    }
                }
            }
        }

        public GameAssetTextResult Resolve(string key, string consumer)
        {
            foreach (var language in Languages)
            {
                if (_entries.TryGetValue((language, key), out var value))
                    return value;
            }
            var diagnostic = $"CMS text '{key}' for '{consumer}' is missing in language chain [{string.Join(", ", Languages)}].";
            return new GameAssetTextResult($"[{key}]", null, null, diagnostic);
        }

        public string Read(string key, string consumer)
        {
            var result = Resolve(key, consumer);
            if (!result.Found)
                Debug.LogWarning(result.Diagnostic);
            return result.Text;
        }

        // A composed base can alias the authored token that another derived definition still needs.
        public JObject Materialize(GameAssetKey asset, JObject document)
        {
            if (document["Components"] is not JArray components || !References(components).Any())
                return document;
            var effective = (JObject)document.DeepClone();
            foreach (var value in References((JArray)effective["Components"]))
            {
                var key = ((string)value.Value).Substring(REFERENCE_PREFIX.Length);
                value.Value = Read(key, $"{asset}/{value.Path}");
            }
            return effective;
        }

        private static IEnumerable<JValue> References(JArray components) => components.Descendants().OfType<JValue>()
            .Where(value => value.Type == JTokenType.String && value.Value is string text && text.StartsWith(REFERENCE_PREFIX, StringComparison.Ordinal));
    }
}
