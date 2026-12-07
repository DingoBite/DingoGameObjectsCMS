using System;
using System.Collections.Generic;
using System.Reflection;
using DingoGameObjectsCMS.AssetObjects;
using DingoGameObjectsCMS.Serialization;

namespace DingoGameObjectsCMS.Tests.Editor
{
    public static class ContentTypeCatalogTestScope
    {
        public static IDisposable Push(params Type[] fixtureTypes)
        {
            var entries = new Dictionary<Type, ContentTypeCatalogEntry>();
            if (ContentTypeCatalog.IsInstalled)
            {
                foreach (var entry in ContentTypeCatalog.Entries)
                {
                    entries.Add(entry.Type, entry);
                }
            }

            Add(typeof(GameAsset));
            foreach (var type in fixtureTypes)
            {
                Add(type);
            }
            return ContentTypeCatalog.PushForTests(entries.Values);

            void Add(Type type)
            {
                if (entries.ContainsKey(type))
                    return;
                var attribute = type.GetCustomAttribute<ContentTypeNameAttribute>(inherit: false);
                entries.Add(type, new ContentTypeCatalogEntry(attribute.Name, ContentTypeCatalog.GetKind(type), type, attribute.FormerNames));
            }
        }
    }
}
