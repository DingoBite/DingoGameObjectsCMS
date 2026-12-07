using System;
using DingoGameObjectsCMS.RuntimeObjects.Objects;
using DingoGameObjectsCMS.RuntimeObjects.Stores;
using DingoGameObjectsCMS.Sessions;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace DingoGameObjectsCMS.Protocol
{
    /// <summary>Explicit technical fixture; the session owner supplies the participant and its own permission check.</summary>
    public static class RuntimeDeveloperProbeFixture
    {
        public const string OPERATION = "developer.probe";

        public static IDisposable Install(RuntimeSessionLife life, RuntimeStore store, long objectId, Func<int> currentParticipant, Predicate<int> hasPermission)
        {
#if UNITY_EDITOR || DEVELOPMENT_BUILD
            if (currentParticipant == null || hasPermission == null || life?.IsCurrent != true || !life.Context.TryCreateStoreHandle(store, out var handle) || !store.TryTakeRO(objectId, out var target))
                return null;
            var action = new RuntimeDeveloperProbeAction(life, handle, target, currentParticipant, hasPermission);
            if (life.GetInspection().Register(action))
                return action;
#endif
            return null;
        }

        public static JObject Exercise(RuntimeSessionLife life, RuntimeStore store, long objectId)
        {
            if (life?.IsCurrent != true || !life.Context.TryCreateStoreHandle(store, out _) || !store.TryTakeRO(objectId, out var target))
                return RuntimeInspectionResult.Failure("fixture-target-unavailable");
            const int owner = 71;
            const int guest = 72;
            var participant = guest;
            using var registration = Install(life, store, objectId, () => participant, id => id == owner);
            var request = RuntimeInspectionResult.Address(life, store, target);
            request["sequence"] = 1;
            // Content supplied by a client cannot grant this right or change the current participant.
            request["participant"] = owner;
            request["hasPermission"] = true;
            var denied = RuntimeInspector.Execute(OPERATION, request);
            participant = owner;
            var allowed = RuntimeInspector.Execute(OPERATION, request);
            var duplicate = RuntimeInspector.Execute(OPERATION, request);
            registration?.Dispose();
            var closed = RuntimeInspector.Execute(OPERATION, request);
            return new JObject
            {
                ["unity"] = Application.unityVersion,
                ["editor"] = Application.isEditor,
                ["debugBuild"] = Debug.isDebugBuild,
                ["compiledHandler"] = typeof(RuntimeDeveloperProbeFixture).Assembly.GetType("DingoGameObjectsCMS.Protocol.RuntimeDeveloperProbeAction") != null,
                ["registered"] = registration != null,
                ["address"] = request,
                ["unauthorized"] = denied,
                ["authorized"] = allowed,
                ["duplicate"] = duplicate,
                ["afterDispose"] = closed
            };
        }
    }
}
