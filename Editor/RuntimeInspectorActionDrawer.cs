using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace DingoGameObjectsCMS.Editor
{
    public abstract class RuntimeInspectorActionDrawer
    {
        private static readonly Dictionary<string, RuntimeInspectorActionDrawer> DRAWERS = new(StringComparer.Ordinal);

        public static void Register(string operation, RuntimeInspectorActionDrawer drawer) => DRAWERS.Add(operation, drawer);

        internal static bool TryGet(string operation, out RuntimeInspectorActionDrawer drawer) => DRAWERS.TryGetValue(operation ?? string.Empty, out drawer);

        public abstract void Draw(GUIContent label, JToken value, Action<JToken> submit);
    }
}
