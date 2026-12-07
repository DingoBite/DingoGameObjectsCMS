using System;
using DingoGameObjectsCMS.Sessions;
using Newtonsoft.Json.Linq;

namespace DingoGameObjectsCMS.Editor
{
    public class InspectorHistoryReader : IDisposable
    {
        private readonly string _consumerId;
        private JObject _store;
        public bool HasTarget => _store != null;

        public InspectorHistoryReader(string consumerId) => _consumerId = consumerId;

        public JObject Start(JObject target)
        {
            var address = Address(target);
            var result = RuntimeInspector.Execute("history.start", address);
            if (result.Value<bool?>("ok") == true && !JToken.DeepEquals(_store, address))
            {
                Dispose();
                _store = address;
            }
            return result;
        }

        public JObject Stop(JObject target)
        {
            var address = Address(target);
            if (!JToken.DeepEquals(_store, address))
                return RuntimeInspectionResult.Failure("history-reader-does-not-own-this-target");
            var result = RuntimeInspector.Execute("history.stop", address);
            _store = null;
            return result;
        }

        public void Dispose()
        {
            if (_store == null)
                return;
            RuntimeInspector.Execute("history.stop", _store);
            _store = null;
        }

        private JObject Address(JObject target)
        {
            var address = new JObject { ["consumerId"] = _consumerId };
            foreach (var field in new[] { "sessionId", "inspectionSessionId", "lifeGeneration", "storeId", "realm", "storeGeneration", "epoch" })
            {
                address[field] = target[field]?.DeepClone();
            }
            return address;
        }
    }
}
