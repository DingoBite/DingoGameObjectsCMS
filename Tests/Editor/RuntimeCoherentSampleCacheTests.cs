using System;
using System.Collections;
using System.Collections.Generic;
using DingoGameObjectsCMS.Protocol;
using DingoGameObjectsCMS.RuntimeObjects.Objects;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;
using DingoGameObjectsCMS.RuntimeObjects.Stores;
using DingoGameObjectsCMS.RuntimeObjects.Temporal;
using DingoGameObjectsCMS.Stores;
using DingoUnityExtensions;
using DingoGameObjectsCMS.Tests.Fixtures;
using NUnit.Framework;
using Unity.Entities;
using UnityEngine;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace DingoGameObjectsCMS.Tests.Editor
{
    public class RuntimeCoherentSampleCacheTests
    {
        private const string HASH = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        private readonly RuntimeComponentValueSnapshotTests _generated = new();
        private readonly List<IDisposable> _owned = new();
        private RuntimePatchCodecRegistry _registry;
        private RuntimeCoherentSampleProfile _profile;
        private RuntimeCoherentStreamIdentity _stream;
        private World _world;
        private RuntimeSessionTestScope _session;
        private GameObject _coroutineParent;
        private uint _type;

        [UnityOneTimeSetUp]
        public IEnumerator CompileGeneratedCodecs() => _generated.CompileGeneratedCodecs();

        [SetUp]
        public void SetUp()
        {
            _registry = _generated.GetGeneratedRegistry();
            _type = _registry.Get(typeof(RuntimeSnapshotFixture_GRC)).ComponentTypeId;
            _profile = new RuntimeCoherentSampleProfile("test/canonical-cache", 1, _registry.SchemaHash, "cms/canonical", 1, HASH, _type);
            _stream = new RuntimeCoherentStreamIdentity(1, 2, 3, 4);
            if (CoroutineParent.GetNoCheck() == null)
            {
                _coroutineParent = new GameObject(nameof(RuntimeCoherentSampleCacheTests));
                _coroutineParent.AddComponent<CoroutineParent>();
            }
            _session = new RuntimeSessionTestScope(label: nameof(RuntimeCoherentSampleCacheTests), preserveInstalledRuntimeTypes: true);
            _world = _session.World;
            _world.GetOrCreateSystemManaged<EndSimulationEntityCommandBufferSystem>();
        }

        [TearDown]
        public void TearDown()
        {
            for (var i = _owned.Count - 1; i >= 0; i--)
            {
                _owned[i].Dispose();
            }
            _owned.Clear();
            _session?.Dispose();
            if (_coroutineParent != null)
                Object.DestroyImmediate(_coroutineParent);
            _coroutineParent = null;
        }

        [OneTimeTearDown]
        public void ReleaseGeneratedCompilerFiles() => _generated.ReleaseCompilerFiles();

        [Test]
        public void CacheOwnsFrozenValuesAfterCallerMutationAndIndependentCopies()
        {
            var cache = Cache();
            var source = Value(10);
            var lease = Store(cache, 1, source);
            source.Count = 99;
            source.Numbers[0] = 99;
            var first = lease.Frame.Copy<RuntimeSnapshotFixture_GRC>(StoreRef(), 1);
            first.Numbers[0] = 77;
            var second = lease.Frame.Copy<RuntimeSnapshotFixture_GRC>(StoreRef(), 1);
            Assert.That(second.Count, Is.EqualTo(10));
            Assert.That(second.Numbers[0], Is.EqualTo(3));
            Assert.That(second, Is.Not.SameAs(first));
            Assert.That(lease.Frame.Manifest.Sample.Sequence, Is.EqualTo(1));
        }

        [Test]
        public void AdmissionUsesTheSameFrozenSlotsForCanonicalValidationAndStoredValues()
        {
            var codec = InstallEncodeProbe();
            var cache = Cache();
            var original = Describe(1, Value(10));
            var replacement = new RuntimeCoherentSampleValue(original.Values[0].Slot, new RuntimeComponentValueSnapshot(_registry, Value(99)));
            codec.OnEncode = () => original.Values[0] = replacement;

            Success(cache.TryStoreDecoded(original.Manifest, original.References, original.Values, out var lease));
            Own(lease);

            Assert.That(original.Values[0].Values.Copy<RuntimeSnapshotFixture_GRC>().Count, Is.EqualTo(99));
            Assert.That(lease.Frame.Copy<RuntimeSnapshotFixture_GRC>(StoreRef(), 1).Count, Is.EqualTo(10));
            Assert.That(lease.Frame.Manifest.CanonicalStateHash, Is.EqualTo(original.Manifest.CanonicalStateHash));
            original.Values[0] = new RuntimeCoherentSampleValue(original.Values[0].Slot, new RuntimeComponentValueSnapshot(_registry, Value(200)));
            Assert.That(lease.Frame.Copy<RuntimeSnapshotFixture_GRC>(StoreRef(), 1).Count, Is.EqualTo(10));
        }

        [Test]
        public void EvictedPinnedBaseRetainsItsValuesAndBudgetButCannotBeRediscovered()
        {
            var budget = new RuntimeTemporalHistoryBudget(1_000_000, 16);
            var cache = Cache(budget, 1, 2);
            var first = Store(cache, 1, Value(10));
            var oldManifest = first.Frame.Manifest;
            var second = Store(cache, 2, Value(20));
            var retained = budget.RetainedBytes;
            Assert.That(cache.IndexedCount, Is.EqualTo(1));
            Assert.That(cache.RetainedCount, Is.EqualTo(2));
            Assert.That(cache.TryRead(oldManifest.Sample, oldManifest.ManifestHash, out _), Is.EqualTo(RuntimeTemporalHistoryResult.HistoryUnavailable));
            Success(first.TryRetain(out var oldPin));
            Assert.That(oldPin.Frame, Is.SameAs(first.Frame));
            oldPin.Dispose();
            Assert.That(first.Frame.Copy<RuntimeSnapshotFixture_GRC>(StoreRef(), 1).Count, Is.EqualTo(10));
            var third = Describe(3, Value(30));
            Assert.That(cache.TryStoreDecoded(third.Manifest, third.References, third.Values, out _), Is.EqualTo(RuntimeTemporalHistoryResult.BudgetExceeded));
            Assert.That(budget.RetainedBytes, Is.EqualTo(retained));
            first.Dispose();
            Assert.That(cache.RetainedCount, Is.EqualTo(1));
            Assert.That(budget.RetainedBytes, Is.LessThan(retained));
            Success(cache.TryStoreDecoded(third.Manifest, third.References, third.Values, out var admitted));
            Own(admitted);
            Assert.That(second.Frame.Copy<RuntimeSnapshotFixture_GRC>(StoreRef(), 1).Count, Is.EqualTo(20));
        }

        [Test]
        public void DisposingOwnerPreservesExistingPinUntilItsLastRelease()
        {
            var budget = new RuntimeTemporalHistoryBudget(1_000_000, 16);
            var cache = Cache(budget);
            var lease = Store(cache, 1, Value(10));
            var frame = lease.Frame;
            cache.Dispose();
            Assert.That(frame.Copy<RuntimeSnapshotFixture_GRC>(StoreRef(), 1).Count, Is.EqualTo(10));
            Assert.That(cache.TryRead(frame.Manifest.Sample, frame.Manifest.ManifestHash, out _), Is.EqualTo(RuntimeTemporalHistoryResult.StaleOwner));
            Assert.That(lease.TryRetain(out _), Is.EqualTo(RuntimeTemporalHistoryResult.StaleOwner));
            Assert.That(budget.RetainedBytes, Is.GreaterThan(0));
            lease.Dispose();
            lease.Dispose();
            Assert.That(budget.ActiveReadLeases, Is.Zero);
            Assert.That(budget.RetainedBytes, Is.Zero);
            Assert.Throws<ObjectDisposedException>(() => frame.ComponentAt(0));
            Assert.Throws<ObjectDisposedException>(() => _ = lease.Frame);
        }

        [Test]
        public void ExactDuplicatePinsOneEntryAndConflictingIdentityCannotReplaceIt()
        {
            var cache = Cache();
            var first = Store(cache, 1, Value(10));
            var same = Describe(1, Value(10));
            Success(cache.TryStoreDecoded(same.Manifest, same.References, same.Values, out var duplicate));
            Own(duplicate);
            Assert.That(duplicate.Frame, Is.SameAs(first.Frame));
            Assert.That(cache.RetainedCount, Is.EqualTo(1));
            var conflict = Describe(1, Value(20));
            Assert.That(cache.TryStoreDecoded(conflict.Manifest, conflict.References, conflict.Values, out _), Is.EqualTo(RuntimeTemporalHistoryResult.BaselineMismatch));
            Assert.That(first.Frame.Copy<RuntimeSnapshotFixture_GRC>(StoreRef(), 1).Count, Is.EqualTo(10));
        }

        [Test]
        public void PinLimitFailureDoesNotEvictThePreviousBase()
        {
            var budget = new RuntimeTemporalHistoryBudget(1_000_000, 1);
            var cache = Cache(budget, 1, 2);
            var first = Store(cache, 1, Value(10));
            var firstHash = first.Frame.Manifest.ManifestHash;
            var retained = budget.RetainedBytes;
            var next = Describe(2, Value(20));
            Assert.That(cache.TryStoreDecoded(next.Manifest, next.References, next.Values, out _), Is.EqualTo(RuntimeTemporalHistoryResult.LeaseLimitExceeded));
            Assert.That(cache.IndexedCount, Is.EqualTo(1));
            Assert.That(cache.RetainedCount, Is.EqualTo(1));
            Assert.That(budget.RetainedBytes, Is.EqualTo(retained));
            first.Dispose();
            Success(cache.TryRead(new RuntimeCoherentSampleIdentity(_stream, 1), firstHash, out var stillIndexed));
            Own(stillIndexed);
        }

        [Test]
        public void FailedCanonicalHashReleasesAllAdmissionBytes()
        {
            var budget = new RuntimeTemporalHistoryBudget(1_000_000, 8);
            var cache = Cache(budget);
            var data = Describe(1, Value(10));
            var invalid = new RuntimeCoherentSampleManifest(data.Manifest.Sample, data.Manifest.Boundary, data.Manifest.Base, _profile, HASH, HASH, data.Manifest.Stores, data.Manifest.Objects, data.Manifest.Components, data.Manifest.Dependencies);
            var retained = budget.RetainedBytes;
            Assert.That(cache.TryStoreDecoded(invalid, data.References, data.Values, out _), Is.EqualTo(RuntimeTemporalHistoryResult.BaselineMismatch));
            Assert.That(budget.RetainedBytes, Is.EqualTo(retained));
            Assert.That(budget.ActiveReadLeases, Is.Zero);
            Assert.That(cache.RetainedCount, Is.Zero);
        }

        [Test]
        public void ExplicitAbsentComponentNeverInheritsAnOlderValue()
        {
            var cache = Cache();
            Store(cache, 1, Value(10));
            var absent = Describe(2, null);
            Success(cache.TryStoreDecoded(absent.Manifest, absent.References, absent.Values, out var lease));
            Own(lease);
            Assert.That(lease.Frame.Copy<RuntimeSnapshotFixture_GRC>(StoreRef(), 1), Is.Null);
            Assert.That(lease.Frame.ComponentAt(0).Slot.Presence, Is.EqualTo(RuntimeCoherentPresence.Absent));
        }

        [Test]
        public void EvictionCannotGiveTheSamePinnedIdentityDifferentContents()
        {
            var cache = Cache(indexed: 1, retained: 3);
            var first = Store(cache, 1, Value(10));
            Store(cache, 2, Value(20));
            var conflict = Describe(1, Value(99));
            var bytes = cache.Budget.RetainedBytes;
            Assert.That(cache.TryStoreDecoded(conflict.Manifest, conflict.References, conflict.Values, out _), Is.EqualTo(RuntimeTemporalHistoryResult.BaselineMismatch));
            Assert.That(cache.RetainedCount, Is.EqualTo(2));
            Assert.That(cache.Budget.RetainedBytes, Is.EqualTo(bytes));
            Assert.That(first.Frame.Copy<RuntimeSnapshotFixture_GRC>(StoreRef(), 1).Count, Is.EqualTo(10));
        }

        [Test]
        public void RetirementInsideCanonicalCodecCannotPublishIntoRetiredCache()
        {
            var codec = new RuntimeCoherentCacheEncodeProbe(_registry.Get(typeof(RuntimeSnapshotFixture_GRC)));
            _registry = new RuntimePatchCodecRegistry(_registry.SchemaHash);
            _registry.Register(codec);
            var cache = Cache();
            var data = Describe(1, Value(10));
            codec.OnEncode = cache.Dispose;
            Assert.That(cache.TryStoreDecoded(data.Manifest, data.References, data.Values, out _), Is.EqualTo(RuntimeTemporalHistoryResult.StaleOwner));
            Assert.That(cache.IndexedCount, Is.Zero);
            Assert.That(cache.RetainedCount, Is.Zero);
            Assert.That(cache.Budget.RetainedBytes, Is.Zero);
            Assert.That(cache.Budget.ActiveReadLeases, Is.Zero);
        }

        [Test]
        public void ReentrantAdmissionCannotChangeTheInProgressCacheTransaction()
        {
            var codec = new RuntimeCoherentCacheEncodeProbe(_registry.Get(typeof(RuntimeSnapshotFixture_GRC)));
            _registry = new RuntimePatchCodecRegistry(_registry.SchemaHash);
            _registry.Register(codec);
            var cache = Cache();
            var first = Describe(1, Value(10));
            var second = Describe(2, Value(20));
            var reentrant = RuntimeTemporalHistoryResult.Success;
            codec.OnEncode = () => reentrant = cache.TryStoreDecoded(second.Manifest, second.References, second.Values, out _);
            Success(cache.TryStoreDecoded(first.Manifest, first.References, first.Values, out var lease));
            Own(lease);
            Assert.That(reentrant, Is.EqualTo(RuntimeTemporalHistoryResult.Busy));
            Assert.That(cache.IndexedCount, Is.EqualTo(1));
            Assert.That(lease.Frame.Manifest.Sample.Sequence, Is.EqualTo(1));
        }

        [Test]
        public void AdmissionByteFailurePreservesEveryExistingBaseAndReservation()
        {
            var budget = new RuntimeTemporalHistoryBudget(100_000, 16);
            var cache = Cache(budget);
            var first = Store(cache, 1, Value(10));
            var bytes = budget.RetainedBytes;
            var huge = Value(20);
            huge.Numbers = new List<int>(new int[50_000]);
            var next = Describe(2, huge);
            Assert.That(cache.TryStoreDecoded(next.Manifest, next.References, next.Values, out _), Is.EqualTo(RuntimeTemporalHistoryResult.BudgetExceeded));
            Assert.That(budget.RetainedBytes, Is.EqualTo(bytes));
            Assert.That(cache.IndexedCount, Is.EqualTo(1));
            Assert.That(first.Frame.Copy<RuntimeSnapshotFixture_GRC>(StoreRef(), 1).Count, Is.EqualTo(10));
        }

        [Test]
        public void SourceCaptureUsesOneCompletedMultistoreBoundaryAndSurvivesHistoryDisposal()
        {
            var firstStore = _session.Session.Stores.GetOrAddRuntimeStore("coherent-first");
            var secondStore = _session.Session.Stores.GetOrAddRuntimeStore("coherent-second");
            var first = CreateObject(firstStore, 10);
            var second = CreateObject(secondStore, 20);
            var history = History(firstStore, secondStore);
            Enrol(history, firstStore, first);
            Enrol(history, secondStore, second);
            Success(history.CaptureCompleted(9, out var capture));
            ((RuntimeSnapshotFixture_GRC)first.GetById(_type)).Count = 99;
            ((RuntimeSnapshotFixture_GRC)second.GetById(_type)).Count = 99;
            var cache = Cache();
            Success(cache.TryCaptureCompleted(history, capture, new RuntimeCoherentSampleIdentity(_stream, 1), new RuntimeCoherentSampleBoundary(7, 1, 1, 9), new RuntimeCoherentSampleBase(RuntimeCoherentSampleEncoding.Absolute), Array.Empty<RuntimeCoherentDependency>(), HASH, out var lease));
            Own(lease);
            history.Dispose();
            Assert.That(lease.Frame.Copy<RuntimeSnapshotFixture_GRC>(new NetStoreRef(firstStore.Id, firstStore.StoreGeneration), first.InstanceId).Count, Is.EqualTo(10));
            Assert.That(lease.Frame.Copy<RuntimeSnapshotFixture_GRC>(new NetStoreRef(secondStore.Id, secondStore.StoreGeneration), second.InstanceId).Count, Is.EqualTo(20));
            Assert.That(lease.Frame.Manifest.Stores.Count, Is.EqualTo(2));
            Assert.That(lease.Frame.Manifest.Boundary.CompletedTick, Is.EqualTo(9));
        }

        [Test]
        public void CompletedCaptureCanonicalizesEachSelectedValueOnlyOnce()
        {
            var codec = InstallEncodeProbe();
            var store = _session.Session.Stores.GetOrAddRuntimeStore("coherent-single-pass");
            var first = CreateObject(store, 10);
            var second = CreateObject(store, 20);
            var history = History(store);
            Enrol(history, store, first);
            Enrol(history, store, second);
            Success(history.CaptureCompleted(9, out var capture));
            var cache = Cache();
            codec.EncodeCalls = 0;

            Success(cache.TryCaptureCompleted(history, capture, new RuntimeCoherentSampleIdentity(_stream, 1), new RuntimeCoherentSampleBoundary(7, 1, 1, 9), new RuntimeCoherentSampleBase(RuntimeCoherentSampleEncoding.Absolute), Array.Empty<RuntimeCoherentDependency>(), HASH, out var lease));
            Own(lease);

            Assert.That(codec.EncodeCalls, Is.EqualTo(2), "Each immutable selected value contributes to the canonical commitment once, including cache admission.");
            Assert.That(lease.Frame.Count, Is.EqualTo(2));
            Assert.That(lease.Frame.Copy<RuntimeSnapshotFixture_GRC>(new NetStoreRef(store.Id, store.StoreGeneration), first.InstanceId).Count, Is.EqualTo(10));
            Assert.That(lease.Frame.Copy<RuntimeSnapshotFixture_GRC>(new NetStoreRef(store.Id, store.StoreGeneration), second.InstanceId).Count, Is.EqualTo(20));
        }

        [Test]
        public void CompletedCaptureFreezesDependenciesBeforeCanonicalCodecCallbacks()
        {
            var codec = InstallEncodeProbe();
            var store = _session.Session.Stores.GetOrAddRuntimeStore("coherent-frozen-dependency");
            var live = CreateObject(store, 10);
            var history = History(store);
            Enrol(history, store, live);
            Success(history.CaptureCompleted(9, out var capture));
            var cache = Cache();
            var storeRef = new NetStoreRef(store.Id, store.StoreGeneration);
            var original = new RuntimeCoherentDependency(storeRef, live.InstanceId + 100, _type, 11, HASH, RuntimeCoherentDependencyStage.Decode);
            var replacement = new RuntimeCoherentDependency(storeRef, live.InstanceId + 200, _type, 12, HASH, RuntimeCoherentDependencyStage.Decode);
            var dependencies = new List<RuntimeCoherentDependency> { original };
            codec.OnEncode = () => dependencies[0] = replacement;

            Success(cache.TryCaptureCompleted(history, capture, new RuntimeCoherentSampleIdentity(_stream, 1), new RuntimeCoherentSampleBoundary(7, 1, 1, 9), new RuntimeCoherentSampleBase(RuntimeCoherentSampleEncoding.Absolute), dependencies, HASH, out var lease));
            Own(lease);

            Assert.That(dependencies[0].ObjectId, Is.EqualTo(replacement.ObjectId));
            Assert.That(lease.Frame.Manifest.Dependencies.Count, Is.EqualTo(1));
            Assert.That(lease.Frame.Manifest.Dependencies[0].ObjectId, Is.EqualTo(original.ObjectId));
            Assert.That(lease.Frame.Manifest.Dependencies[0].Version, Is.EqualTo(original.Version));
            Assert.That(lease.Frame.ReferenceMap.Allows(new NetObjectRef(storeRef, original.ObjectId)), Is.True);
            Assert.That(lease.Frame.ReferenceMap.Allows(new NetObjectRef(storeRef, replacement.ObjectId)), Is.False);
        }

        [Test]
        public void CompletedCaptureBlocksReentrantCaptureAndDecodedAdmission()
        {
            var codec = InstallEncodeProbe();
            var store = _session.Session.Stores.GetOrAddRuntimeStore("coherent-reentrant-capture");
            var live = CreateObject(store, 10);
            var history = History(store);
            Enrol(history, store, live);
            Success(history.CaptureCompleted(9, out var capture));
            var cache = Cache();
            var other = Describe(3, Value(30));
            var captureResult = RuntimeTemporalHistoryResult.Success;
            var admissionResult = RuntimeTemporalHistoryResult.Success;
            codec.OnEncode = () =>
            {
                codec.OnEncode = null;
                captureResult = cache.TryCaptureCompleted(history, capture, new RuntimeCoherentSampleIdentity(_stream, 2), new RuntimeCoherentSampleBoundary(7, 1, 1, 9), new RuntimeCoherentSampleBase(RuntimeCoherentSampleEncoding.Absolute), Array.Empty<RuntimeCoherentDependency>(), HASH, out var nestedCapture);
                nestedCapture?.Dispose();
                admissionResult = cache.TryStoreDecoded(other.Manifest, other.References, other.Values, out var nestedAdmission);
                nestedAdmission?.Dispose();
            };

            Success(cache.TryCaptureCompleted(history, capture, new RuntimeCoherentSampleIdentity(_stream, 1), new RuntimeCoherentSampleBoundary(7, 1, 1, 9), new RuntimeCoherentSampleBase(RuntimeCoherentSampleEncoding.Absolute), Array.Empty<RuntimeCoherentDependency>(), HASH, out var lease));
            Own(lease);

            Assert.That(captureResult, Is.EqualTo(RuntimeTemporalHistoryResult.Busy));
            Assert.That(admissionResult, Is.EqualTo(RuntimeTemporalHistoryResult.Busy));
            Assert.That(cache.IndexedCount, Is.EqualTo(1));
            Assert.That(cache.RetainedCount, Is.EqualTo(1));
            Assert.That(lease.Frame.Manifest.Sample.Sequence, Is.EqualTo(1));
        }

        [TestCase(true)]
        [TestCase(false)]
        public void CompletedCaptureCannotPublishAfterCodecRetiresItsHistoryOrCache(bool retireHistory)
        {
            var codec = InstallEncodeProbe();
            var store = _session.Session.Stores.GetOrAddRuntimeStore("coherent-retired-capture");
            var live = CreateObject(store, 10);
            var history = History(store);
            Enrol(history, store, live);
            Success(history.CaptureCompleted(9, out var capture));
            var cache = Cache();
            codec.OnEncode = () =>
            {
                if (retireHistory)
                    history.Dispose();
                else
                    cache.Dispose();
            };

            Assert.That(cache.TryCaptureCompleted(history, capture, new RuntimeCoherentSampleIdentity(_stream, 1), new RuntimeCoherentSampleBoundary(7, 1, 1, 9), new RuntimeCoherentSampleBase(RuntimeCoherentSampleEncoding.Absolute), Array.Empty<RuntimeCoherentDependency>(), HASH, out var lease), Is.EqualTo(RuntimeTemporalHistoryResult.StaleOwner));

            Assert.That(lease, Is.Null);
            Assert.That(cache.IndexedCount, Is.Zero);
            Assert.That(cache.RetainedCount, Is.Zero);
            Assert.That(cache.Budget.ActiveReadLeases, Is.Zero);
            Assert.That(cache.Budget.RetainedBytes, Is.EqualTo(retireHistory ? RuntimeCoherentSampleCache.OWNER_BYTES : 0));
        }

        [Test]
        public void CompletedCaptureCannotAdmitASequenceRetiredInsideCanonicalCodec()
        {
            var codec = InstallEncodeProbe();
            var store = _session.Session.Stores.GetOrAddRuntimeStore("coherent-retired-sequence");
            var live = CreateObject(store, 10);
            var history = History(store);
            Enrol(history, store, live);
            Success(history.CaptureCompleted(9, out var capture));
            var cache = Cache();
            codec.OnEncode = () => cache.RetireThrough(1);

            Assert.That(cache.TryCaptureCompleted(history, capture, new RuntimeCoherentSampleIdentity(_stream, 1), new RuntimeCoherentSampleBoundary(7, 1, 1, 9), new RuntimeCoherentSampleBase(RuntimeCoherentSampleEncoding.Absolute), Array.Empty<RuntimeCoherentDependency>(), HASH, out var lease), Is.EqualTo(RuntimeTemporalHistoryResult.HistoryUnavailable));

            Assert.That(lease, Is.Null);
            Assert.That(cache.IndexedCount, Is.Zero);
            Assert.That(cache.RetainedCount, Is.Zero);
            Assert.That(cache.Budget.ActiveReadLeases, Is.Zero);
            Assert.That(cache.Budget.RetainedBytes, Is.EqualTo(RuntimeCoherentSampleCache.OWNER_BYTES));
        }

        [Test]
        public void CompletedCaptureRechecksSourceAfterAdmissionEstimatorRetiresHistory()
        {
            var codec = InstallEncodeProbe();
            var store = _session.Session.Stores.GetOrAddRuntimeStore("coherent-estimate-retirement");
            var live = CreateObject(store, 10);
            var history = History(store);
            Enrol(history, store, live);
            Success(history.CaptureCompleted(9, out var capture));
            var cache = Cache();
            var retiredAfterHash = false;
            codec.OnEncode = () => codec.OnEstimate = () =>
            {
                retiredAfterHash = true;
                history.Dispose();
            };

            Assert.That(cache.TryCaptureCompleted(history, capture, new RuntimeCoherentSampleIdentity(_stream, 1), new RuntimeCoherentSampleBoundary(7, 1, 1, 9), new RuntimeCoherentSampleBase(RuntimeCoherentSampleEncoding.Absolute), Array.Empty<RuntimeCoherentDependency>(), HASH, out var lease), Is.EqualTo(RuntimeTemporalHistoryResult.StaleOwner));

            Assert.That(retiredAfterHash, Is.True);
            Assert.That(lease, Is.Null);
            Assert.That(cache.IndexedCount, Is.Zero);
            Assert.That(cache.RetainedCount, Is.Zero);
            Assert.That(cache.Budget.ActiveReadLeases, Is.Zero);
            Assert.That(cache.Budget.RetainedBytes, Is.EqualTo(RuntimeCoherentSampleCache.OWNER_BYTES));
        }

        [Test]
        public void IncompleteLifecycleCohortCannotPublishAComponentOnlyCapture()
        {
            var store = _session.Session.Stores.GetOrAddRuntimeStore("coherent-incomplete");
            var live = CreateObject(store, 10);
            var history = History(store);
            Success(history.TryEnrol<RuntimeSnapshotFixture_GRC>(store, live.InstanceId, out _));
            Success(history.CaptureCompleted(9, out var capture));
            var cache = Cache();
            Assert.That(cache.TryCaptureCompleted(history, capture, new RuntimeCoherentSampleIdentity(_stream, 1), new RuntimeCoherentSampleBoundary(7, 1, 1, 9), new RuntimeCoherentSampleBase(RuntimeCoherentSampleEncoding.Absolute), Array.Empty<RuntimeCoherentDependency>(), HASH, out _), Is.EqualTo(RuntimeTemporalHistoryResult.IncompleteState));
            Assert.That(cache.IndexedCount, Is.Zero);
        }

        [Test]
        public void DifferentHistoryAndTickCannotAttestTheSourceBoundary()
        {
            var firstStore = _session.Session.Stores.GetOrAddRuntimeStore("coherent-source");
            var otherStore = _session.Session.Stores.GetOrAddRuntimeStore("coherent-other");
            var history = History(firstStore);
            var other = History(otherStore);
            Success(history.CaptureCompleted(9, out var capture));
            var cache = Cache();
            var sample = new RuntimeCoherentSampleIdentity(_stream, 1);
            var absolute = new RuntimeCoherentSampleBase(RuntimeCoherentSampleEncoding.Absolute);
            Assert.That(cache.TryCaptureCompleted(other, capture, sample, new RuntimeCoherentSampleBoundary(7, 1, 1, 9), absolute, Array.Empty<RuntimeCoherentDependency>(), HASH, out _), Is.EqualTo(RuntimeTemporalHistoryResult.StaleOperation));
            Assert.That(cache.TryCaptureCompleted(history, capture, sample, new RuntimeCoherentSampleBoundary(7, 1, 1, 10), absolute, Array.Empty<RuntimeCoherentDependency>(), HASH, out _), Is.EqualTo(RuntimeTemporalHistoryResult.StaleOperation));
            Assert.That(cache.IndexedCount, Is.Zero);
        }

        [Test]
        public void ClientRealmCaptureCannotBecomeAuthoritative()
        {
            var store = _session.Session.Stores.GetOrAddRuntimeStore("coherent-client", realm: StoreRealm.Client);
            var history = History(store);
            Success(history.CaptureCompleted(9, out var capture));
            var cache = Cache();
            Assert.That(cache.TryCaptureCompleted(history, capture, new RuntimeCoherentSampleIdentity(_stream, 1), new RuntimeCoherentSampleBoundary(7, 1, 1, 9), new RuntimeCoherentSampleBase(RuntimeCoherentSampleEncoding.Absolute), Array.Empty<RuntimeCoherentDependency>(), HASH, out _), Is.EqualTo(RuntimeTemporalHistoryResult.StaleBinding));
            Assert.That(cache.IndexedCount, Is.Zero);
        }

        [Test]
        public void WrongGenerationMapCannotAdmitValuesOrConsumePins()
        {
            var cache = Cache();
            var data = Describe(1, Value(10));
            var otherStore = new NetStoreRef("canonical-store", 2);
            var wrong = new RuntimeCoherentSampleReferenceMap(new[] { new RuntimeCoherentStoreEpoch(otherStore, 5) }, Array.Empty<RuntimeCoherentObjectPresence>(), Array.Empty<RuntimeCoherentDependency>());
            var retained = cache.Budget.RetainedBytes;
            Assert.Throws<ArgumentException>(() => cache.TryStoreDecoded(data.Manifest, wrong, data.Values, out _));
            Assert.That(cache.Budget.RetainedBytes, Is.EqualTo(retained));
            Assert.That(cache.Budget.ActiveReadLeases, Is.Zero);
            Assert.That(cache.IndexedCount, Is.Zero);
        }

        [Test]
        public void SelectedProfileRequiresExplicitAbsentSlotsForEveryObject()
        {
            var secondType = _registry.Get(typeof(RuntimeSnapshotReadonlyFixture_GRC)).ComponentTypeId;
            _profile = new RuntimeCoherentSampleProfile("test/canonical-cache", 1, _registry.SchemaHash, "cms/canonical", 1, HASH, _type, secondType);
            var cache = Cache();
            var incomplete = Describe(1, Value(10));
            Assert.That(cache.TryStoreDecoded(incomplete.Manifest, incomplete.References, incomplete.Values, out _), Is.EqualTo(RuntimeTemporalHistoryResult.IncompleteState));
            Assert.That(cache.IndexedCount, Is.Zero);
            Assert.That(cache.Budget.ActiveReadLeases, Is.Zero);
        }

        [Test]
        public void DifferentStreamCannotBorrowOrInstallAnOldSessionsFrame()
        {
            var cache = Cache();
            var data = Describe(1, Value(10));
            _stream = new RuntimeCoherentStreamIdentity(99, 2, 3, 4);
            var other = Cache();
            Assert.That(other.TryStoreDecoded(data.Manifest, data.References, data.Values, out _), Is.EqualTo(RuntimeTemporalHistoryResult.StaleBinding));
            Assert.That(other.TryRead(data.Manifest.Sample, data.Manifest.ManifestHash, out _), Is.EqualTo(RuntimeTemporalHistoryResult.StaleBinding));
            Assert.That(cache.IndexedCount, Is.Zero);
            Assert.That(other.IndexedCount, Is.Zero);
        }

        private RuntimeCoherentCacheEncodeProbe InstallEncodeProbe()
        {
            var codec = new RuntimeCoherentCacheEncodeProbe(_registry.Get(typeof(RuntimeSnapshotFixture_GRC)));
            _registry = new RuntimePatchCodecRegistry(_registry.SchemaHash);
            _registry.Register(codec);
            return codec;
        }

        private RuntimeCoherentSampleCache Cache(RuntimeTemporalHistoryBudget budget = null, int indexed = 2, int retained = 4)
        {
            var cache = new RuntimeCoherentSampleCache(_registry, _profile, _stream, budget ?? new RuntimeTemporalHistoryBudget(10_000_000, 64), indexed, retained);
            Own(cache);
            return cache;
        }

        private RuntimeCoherentSampleLease Store(RuntimeCoherentSampleCache cache, ulong sequence, RuntimeSnapshotFixture_GRC value)
        {
            var data = Describe(sequence, value);
            Success(cache.TryStoreDecoded(data.Manifest, data.References, data.Values, out var lease));
            Own(lease);
            return lease;
        }

        private (RuntimeCoherentSampleManifest Manifest, RuntimeCoherentSampleReferenceMap References, RuntimeCoherentSampleValue[] Values) Describe(ulong sequence, RuntimeSnapshotFixture_GRC value)
        {
            var store = StoreRef();
            var objects = new[] { new RuntimeCoherentObjectPresence(store, 1, 1, RuntimeCoherentPresence.Present) };
            var presence = new RuntimeCoherentComponentPresence(store, 1, _type, value == null ? 0ul : 1ul, value == null ? RuntimeCoherentPresence.Absent : RuntimeCoherentPresence.Present);
            var values = new[] { new RuntimeCoherentSampleValue(presence, value == null ? null : new RuntimeComponentValueSnapshot(_registry, value)) };
            var references = new RuntimeCoherentSampleReferenceMap(new[] { new RuntimeCoherentStoreEpoch(store, 5) }, objects, Array.Empty<RuntimeCoherentDependency>());
            var hash = RuntimeCoherentSampleStateCanonical.CalculateHash(_registry, references.Context, objects, values);
            var manifest = new RuntimeCoherentSampleManifest(new RuntimeCoherentSampleIdentity(_stream, sequence), new RuntimeCoherentSampleBoundary(7, 1, 1, sequence), new RuntimeCoherentSampleBase(RuntimeCoherentSampleEncoding.Absolute), _profile, hash, HASH, new[] { new RuntimeCoherentStoreDependency(store, sequence) }, objects, new[] { presence }, Array.Empty<RuntimeCoherentDependency>());
            return (manifest, references, values);
        }

        private RuntimeTemporalHistory History(params RuntimeStore[] stores)
        {
            var selections = new RuntimeTemporalStoreSelection[stores.Length];
            for (var i = 0; i < stores.Length; i++)
            {
                selections[i] = new RuntimeTemporalStoreSelection(stores[i], typeof(RuntimeSnapshotFixture_GRC));
            }
            var history = new RuntimeTemporalHistory(_registry, new RuntimeTemporalHistoryBudget(10_000_000, 64), 4, 32, selections);
            Own(history);
            return history;
        }

        private GameRuntimeObject CreateObject(RuntimeStore store, int count)
        {
            var live = store.Create();
            live.AddOrReplaceById(_type, Value(count));
            store.SetDirty(live.InstanceId, _type);
            store.FlushToQuiescence();
            return live;
        }

        private void Enrol(RuntimeTemporalHistory history, RuntimeStore store, GameRuntimeObject live)
        {
            Success(history.TryEnrol<RuntimeSnapshotFixture_GRC>(store, live.InstanceId, out _));
            Success(history.TryBindLifecycle(store, live.InstanceId, new RuntimeTemporalStructureOwnerProbe(), out _));
        }

        private static RuntimeSnapshotFixture_GRC Value(int count) => new() { Count = count, Numbers = new List<int> { 3, 4 }, Indices = new[] { 5, 6 }, Nested = new RuntimeSnapshotNestedValue { Value = 7, Entries = new List<int> { 8 } } };
        private static NetStoreRef StoreRef() => new("canonical-store", 1);
        private static void Success(RuntimeTemporalHistoryResult result) => Assert.That(result, Is.EqualTo(RuntimeTemporalHistoryResult.Success));
        private void Own(IDisposable value) => _owned.Add(value);
    }

    public class RuntimeCoherentCacheEncodeProbe : RuntimeComponentPatchCodec<RuntimeSnapshotFixture_GRC>
    {
        private readonly RuntimeComponentPatchCodec _generated;
        public Action OnEncode;
        public Action OnEstimate;
        public int EncodeCalls;
        public override uint FieldCount => _generated.FieldCount;
        public override bool SupportsPreparedSchemaRestore => true;
        public override bool SupportsSchemaValueEstimate => true;

        public RuntimeCoherentCacheEncodeProbe(RuntimeComponentPatchCodec generated) : base(generated.ComponentTypeId) => _generated = generated;
        protected override RuntimeSnapshotFixture_GRC CloneTyped(RuntimeSnapshotFixture_GRC value) => (RuntimeSnapshotFixture_GRC)_generated.CloneOwnedSchemaValues(value);
        protected override long EstimateSchemaValueBytesTyped(RuntimeSnapshotFixture_GRC value)
        {
            var estimate = _generated.EstimateSchemaValueBytes(value);
            OnEstimate?.Invoke();
            return estimate;
        }
        protected override void WriteCanonicalTyped(CanonicalPatchBinaryWriter writer, RuntimeSnapshotFixture_GRC value, RuntimePatchCodecContext context)
        {
            EncodeCalls++;
            writer.WriteRawBytes(_generated.EncodeCanonical(value, context));
            OnEncode?.Invoke();
        }
        protected override RuntimeSnapshotFixture_GRC ReadCanonicalTyped(CanonicalPatchBinaryReader reader, RuntimePatchCodecContext context) => throw new NotSupportedException();
        protected override void CollectFieldPatchesTyped(RuntimeSnapshotFixture_GRC baseline, RuntimeSnapshotFixture_GRC current, List<FieldPatch> fields, RuntimePatchCodecContext context) => throw new NotSupportedException();
        protected override void ApplyFieldPatchTyped(RuntimeSnapshotFixture_GRC target, FieldPatch fieldPatch, RuntimePatchCodecContext context) => throw new NotSupportedException();
        protected override void InstallPreparedSchemaValuesTyped(RuntimeSnapshotFixture_GRC target, RuntimeSnapshotFixture_GRC prepared) => _generated.InstallPreparedSchemaValues(target, prepared);
    }
}
