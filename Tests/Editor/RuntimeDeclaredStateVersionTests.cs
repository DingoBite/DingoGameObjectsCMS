using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using DingoGameObjectsCMS.AssetObjects;
using DingoGameObjectsCMS.RuntimeObjects;
using DingoGameObjectsCMS.RuntimeObjects.Objects;
using DingoGameObjectsCMS.RuntimeObjects.Observation;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;
using DingoGameObjectsCMS.RuntimeObjects.Replay;
using DingoGameObjectsCMS.RuntimeObjects.StateSchema;
using DingoGameObjectsCMS.RuntimeObjects.Stores;
using DingoGameObjectsCMS.Sessions;
using DingoGameObjectsCMS.Stores;
using DingoGameObjectsCMS.Tests.Fixtures;
using NUnit.Framework;
using Unity.Collections;
using UnityEngine.Scripting;
using Hash128 = UnityEngine.Hash128;

namespace DingoGameObjectsCMS.Tests.Editor
{
    public class RuntimeDeclaredStateVersionTests
    {
        private const string STORE = "declared-state-a11";
        private const string PROFILE = "stage3-version-fixture";
        private const string KEY = "fixture.money.amount";
        private const string CONTENT = "cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc";
        private const string LEGACY_LAYOUT = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        private const string LEGACY_REGISTRY = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
        private const string CURRENT_SHAPE = "dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd";
        private static readonly Hash128 SavedGuid = Hash128.Parse("c65be823ce15494391ad2d6e880594f9");

        [Test]
        public void LegacyInt32MigrationAndCurrentReplayRestoreReadIdenticalFacts()
        {
            using var types = InstallType();
            using var scope = new RuntimeSessionTestScope(preserveInstalledRuntimeTypes: true);
            var currentSource = scope.Session;
            var sourceStore = currentSource.Stores.GetOrAddRuntimeStore(STORE);
            var unrelated = sourceStore.Create();
            var initial = sourceStore.Spawn(new GameAssetInstance(SavedGuid, new GameAssetReference(RuntimeSessionTestContent.AssetKey), null), currentSource.Content.LibraryLock, currentSource.Content.Templates);
            sourceStore.TakeRW(initial.InstanceId).AddOrReplace(new DeclaredStateVersionAmount { Amount = 37, DerivedAmount = 999, LifeCache = 444 });
            sourceStore.Remove(unrelated.InstanceId);

            var source = NewParticipant(currentSource);
            var current = MakeRegistry(source, installMigration: true).Capture(13, 4);
            var legacy = CreateLegacy(current, source);
            var destination = scope.AddPeer(RuntimeExecutionRole.OfflineAuthoritative);
            var destinationParticipant = NewParticipant(destination);
            var destinationRegistry = MakeRegistry(destinationParticipant, installMigration: true);
            var legacyBytes = RuntimeReplayCheckpointCodec.Encode(legacy);
            var currentBytes = RuntimeReplayCheckpointCodec.Encode(current);

            var decodedLegacy = RuntimeReplayCheckpointCodec.Decode(legacyBytes);
            var stagedPlan = destinationRegistry.Prevalidate(decodedLegacy);
            Assert.That(decodedLegacy.CompletedTick, Is.EqualTo(13));
            Assert.That(decodedLegacy.Cursor, Is.EqualTo(4));
            Assert.That(stagedPlan.Sections.Single().SectionVersion, Is.EqualTo(2));
            var oldLife = destination.CurrentLife;
            using (var prepared = destinationParticipant.PrepareRestoreStage(stagedPlan))
            {
                Assert.That(destination.CurrentLife, Is.SameAs(oldLife));
                var restored = prepared.TakeStore(sourceStore.Id);
                AssertFacts(restored);
                Assert.That(restored.TryTakeRO(SavedGuid, out var relocated), Is.True);
                Assert.That(relocated.InstanceId, Is.Not.EqualTo(initial.InstanceId));
            }

            Assert.That(destination.Stores.GetRuntimeStore(sourceStore.Id, StoreRealm.Server), Is.Null);
            destinationRegistry.Restore(RuntimeReplayCheckpointCodec.Decode(currentBytes));
            Assert.That(destination.CurrentLife, Is.Not.SameAs(oldLife));
            AssertFacts(destination.Stores.GetRuntimeStore(sourceStore.Id, StoreRealm.Server));
            var migratedBytes = stagedPlan.Sections.Single().Payload;
            Assert.That(migratedBytes, Is.EqualTo(current.Sections.Single().Payload));
            var reread = destinationRegistry.Capture(13, 4);
            Assert.That(reread.Sections.Single().SectionVersion, Is.EqualTo(2));
            Assert.That(RuntimeReplayCheckpointCodec.Decode(RuntimeReplayCheckpointCodec.Encode(reread)).Cursor, Is.EqualTo(4));

            SaveArtifact("A11-v1.bin", legacyBytes);
            SaveArtifact("A11-v2.bin", currentBytes);
        }

        [Test]
        public void VersionContentIntegrityAndOwnerFailureDoNotPublishPartialState()
        {
            using var types = InstallType();
            using var scope = new RuntimeSessionTestScope(preserveInstalledRuntimeTypes: true);
            var context = scope.Session;
            var store = context.Stores.GetOrAddRuntimeStore(STORE);
            var original = store.Spawn(new GameAssetInstance(SavedGuid, new GameAssetReference(RuntimeSessionTestContent.AssetKey), null), context.Content.LibraryLock, context.Content.Templates);
            store.TakeRW(original.InstanceId).AddOrReplace(new DeclaredStateVersionAmount { Amount = 37, DerivedAmount = 999, LifeCache = 444 });
            var originalLife = context.CurrentLife;
            var safe = NewParticipant(context);
            var registry = MakeRegistry(safe);
            var current = registry.Capture(13, 4);
            var legacy = CreateLegacy(current, safe);
            var future = CreateVersion(current, 9, current.Sections.Single().Payload);
            var corrupted = RuntimeReplayCheckpointCodec.Encode(current);
            corrupted[^1] ^= 1;

            Report(Assert.Catch<Exception>(() => registry.Prevalidate(legacy)), "no migration");
            Report(Assert.Catch<Exception>(() => registry.Prevalidate(future)), "newer than supported");
            var payload = current.Sections.Single().Payload;
            var unknown = new RuntimeReplayCheckpointSection(current.Sections.Single().SectionId + 1, 1, payload, RuntimeReplayHash.CalculateSha256(payload));
            var unknownEnvelope = RuntimeReplayCheckpointCodec.Create(current.CompletedTick, current.Cursor, current.SchemaHash, new[] { unknown });
            Report(Assert.Catch<Exception>(() => registry.Prevalidate(unknownEnvelope)));
            Report(Assert.Catch<Exception>(() => RuntimeReplayCheckpointCodec.Decode(corrupted)), "hash");

            var wrongContent = NewParticipant(context, new string('e', 64));
            using (var reader = new RuntimeReplayCheckpointReader(current.Sections.Single().Payload))
                Report(Assert.Catch<Exception>(() => wrongContent.Prevalidate(reader)), "content");

            var rejecting = NewParticipant(context, validate: stage =>
            {
                AssertFacts(stage.TakeStore(store.Id));
                throw new InvalidOperationException($"Rejected owner {SavedGuid} at post-link validation.");
            });
            var rejectingRegistry = MakeRegistry(rejecting);
            var rejectingPlan = rejectingRegistry.Prevalidate(current);
            var rejection = Assert.Catch<Exception>(() => rejecting.PrepareRestoreStage(rejectingPlan));
            Assert.That(rejection.Message, Does.Contain(SavedGuid.ToString()).Or.Contain("validation"));
            Report(rejection);
            Assert.That(context.CurrentLife, Is.SameAs(originalLife));
            Assert.That(context.Stores.GetRuntimeStore(store.Id, StoreRealm.Server), Is.SameAs(store));
            Assert.That(original.TakeRO<DeclaredStateVersionAmount>().Amount, Is.EqualTo(37));
            Assert.That(original.TakeRO<DeclaredStateVersionAmount>().DerivedAmount, Is.EqualTo(999));
            Assert.That(original.TakeRO<DeclaredStateVersionAmount>().LifeCache, Is.EqualTo(444));
            Assert.That(store.Retired, Is.False);
        }

        [Test]
        public void DisposedOrStaleDeclaredStageCannotRetireOrPublishOverTheCurrentStore()
        {
            using var types = InstallType();
            using var scope = new RuntimeSessionTestScope(preserveInstalledRuntimeTypes: true);
            var context = scope.Session;
            var original = CreateAmount(context, 37);
            var oldStore = context.Stores.GetRuntimeStore(STORE, StoreRealm.Server);
            var oldLife = context.CurrentLife;
            var participant = NewParticipant(context);
            var registry = MakeRegistry(participant);
            var plan = registry.Prevalidate(registry.Capture(13, 4));
            Assert.That(context.TryCreateStoreHandle(oldStore, out var oldHandle), Is.True);

            using var discarded = participant.PrepareRestoreStage(plan);
            var discardedStore = discarded.TakeStore(oldStore.Id);
            Assert.That(context.TryCreateStoreHandle(discardedStore, out _), Is.False);
            discarded.Dispose();
            Assert.That(discardedStore.Retired, Is.True);
            Assert.That(context.CurrentLife, Is.SameAs(oldLife));
            Assert.That(oldHandle.TryResolve(context, out var resolved), Is.True);
            Assert.That(resolved, Is.SameAs(oldStore));
            oldStore.TakeRW(original.InstanceId).TakeRW<DeclaredStateVersionAmount>().Amount = 38;
            Assert.That(original.TakeRO<DeclaredStateVersionAmount>().Amount, Is.EqualTo(38));

            using var stale = participant.PrepareRestoreStage(plan);
            var staleStore = stale.TakeStore(oldStore.Id);
            var successorLife = context.BeginLife();
            var successor = CreateAmount(context, 99);
            var successorStore = context.Stores.GetRuntimeStore(STORE, StoreRealm.Server);
            var publications = 0;
            context.Stores.RestoreCompleted += _ => publications++;
            Assert.Throws<OperationCanceledException>(() => stale.Publish());

            stale.Dispose();
            Assert.That(stale.IsPublished, Is.False);
            Assert.That(staleStore.Retired, Is.True);
            Assert.That(context.CurrentLife, Is.SameAs(successorLife));
            Assert.That(context.Stores.GetRuntimeStore(STORE, StoreRealm.Server), Is.SameAs(successorStore));
            Assert.That(successor.TakeRO<DeclaredStateVersionAmount>().Amount, Is.EqualTo(99));
            Assert.That(publications, Is.Zero);
        }

        [Test]
        public void CapturedOldDirtyCallbackCannotDeliverAfterDeclaredStageOpensNewLife()
        {
            using var types = InstallType();
            using var scope = new RuntimeSessionTestScope(preserveInstalledRuntimeTypes: true);
            var context = scope.Session;
            var original = CreateAmount(context, 37);
            var oldStore = context.Stores.GetRuntimeStore(STORE, StoreRealm.Server);
            var oldLife = context.CurrentLife;
            var participant = NewParticipant(context);
            var registry = MakeRegistry(participant);
            var plan = registry.Prevalidate(registry.Capture(13, 4));
            using var stage = participant.PrepareRestoreStage(plan);

            var active = oldStore;
            var oldAddress = original.RuntimeInstance;
            var address = oldAddress;
            var publications = 0;
            var observed = new List<long>();
            RuntimeStoreObserver observer = null;
            var observation = new RuntimeStoreObservationPlan(new RuntimeStoreObservationRole("Amount", typeof(DeclaredStateVersionAmount)));
            using var binding = observer = new RuntimeStoreObserver(observation, selection => selection.Include("Amount", address), store => ReferenceEquals(active, store), () =>
            {
                if (observer.TryRead(address, out DeclaredStateVersionAmount update))
                    observed.Add(update.Amount);
            });
            observer.Bind(oldStore, oldLife);
            Assert.That(context.TryCreateStoreHandle(oldStore, out var previousHandle), Is.True);

            // Capture the subscribed delegate so the pending delivery can outlive the old dispatcher.
            // A new life must be published outside a Store's flush.
            var field = typeof(RuntimeStoreObserver).GetField("_components", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.That(field, Is.Not.Null);
            var lateDirty = field.GetValue(observer) as Action<NativeArray<ObjectComponentDirty>>;
            Assert.That(lateDirty, Is.Not.Null);
            Assert.That(RuntimeComponentTypeRegistry.TryGetId(typeof(DeclaredStateVersionAmount), out var typeId), Is.True);
            using var changes = new NativeArray<ObjectComponentDirty>(new[] { new ObjectComponentDirty(oldAddress.Id, new ComponentDirty(typeId)) }, Allocator.Temp);
            oldStore.TakeRW(original.InstanceId).TakeRW<DeclaredStateVersionAmount>().Amount = 99;
            context.Stores.RestoreCompleted += _ => publications++;

            stage.Publish();
            Assert.That(stage.IsPublished, Is.True);
            Assert.That(publications, Is.EqualTo(1));
            Assert.That(previousHandle.TryResolve(context, out _), Is.False);
            Assert.That(oldLife.IsCurrent, Is.False);
            active = stage.TakeStore(oldStore.Id);
            Assert.That(active.TryTakeRO(SavedGuid, out var successor), Is.True);
            address = successor.RuntimeInstance;
            Assert.That(address.Id, Is.EqualTo(oldAddress.Id));
            Assert.That(address.Epoch, Is.Not.EqualTo(oldAddress.Epoch));
            observer.Bind(active, context.CurrentLife);
            Assert.That(observer.TryRead(address, out DeclaredStateVersionAmount restored), Is.True);
            Assert.That(restored.Amount, Is.EqualTo(37));

            lateDirty(changes);
            active.Create();
            active.FlushToQuiescence();
            Assert.That(observed, Is.Empty);
            active.TakeRW(address.Id).TakeRW<DeclaredStateVersionAmount>().Amount = 38;
            active.FlushToQuiescence();
            Assert.That(observed, Is.EqualTo(new[] { 38L }));
        }

        [Test]
        public void DeclaredStageRemainsPublishedWhenNotificationThrowsAfterCommit()
        {
            using var types = InstallType();
            using var scope = new RuntimeSessionTestScope(preserveInstalledRuntimeTypes: true);
            var context = scope.Session;
            CreateAmount(context, 37);
            var oldStore = context.Stores.GetRuntimeStore(STORE, StoreRealm.Server);
            var oldLife = context.CurrentLife;
            var participant = NewParticipant(context);
            var registry = MakeRegistry(participant);
            var plan = registry.Prevalidate(registry.Capture(13, 4));
            using var stage = participant.PrepareRestoreStage(plan);
            var candidate = stage.TakeStore(oldStore.Id);

            const string failureText = "Declared checkpoint subscriber failed after commit.";
            void FailOnCommit(IReadOnlyDictionary<FixedString32Bytes, RuntimeStore> stores)
            {
                if (stores.TryGetValue(oldStore.Id, out var value) && ReferenceEquals(value, candidate))
                    throw new InvalidOperationException(failureText);
            }

            context.Stores.ServerStores.AddListener(FailOnCommit);
            try
            {
                var failure = Assert.Catch<Exception>(() => stage.Publish());
                Assert.That(failure.ToString(), Does.Contain(failureText));
            }
            finally
            {
                context.Stores.ServerStores.RemoveListener(FailOnCommit);
            }

            Assert.That(stage.IsPublished, Is.True);
            stage.Dispose();
            Assert.That(oldLife.IsCurrent, Is.False);
            Assert.That(oldStore.Retired, Is.True);
            Assert.That(candidate.Retired, Is.False);
            Assert.That(context.Stores.GetRuntimeStore(STORE, StoreRealm.Server), Is.SameAs(candidate));
            AssertFacts(candidate);
        }

        private static GameRuntimeObject CreateAmount(RuntimeSessionContext context, long amount)
        {
            var store = context.Stores.GetOrAddRuntimeStore(STORE);
            var value = store.Spawn(new GameAssetInstance(SavedGuid, new GameAssetReference(RuntimeSessionTestContent.AssetKey), null), context.Content.LibraryLock, context.Content.Templates);
            store.TakeRW(value.InstanceId).AddOrReplace(new DeclaredStateVersionAmount { Amount = amount });
            return value;
        }

        private static RuntimeDeclaredStateCheckpointParticipant NewParticipant(RuntimeSessionContext context, string content = CONTENT, Action<RuntimeDeclaredStateCheckpointStage> validate = null)
        {
            var codec = new RuntimeStateComponentCodec<DeclaredStateVersionAmount>(KEY, RuntimeStateAddress.StoreObject, CURRENT_SHAPE,
                (writer, value, _) => writer.WriteInt64(value.Amount),
                (reader, value, _) => value.Amount = reader.ReadInt64(),
                value =>
                {
                    value.DerivedAmount = value.Amount * 2;
                    value.LifeCache = -1;
                });
            return new RuntimeDeclaredStateCheckpointParticipant(context, StoreRealm.Server, context.Content.LibraryLock, context.Content.Templates,
                new RuntimeReplayStoreScope(STORE), PROFILE, content, new RuntimeStateComponentCodec[] { codec }, new[] { new RuntimeCheckpointRole(RuntimeStateAddress.StoreObject) },
                source => source.TryTakeRO(SavedGuid, out var value) ? new[] { new RuntimeDeclaredStateObject(value, RuntimeStateAddress.StoreObject) } : Array.Empty<RuntimeDeclaredStateObject>(), validate);
        }

        private static RuntimeReplayCheckpointRegistry MakeRegistry(RuntimeDeclaredStateCheckpointParticipant participant, bool installMigration = false)
        {
            var registry = new RuntimeReplayCheckpointRegistry();
            registry.RegisterParticipant(participant);
            if (installMigration)
                registry.RegisterMigration(participant.SectionId, 1, 2, (source, target) => Transcode(source, target, LEGACY_LAYOUT, participant.LayoutFingerprint, widen: true));
            registry.Seal();
            return registry;
        }

        private static RuntimeReplayCheckpointEnvelope CreateLegacy(RuntimeReplayCheckpointEnvelope current, RuntimeDeclaredStateCheckpointParticipant participant)
        {
            using var source = new RuntimeReplayCheckpointReader(current.Sections.Single().Payload);
            using var target = new RuntimeReplayCheckpointWriter();
            Transcode(source, target, participant.LayoutFingerprint, LEGACY_LAYOUT, widen: false);
            return CreateVersion(current, 1, target.ToArray(), LEGACY_REGISTRY);
        }

        private static RuntimeReplayCheckpointEnvelope CreateVersion(RuntimeReplayCheckpointEnvelope current, uint version, byte[] data, string registryHash = null)
        {
            var section = new RuntimeReplayCheckpointSection(current.Sections.Single().SectionId, version, data, RuntimeReplayHash.CalculateSha256(data));
            return RuntimeReplayCheckpointCodec.Create(current.CompletedTick, current.Cursor, registryHash ?? current.SchemaHash, new[] { section });
        }

        private static void Transcode(RuntimeReplayCheckpointReader source, RuntimeReplayCheckpointWriter target, string from, string to, bool widen)
        {
            if (source.ReadString() != PROFILE || source.ReadString() != from || source.ReadString() != CONTENT)
                throw new FormatException("Version fixture profile, schema or content is incompatible.");
            target.WriteString(PROFILE);
            target.WriteString(to);
            target.WriteString(CONTENT);
            target.WriteByte(source.ReadByte());
            CopyCount();
            target.WriteFixedString32Bytes(source.ReadFixedString32Bytes());
            target.WriteByte(source.ReadByte());
            target.WriteUInt64(source.ReadUInt64());
            target.WriteInt64(source.ReadInt64());
            target.WriteBoolean(source.ReadBoolean());
            CopyCount();
            target.WriteString(source.ReadString());
            target.WriteByte(source.ReadByte());
            var parent = source.ReadByte();
            target.WriteByte(parent);
            if (parent == 2)
                target.WriteString(source.ReadString());
            target.WriteInt32(source.ReadInt32());
            for (var index = 0; index < 6; index++)
            {
                target.WriteString(source.ReadString());
            }
            CopyCount();
            if (source.ReadString() != KEY)
                throw new FormatException("Version fixture did not contain the expected amount.");
            target.WriteString(KEY);

            var sourceValue = new CanonicalPatchBinaryReader(source.ReadBytes());
            using var destinationValue = new CanonicalPatchBinaryWriter();
            if (widen)
                destinationValue.WriteInt64(sourceValue.ReadInt32());
            else
                destinationValue.WriteInt32(checked((int)sourceValue.ReadInt64()));
            sourceValue.RequireEnd();
            target.WriteBytes(destinationValue.ToArray());
            source.RequireEnd();

            void CopyCount()
            {
                if (source.ReadInt32() != 1)
                    throw new FormatException("Version fixture expects one store, one object and one component.");
                target.WriteInt32(1);
            }
        }

        private static void AssertFacts(RuntimeStore store)
        {
            Assert.That(store.TryTakeRO(SavedGuid, out var value), Is.True);
            var facts = value.TakeRO<DeclaredStateVersionAmount>();
            Assert.That(facts.Amount, Is.EqualTo(37));
            Assert.That(facts.DerivedAmount, Is.EqualTo(74));
            Assert.That(facts.LifeCache, Is.EqualTo(-1));
        }

        private static void Report(Exception exception, string expected = null)
        {
            Assert.That(exception, Is.Not.Null);
            if (expected != null)
                Assert.That(exception.Message, Does.Contain(expected).IgnoreCase);
            TestContext.WriteLine(exception.Message);
        }

        private static void SaveArtifact(string name, byte[] bytes)
        {
            var destination = Environment.GetEnvironmentVariable("DIGGERS_STAGE3_A11_EVIDENCE");
            if (!string.IsNullOrWhiteSpace(destination))
                File.WriteAllBytes(Path.Combine(destination, name), bytes);
        }

        private static IDisposable InstallType() => RuntimeComponentTypeRegistry.InitializeScoped(new Manifest
        {
            Version = RuntimeComponentTypeRegistry.CURRENT_MANIFEST_VERSION,
            Types = new List<Entry> { new() { RuntimeType = typeof(DeclaredStateVersionAmount), Id = 1 } },
        });
    }

    [Serializable, Preserve]
    public class DeclaredStateVersionAmount : GameRuntimeComponent<DeclaredStateVersionAmount>, IStoreDataDirty
    {
        public long Amount;
        public long DerivedAmount;
        public int LifeCache;
    }
}
