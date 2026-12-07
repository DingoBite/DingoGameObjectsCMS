using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using static DingoGameObjectsCMS.Sessions.RuntimeInspectionResult;
using DingoGameObjectsCMS.RuntimeObjects.Objects;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;
using DingoGameObjectsCMS.RuntimeObjects.Stores;
using DingoGameObjectsCMS.Stores;
using Newtonsoft.Json.Linq;
using Unity.Collections;
using UnityEngine;

namespace DingoGameObjectsCMS.Sessions
{
    public static class RuntimeInspector
    {
        private static readonly Dictionary<string, Func<RuntimeSessionLife, RuntimeStore, JObject, JObject>> StoreReaders = new(StringComparer.Ordinal)
        {
            ["history"] = (life, store, request) => life.FindInspection()?.History(store, request.Value<ulong>("afterVersion"), request.Value<long?>("objectId")) ?? RuntimeInspectionSession.EmptyHistory(),
            ["lock"] = (life, store, _) => RuntimeInspectorSnapshot.Library(life.Context.Content.Locks.TryGet(store.Id, store.Realm, out var catalog) ? catalog : life.Context.Content.LibraryLock),
            ["replication"] = ReadReplication
        };

        public static IEnumerable<string> StoreReadOperations => StoreReaders.Keys;
        public static IEnumerable<string> ReadOperations => new[] { "sessions", "stores", "tree", "object" }.Concat(StoreReadOperations);

        private static JObject ReadReplication(RuntimeSessionLife life, RuntimeStore store, JObject request)
        {
            var inspection = life.FindInspection();
            var reader = store.Realm == StoreRealm.Server ? inspection?.ReadServerReplication : inspection?.ReadClientReplication;
            return reader?.Invoke(store, request.Value<int?>("connectionId")) ?? new JObject { ["ok"] = true, ["state"] = life.Context.Role == RuntimeExecutionRole.OfflineAuthoritative ? "offline" : "channel-unavailable" };
        }

        public static JObject Read(string operation, JObject request) => Dispatch(operation, request, false, out _);
        public static JObject Execute(string operation, JObject request) => Dispatch(operation, request, true, out _);

        internal static JObject ReadUnityObject(JObject request, out (GameRuntimeObject Value, RuntimePatchCodecRegistry Codecs) snapshot) =>
            Dispatch("object", request, false, out snapshot, includeComponentFields: false);

        private static JObject Dispatch(string operation, JObject request, bool write, out (GameRuntimeObject Value, RuntimePatchCodecRegistry Codecs) snapshot, bool includeComponentFields = true)
        {
            snapshot = default;
            try
            {
                if (!write && operation == "sessions")
                    return RuntimeInspectorSnapshot.Sessions();
                if (request == null || !RuntimeSessionDirectory.TryFind(request.Value<ulong>("sessionId"), out var context) || !MatchesInspectionSession(context, request))
                    return Failure("session-unavailable");
                var life = context.CurrentLife;
                if (life == null || !life.IsCurrent || life.LifeGeneration != request.Value<ulong>("lifeGeneration"))
                    return Failure("life-unavailable");
                if (!write && operation == "stores")
                    return RuntimeInspectorSnapshot.Stores(life);
                if (!write && operation == "lock" && request["storeId"] == null)
                    return RuntimeInspectorSnapshot.Library(context.Content.LibraryLock);

                var name = request.Value<string>("storeId");
                var realmName = request.Value<string>("realm");
                if (string.IsNullOrEmpty(name) || Encoding.UTF8.GetByteCount(name) > FixedString32Bytes.UTF8MaxLengthInBytes || !Enum.TryParse<StoreRealm>(realmName, out var realm) || realm.ToString() != realmName)
                    return Failure("invalid-store-address");
                if (!context.Stores.TryGetRuntimeStore(new FixedString32Bytes(name), request.Value<uint>("storeGeneration"), realm, out var store) || store.Retired || store.Epoch != request.Value<uint>("epoch"))
                    return Failure("store-unavailable");
                var version = store.DirtyPublishVersion;
                var expected = request.Value<ulong?>("expectedPublication");
                if (expected.HasValue && expected.Value != version)
                    return Failure("publication-changed");
                JObject result;
                GameRuntimeObject unityTarget = null;
                var consumer = request.Value<string>("consumerId");
                if (write && (operation == "history.start" || operation == "history.stop") && (string.IsNullOrWhiteSpace(consumer) || consumer.Length > 128))
                    return Failure("consumer-required");
                if (write && operation == "history.start")
                    result = life.GetInspection().StartHistory(store, consumer) ? new JObject { ["ok"] = true } : Failure("store-unavailable");
                else if (write && operation == "history.stop")
                {
                    life.FindInspection()?.StopHistory(store, consumer);
                    result = new JObject { ["ok"] = true };
                }
                else if (!write && StoreReaders.TryGetValue(operation ?? string.Empty, out var read))
                    result = read(life, store, request);
                else
                {
                    if (store.HasUnpublishedChanges)
                        return Failure("publication-pending");
                    if (!write && operation == "tree")
                        result = RuntimeInspectorSnapshot.Tree(life, store, request);
                    else
                    {
                        var id = request.Value<long?>("objectId");
                        if (!id.HasValue || !store.TryTakeRO(id.Value, out var target) || request.Value<string>("objectGuid") != target.GUID.ToString())
                            return Failure("object-unavailable");
                        if (write)
                            return life.FindInspection()?.Request(operation, store, target, request) ?? Failure("action-unavailable");
                        if (operation != "object")
                            return Failure("unknown-operation");
                        result = RuntimeInspectorSnapshot.Object(life, store, target, includeComponentFields);
                        if (!includeComponentFields)
                            unityTarget = target;
                    }
                    if (!life.IsCurrent || version != store.DirtyPublishVersion || store.HasUnpublishedChanges)
                        return Failure("publication-changed");
                }
                result["publicationVersion"] = version;
                result["address"] ??= Address(life, store);
                if (unityTarget != null)
                    snapshot = (unityTarget, context.Content.PatchCodecs);
                return result;
            }
            catch (Exception error) when (error is FormatException || error is OverflowException || error is InvalidCastException || error is ArgumentException)
            {
                return Failure("invalid-request");
            }
        }

        public static JArray Find(GameObject view) => Find(view, false);

        internal static JArray FindAuthoring(GameObject root) => Find(root, true);

        private static JArray Find(GameObject selection, bool byAuthoring)
        {
            var rows = new JArray();
            if (selection == null)
                return rows;
            foreach (var session in RuntimeSessionDirectory.Capture())
            {
                if (!RuntimeSessionDirectory.TryFind(session.SessionId, out var context) || context.CurrentLife?.IsCurrent != true)
                    continue;
                var life = context.CurrentLife;
                var registry = life.FindPlacements();
                if (registry == null)
                    continue;
                foreach (var binding in byAuthoring ? registry.FindAuthoring(selection) : registry.Find(selection))
                {
                    var row = Placement(binding);
                    if (binding.Source.Store != null && binding.Source.Store.TryTakeRO(binding.Source.ObjectId, out var target))
                        row["address"] = Address(life, binding.Source.Store, target);
                    rows.Add(row);
                }
            }
            return rows;
        }

        public static GameObject ResolveView(JObject placement) => ResolvePlacement(placement)?.View;

        public static RuntimePlacementBinding ResolvePlacement(JObject placement)
        {
            if (placement == null)
                return null;
            try
            {
                var address = new RuntimePlacementAddress(placement.Value<ulong>("sessionId"), placement.Value<ulong>("lifeGeneration"), placement.Value<ulong>("scopeId"), placement.Value<ulong>("bindingId"), placement.Value<string>("authoredId"), placement.Value<string>("role"));
                if (RuntimeSessionDirectory.TryFind(address.SessionId, out var session) && MatchesInspectionSession(session, placement) && session.CurrentLife?.IsCurrent == true && session.CurrentLife.FindPlacements() != null && session.CurrentLife.FindPlacements().TryResolve(address, out var binding))
                    return binding;
            }
            catch (Exception error) when (error is FormatException || error is OverflowException || error is InvalidCastException)
            {
                return null;
            }
            return null;
        }

        private static bool MatchesInspectionSession(RuntimeSessionContext context, JObject request)
        {
            var identity = request.Value<string>("inspectionSessionId");
            return identity == null || string.Equals(identity, context.InspectionSessionId, StringComparison.Ordinal);
        }
    }
}
