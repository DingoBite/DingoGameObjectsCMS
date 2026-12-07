using System;
using System.Linq;
using DingoGameObjectsCMS.RuntimeObjects.Objects;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;
using DingoGameObjectsCMS.RuntimeObjects.Stores;
using DingoGameObjectsCMS.Sessions;
using DingoGameObjectsCMS.Stores;
using Newtonsoft.Json.Linq;
using UnityEditor;

namespace DingoGameObjectsCMS.Editor
{
    /// <summary>Tracks the address and captured actions shown for one inspector target.</summary>
    public class EntityInspectorTarget
    {
        private JObject _address;
        private JObject _placement;
        private JObject _displayedCard;

        public JObject OpenMatch(JObject match)
        {
            SetMatch(match?["address"] as JObject, match?["placement"] as JObject);
            return RefreshCard();
        }

        internal void SetMatch(JObject address, JObject placement)
        {
            _address = address?.DeepClone() as JObject;
            _address?.Remove("expectedPublication");
            _placement = placement?.DeepClone() as JObject;
        }

        public JObject RefreshCard() => _displayedCard = ReadSelectedCard();

        internal JObject RefreshUnityCard(out (GameRuntimeObject Value, RuntimePatchCodecRegistry Codecs) snapshot)
        {
            snapshot = default;
            if (_placement != null && RuntimeInspector.ResolveView(_placement) == null)
                return _displayedCard = RuntimeInspectionResult.Failure("placement-unavailable");
            return _displayedCard = RuntimeInspector.ReadUnityObject(_address, out snapshot);
        }

        public JObject ReadSelectedCard()
        {
            if (_placement != null && RuntimeInspector.ResolveView(_placement) == null)
                return RuntimeInspectionResult.Failure("placement-unavailable");
            return _address == null ? RuntimeInspectionResult.Failure("no-object-selected") : RuntimeInspector.Read("object", _address);
        }

        public JObject InvokeDisplayedAction(string operation, JToken value = null)
        {
            if (_placement != null && RuntimeInspector.ResolveView(_placement) == null)
                return RuntimeInspectionResult.Failure("placement-unavailable");
            var action = (_displayedCard?["actions"] as JArray)?.OfType<JObject>().FirstOrDefault(item => item.Value<string>("operation") == operation);
            if (action?["request"] is not JObject request)
                return RuntimeInspectionResult.Failure("action-unavailable");
            if (UnavailableReason(request) is string reason)
                return RuntimeInspectionResult.Failure(reason);
            var edited = (JObject)request.DeepClone();
            if (_placement != null)
                edited["placement"] = _placement.DeepClone();
            if (value != null)
                edited["value"] = value;
            return RuntimeInspector.Execute(operation, edited);
        }

        internal static string UnavailableReason(JObject request) =>
            request.Value<string>("unavailableReason") ?? (request.Value<bool?>("permitted") == false ? "action-unavailable" : null);

        public bool SelectPlacement(JObject placement)
        {
            var view = RuntimeInspectorSelection.InspectorObject(RuntimeInspector.ResolvePlacement(placement));
            if (view == null || ReadSelectedCard()["placements"] is not JArray rows ||
                !rows.OfType<JObject>().Any(row => JToken.DeepEquals(row["placement"], placement)))
                return false;
            _placement = (JObject)placement.DeepClone();
            RuntimeInspectorSelection.SelectView(view, new JObject { ["address"] = _address.DeepClone(), ["placement"] = _placement.DeepClone() });
            EditorGUIUtility.PingObject(view);
            return true;
        }
    }
}
