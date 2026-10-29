using System;
using DingoGameObjectsCMS.Mirror.Protocol;
using DingoGameObjectsCMS.RuntimeObjects;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;
using NUnit.Framework;
using Unity.Collections;

namespace DingoGameObjectsCMS.Tests.Editor
{
    public class RuntimeCoherentSampleReferenceMapTests
    {
        [Test]
        public void HistoricalReferenceRoundTripsWithoutLiveStoresAndTranslatesOnlyLocalEpoch()
        {
            var first = Map(7);
            var second = Map(21);
            var old = Instance(1, 7);
            var current = Instance(1, 21);
            using var writer = new CanonicalPatchBinaryWriter();
            first.Context.WriteRuntimeInstance(writer, old);
            var reader = new CanonicalPatchBinaryReader(writer.ToArray());
            Assert.That(second.Context.ReadRuntimeInstance(reader), Is.EqualTo(current));
            reader.RequireEnd();
            using var rewritten = new CanonicalPatchBinaryWriter();
            second.Context.WriteRuntimeInstance(rewritten, current);
            CollectionAssert.AreEqual(writer.ToArray(), rewritten.ToArray());
            Assert.Throws<InvalidOperationException>(() => first.Encode(current));
            Assert.That(first.TryEncode(old, out var reference), Is.True);
            Assert.That(reference.Store, Is.EqualTo(Store()));
        }

        [Test]
        public void ScopeCannotEncodeAbsentOrUndeclaredObjectsOrAnotherStoreGeneration()
        {
            var map = Map(7);
            Assert.That(map.TryEncode(Instance(2, 7), out _), Is.False);
            Assert.Throws<InvalidOperationException>(() => map.Decode(new NetObjectRef(Store(), 2)));
            Assert.Throws<InvalidOperationException>(() => map.Decode(new NetObjectRef(Store(2), 1)));
            Assert.Throws<ArgumentException>(() => map.ValidateStores(new[] { new RuntimeCoherentStoreDependency(Store(2), 0) }));
            var narrowed = map.WithScope(Array.Empty<RuntimeCoherentObjectPresence>(), Array.Empty<RuntimeCoherentDependency>());
            Assert.That(narrowed.Allows(new NetObjectRef(Store(), 1)), Is.False);
            Assert.That(map.Allows(new NetObjectRef(Store(), 1)), Is.True);
        }

        [Test]
        public void DecodeDependenciesAllowReferencesButApplyOnlyDependenciesDoNot()
        {
            var decode = new RuntimeCoherentDependency(Store(), 2, 1, 10, new string('a', 64), RuntimeCoherentDependencyStage.Decode);
            var apply = new RuntimeCoherentDependency(Store(), 3, 1, 10, new string('b', 64), RuntimeCoherentDependencyStage.Apply);
            var map = new RuntimeCoherentSampleReferenceMap(new[] { new RuntimeCoherentStoreEpoch(Store(), 7) }, Array.Empty<RuntimeCoherentObjectPresence>(), new[] { decode, apply });
            Assert.That(map.Decode(new NetObjectRef(Store(), 2)), Is.EqualTo(Instance(2, 7)));
            Assert.That(map.TryEncode(Instance(3, 7), out _), Is.False);
            Assert.Throws<InvalidOperationException>(() => map.Decode(new NetObjectRef(Store(), 3)));
        }

        [Test]
        public void ComparisonAcceptsOldAndNewEpochsAndPresenceButFinalMapIsStrict()
        {
            var previous = Map(7);
            var nextObjects = new[] { new RuntimeCoherentObjectPresence(Store(), 2, 2, RuntimeCoherentPresence.Present) };
            var current = new RuntimeCoherentSampleReferenceMap(new[] { new RuntimeCoherentStoreEpoch(Store(), 21) }, nextObjects, Array.Empty<RuntimeCoherentDependency>());
            var comparison = RuntimeCoherentSampleReferenceMap.CreateComparisonContext(previous, current);
            var old = Instance(1, 7);
            var alias = Instance(1, 21);
            Assert.That(comparison.RuntimeInstancesEqual(old, alias), Is.True);
            using var writer = new CanonicalPatchBinaryWriter();
            comparison.WriteRuntimeInstance(writer, old);
            Assert.That(comparison.ReadRuntimeInstance(new CanonicalPatchBinaryReader(writer.ToArray())), Is.EqualTo(alias));
            Assert.Throws<InvalidOperationException>(() => current.Encode(alias));
            Assert.Throws<ArgumentException>(() => RuntimeCoherentSampleReferenceMap.CreateComparisonContext(previous, Map(21, 2)));
        }

        [Test]
        public void DefaultReferenceHasCanonicalNullEncodingAndNeverInventsAnObjectZeroReference()
        {
            var map = Map(7);
            using var writer = new CanonicalPatchBinaryWriter();
            map.Context.WriteRuntimeInstance(writer, default);
            Assert.That(map.Context.ReadRuntimeInstance(new CanonicalPatchBinaryReader(writer.ToArray())), Is.EqualTo(default(RuntimeInstance)));
            Assert.That(map.TryEncode(Instance(0, 7), out _), Is.False);
        }

        private static RuntimeCoherentSampleReferenceMap Map(uint epoch, uint generation = 1) => new(new[] { new RuntimeCoherentStoreEpoch(Store(generation), epoch) }, new[] { new RuntimeCoherentObjectPresence(Store(generation), 1, 1, RuntimeCoherentPresence.Present), new RuntimeCoherentObjectPresence(Store(generation), 2, 2, RuntimeCoherentPresence.Absent) }, Array.Empty<RuntimeCoherentDependency>());
        private static NetStoreRef Store(uint generation = 1) => new(new FixedString32Bytes("historical"), generation);
        private static RuntimeInstance Instance(long id, uint epoch) => new() { StoreId = Store().StoreId, Id = id, Epoch = epoch };
    }
}
