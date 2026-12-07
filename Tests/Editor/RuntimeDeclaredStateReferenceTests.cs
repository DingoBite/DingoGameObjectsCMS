using System;
using System.Collections.Generic;
using System.Linq;
using DingoGameObjectsCMS.AssetObjects;
using DingoGameObjectsCMS.RuntimeObjects;
using DingoGameObjectsCMS.RuntimeObjects.Objects;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;
using DingoGameObjectsCMS.RuntimeObjects.Replay;
using DingoGameObjectsCMS.RuntimeObjects.StateSchema;
using DingoGameObjectsCMS.RuntimeObjects.Stores;
using DingoGameObjectsCMS.Sessions;
using DingoGameObjectsCMS.Stores;
using DingoGameObjectsCMS.Tests.Fixtures;
using NUnit.Framework;
using UnityEngine.Scripting;
using Hash128 = UnityEngine.Hash128;

namespace DingoGameObjectsCMS.Tests.Editor
{
    public class RuntimeDeclaredStateReferenceTests
    {
        private const string STORE = "declared-state-a10-refs";
        private const string PROFILE = "stage3-reference-fixture";
        private const string CONTENT = "cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc";
        private const string LINKS_LAYOUT = "dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd";
        private const string TARGET_LAYOUT = "eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee";
        private static readonly Hash128 OwnerGuid = Hash128.Parse("11111111111111111111111111111111");
        private static readonly Hash128 TargetGuid = Hash128.Parse("22222222222222222222222222222222");

        [Test]
        public void ForwardReferencesWithOneStableTargetRestoreAsOneNewHandle()
        {
            using var types = InstallTypes();
            using var scope = new RuntimeSessionTestScope(preserveInstalledRuntimeTypes: true);
            var oldTarget = CreateSourceGraph(scope.Session, correctParent: true);
            var captured = CreateRegistry(CreateParticipant(scope.Session)).Capture(21, 7);
            var decoded = RuntimeReplayCheckpointCodec.Decode(RuntimeReplayCheckpointCodec.Encode(captured));
            Assert.That(string.CompareOrdinal(OwnerGuid.ToString(), TargetGuid.ToString()), Is.Negative);

            var destination = scope.AddPeer(RuntimeExecutionRole.OfflineAuthoritative);
            var participant = CreateParticipant(destination);
            var registry = CreateRegistry(participant);
            var plan = registry.Prevalidate(decoded);

            using var stage = participant.PrepareRestoreStage(plan);
            var store = stage.TakeStore(STORE);
            Assert.That(store.TryTakeRO(OwnerGuid, out var owner), Is.True);
            Assert.That(store.TryTakeRO(TargetGuid, out var target), Is.True);
            var aliases = owner.TakeRO<DeclaredStateReferencePair>();
            Assert.That(aliases.First, Is.EqualTo(aliases.Second));
            Assert.That(aliases.First, Is.EqualTo(target.RuntimeInstance));
            Assert.That(aliases.First.Id, Is.Not.EqualTo(oldTarget.Id));
            Assert.That(store.TryTakeRO(aliases.First.Id, out var first), Is.True);
            Assert.That(store.TryTakeRO(aliases.Second.Id, out var second), Is.True);
            Assert.That(first, Is.SameAs(second));
            Assert.That(first.GUID, Is.EqualTo(TargetGuid));

            stage.Publish();
            Assert.That(destination.Stores.GetRuntimeStore(store.Id, store.Realm), Is.SameAs(store));
        }

        [TestCase((RuntimeStateAddress)77)]
        [TestCase(RuntimeStateAddress.World)]
        public void SelectedProfileRestoresItsFirstRoleWithoutChangingStableReferences(RuntimeStateAddress anchor)
        {
            using var types = InstallTypes();
            using var scope = new RuntimeSessionTestScope(preserveInstalledRuntimeTypes: true);
            CreateSourceGraph(scope.Session, correctParent: true);
            var source = CreateRegistry(CreateParticipant(scope.Session, targetRole: anchor));
            var decoded = RuntimeReplayCheckpointCodec.Decode(RuntimeReplayCheckpointCodec.Encode(source.Capture(21, 7)));
            var participant = CreateParticipant(scope.AddPeer(RuntimeExecutionRole.OfflineAuthoritative), targetRole: anchor);
            using var stage = participant.PrepareRestoreStage(CreateRegistry(participant).Prevalidate(decoded));
            var store = stage.TakeStore(STORE);
            Assert.That(store.TryTakeRO(TargetGuid, out var first), Is.True);
            Assert.That(first.InstanceId, Is.EqualTo(RuntimeStore.FIRST_USER_OBJECT_ID));
            Assert.That(store.TryTakeRO(OwnerGuid, out var owner), Is.True);
            Assert.That(owner.TakeRO<DeclaredStateReferencePair>().First, Is.EqualTo(first.RuntimeInstance));
        }

        [TestCase(RuntimeStateAddress.StoreObject)]
        [TestCase(RuntimeStateAddress.World)]
        public void SelectedProfileRejectsASecondSingletonInTheSameStore(RuntimeStateAddress role)
        {
            using var types = InstallTypes();
            using var scope = new RuntimeSessionTestScope(preserveInstalledRuntimeTypes: true);
            CreateSourceGraph(scope.Session, correctParent: true);
            var registry = CreateRegistry(CreateParticipant(scope.Session, targetRole: role, pairRole: role, singlePairRole: true));
            var error = Assert.Throws<FormatException>(() => registry.Capture(21, 7));
            Assert.That(error.Message, Does.Contain($"singleton role '{role}'"));
        }

        [Test]
        public void RestoreRejectsAResolvedTargetWithTheWrongParentBeforePublishing()
        {
            using var types = InstallTypes();
            using var scope = new RuntimeSessionTestScope(preserveInstalledRuntimeTypes: true);
            CreateSourceGraph(scope.Session, correctParent: false);
            // A deliberately permissive fixture writer produces intact bytes with an invalid owner relationship.
            var source = CreateRegistry(CreateParticipant(scope.Session, captureScope: RuntimeStateReferenceScope.SameStore));
            var captured = source.Capture(21, 7);
            var decoded = RuntimeReplayCheckpointCodec.Decode(RuntimeReplayCheckpointCodec.Encode(captured));

            var destination = scope.AddPeer(RuntimeExecutionRole.OfflineAuthoritative);
            var previousLife = destination.CurrentLife;
            var previousStore = destination.Stores.GetOrAddRuntimeStore(STORE);
            var participant = CreateParticipant(destination);
            var plan = CreateRegistry(participant).Prevalidate(decoded);

            var error = Assert.Throws<InvalidOperationException>(() =>
            {
                using var stage = participant.PrepareRestoreStage(plan);
            });
            Assert.That(error.Message, Does.Contain(TargetGuid.ToString()).And.Contain($"does not belong to owner {OwnerGuid}"));
            Assert.That(destination.CurrentLife, Is.SameAs(previousLife));
            Assert.That(destination.Stores.GetRuntimeStore(previousStore.Id, previousStore.Realm), Is.SameAs(previousStore));
            Assert.That(previousStore.Retired, Is.False);
        }

        private static RuntimeInstance CreateSourceGraph(RuntimeSessionContext session, bool correctParent)
        {
            var store = session.Stores.GetOrAddRuntimeStore(STORE);
            store.TakeRootRW();
            var reclaimedSlot = store.Create();
            var owner = Spawn(OwnerGuid, RuntimeStore.STORE_ROOT_OBJECT_ID);
            var parentId = correctParent ? owner.InstanceId : RuntimeStore.STORE_ROOT_OBJECT_ID;
            var target = Spawn(TargetGuid, parentId);
            store.TakeRW(owner.InstanceId).AddOrReplace(new DeclaredStateReferencePair { First = target.RuntimeInstance, Second = target.RuntimeInstance });
            store.TakeRW(target.InstanceId).AddOrReplace(new DeclaredStateReferenceTarget());
            store.Remove(reclaimedSlot.InstanceId);
            return target.RuntimeInstance;

            GameRuntimeObject Spawn(Hash128 guid, long parent) =>
                store.Spawn(new GameAssetInstance(guid, new GameAssetReference(RuntimeSessionTestContent.AssetKey), null),
                    session.Content.LibraryLock, session.Content.Templates, parentId: parent);
        }

        private static RuntimeDeclaredStateCheckpointParticipant CreateParticipant(RuntimeSessionContext session, RuntimeStateReferenceScope captureScope = RuntimeStateReferenceScope.SameOwner, RuntimeStateAddress targetRole = RuntimeStateAddress.StoreObject, RuntimeStateAddress pairRole = RuntimeStateAddress.StoreObject, bool singlePairRole = false)
        {
            var aliases = new RuntimeStateComponentCodec<DeclaredStateReferencePair>("fixture.reference-pair", pairRole, LINKS_LAYOUT,
                (writer, value, references) =>
                {
                    var context = references.ForField<DeclaredStateReferenceTarget>(captureScope, allowEmpty: false);
                    context.WriteRuntimeInstance(writer, value.First);
                    context.WriteRuntimeInstance(writer, value.Second);
                },
                static (reader, value, references) =>
                {
                    var context = references.ForField<DeclaredStateReferenceTarget>(RuntimeStateReferenceScope.SameOwner, allowEmpty: false);
                    value.First = context.ReadRuntimeInstance(reader);
                    value.Second = context.ReadRuntimeInstance(reader);
                });
            var marker = new RuntimeStateComponentCodec<DeclaredStateReferenceTarget>("fixture.reference-target", targetRole, TARGET_LAYOUT,
                static (_, _, _) => { }, static (_, _, _) => { });
            var codecs = new RuntimeStateComponentCodec[] { aliases, marker };
            IEnumerable<RuntimeDeclaredStateObject> Select(RuntimeStore store) => store.All.V
                .Where(entry => entry.Value.TakeRO<DeclaredStateReferencePair>() != null || entry.Value.TakeRO<DeclaredStateReferenceTarget>() != null)
                .Select(entry => new RuntimeDeclaredStateObject(entry.Value, entry.Value.TakeRO<DeclaredStateReferenceTarget>() != null ? targetRole : pairRole));
            var roles = new List<RuntimeCheckpointRole> { new(pairRole, singlePerStore: singlePairRole) };
            if (targetRole != pairRole)
                roles.Add(new RuntimeCheckpointRole(targetRole, restoreOrder: -1, singlePerStore: true));
            return new RuntimeDeclaredStateCheckpointParticipant(session, StoreRealm.Server, session.Content.LibraryLock, session.Content.Templates,
                new RuntimeReplayStoreScope(STORE), PROFILE, CONTENT, codecs, roles, Select);
        }

        private static RuntimeReplayCheckpointRegistry CreateRegistry(RuntimeDeclaredStateCheckpointParticipant participant)
        {
            var registry = new RuntimeReplayCheckpointRegistry();
            registry.RegisterParticipant(participant);
            registry.Seal();
            return registry;
        }

        private static IDisposable InstallTypes() => RuntimeComponentTypeRegistry.InitializeScoped(new Manifest
        {
            Version = RuntimeComponentTypeRegistry.CURRENT_MANIFEST_VERSION,
            Types = new List<Entry>
            {
                new() { RuntimeType = typeof(DeclaredStateReferencePair), Id = 1 },
                new() { RuntimeType = typeof(DeclaredStateReferenceTarget), Id = 2 },
            },
        });
    }

    [Serializable, Preserve]
    public class DeclaredStateReferencePair : GameRuntimeComponent<DeclaredStateReferencePair>, IStoreDataDirty
    {
        public RuntimeInstance First;
        public RuntimeInstance Second;
    }

    [Serializable, Preserve]
    public class DeclaredStateReferenceTarget : GameRuntimeComponent<DeclaredStateReferenceTarget>, IStoreDataDirty
    {
    }
}
