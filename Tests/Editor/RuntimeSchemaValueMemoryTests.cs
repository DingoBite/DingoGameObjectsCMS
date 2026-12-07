using System;
using System.Collections;
using System.Collections.Generic;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;
using NUnit.Framework;
using UnityEngine.TestTools;

namespace DingoGameObjectsCMS.Tests.Editor
{
    public class RuntimeSchemaValueMemoryTests
    {
        private readonly RuntimeComponentValueSnapshotTests _generated = new();
        private RuntimePatchCodecRegistry _registry;
        private RuntimeComponentPatchCodec _codec;

        [UnityOneTimeSetUp]
        public IEnumerator CompileGeneratedCodecs() => _generated.CompileGeneratedCodecs();

        [SetUp]
        public void PrepareGeneratedCodec()
        {
            _registry = _generated.GetGeneratedRegistry();
            _codec = _registry.Get(typeof(RuntimeSnapshotFixture_GRC));
        }

        [OneTimeTearDown]
        public void ReleaseCompilerFiles() => _generated.ReleaseCompilerFiles();

        [Test]
        public void GeneratedEstimateAccountsOwnedArraysListsAndNestedLists()
        {
            var value = new RuntimeSnapshotFixture_GRC();
            var absent = _codec.EstimateSchemaValueBytes(value);
            value.Indices = Array.Empty<int>();
            var emptyArray = _codec.EstimateSchemaValueBytes(value);
            value.Indices = new int[32];
            var populatedArray = _codec.EstimateSchemaValueBytes(value);
            value.Numbers = new List<int> { 1 };
            var smallList = _codec.EstimateSchemaValueBytes(value);
            value.Numbers = new List<int>(new int[32]);
            var populatedList = _codec.EstimateSchemaValueBytes(value);
            value.Nested.Entries = new List<int>(new int[32]);
            var nestedList = _codec.EstimateSchemaValueBytes(value);

            Assert.That(_codec.SupportsSchemaValueEstimate, Is.True);
            Assert.That(absent, Is.GreaterThan(0));
            Assert.That(emptyArray, Is.GreaterThan(absent));
            Assert.That(populatedArray, Is.GreaterThan(emptyArray));
            Assert.That(smallList, Is.GreaterThan(populatedArray));
            Assert.That(populatedList, Is.GreaterThan(smallList));
            Assert.That(nestedList, Is.GreaterThan(populatedList));
        }

        [Test]
        public void GeneratedEstimateAccountsPatchPayloadsAndReferencedStrings()
        {
            var value = new RuntimeSnapshotFixture_GRC();
            var absent = _codec.EstimateSchemaValueBytes(value);
            value.Patch = new RuntimeObjectPatch("a");
            var emptyPatch = _codec.EstimateSchemaValueBytes(value);
            value.Patch.Components.Add(new ComponentPatch(3, ComponentPatchKind.Add, new byte[32]));
            var payload = _codec.EstimateSchemaValueBytes(value);
            value.Patch.SchemaHash = new string('h', 128);
            var longerHash = _codec.EstimateSchemaValueBytes(value);
            var fields = new ComponentPatch(4, ComponentPatchKind.Fields);
            fields.Fields.Add(new FieldPatch(1, FieldPatchKind.Set, new byte[64]));
            value.Patch.Components.Add(fields);
            var nestedPayload = _codec.EstimateSchemaValueBytes(value);

            Assert.That(emptyPatch, Is.GreaterThan(absent));
            Assert.That(payload, Is.GreaterThan(emptyPatch));
            Assert.That(longerHash, Is.GreaterThan(payload));
            Assert.That(nestedPayload, Is.GreaterThan(longerHash));
            Assert.That(RuntimeSchemaValueMemory.RuntimeObjectPatchBytes(null), Is.Zero);
            Assert.That(RuntimeSchemaValueMemory.StringBytes(null), Is.Zero);
        }

        [Test]
        public void GeneratedArrayStrideIncludesExcludedInlineFieldsWithoutFollowingRuntimeGraphs()
        {
            var value = new RuntimeSnapshotFixture_GRC { Rows = Array.Empty<RuntimeSnapshotNestedValue>() };
            var empty = _codec.EstimateSchemaValueBytes(value);
            value.Rows = new RuntimeSnapshotNestedValue[1024];
            var populated = _codec.EstimateSchemaValueBytes(value);
            var runtimeGraph = new byte[1024 * 1024];
            value.Callback = () => GC.KeepAlive(runtimeGraph);
            for (var index = 0; index < value.Rows.Length; index++)
            {
                value.Rows[index].RuntimeCache = int.MaxValue;
            }

            Assert.That(populated - empty, Is.GreaterThanOrEqualTo(1024 * 24L));
            Assert.That(_codec.EstimateSchemaValueBytes(value), Is.EqualTo(populated));
            var snapshot = new RuntimeComponentValueSnapshot(_registry, value);
            Assert.That(snapshot.EstimatedBytes, Is.EqualTo(populated));
            var copy = snapshot.Copy<RuntimeSnapshotFixture_GRC>();
            Assert.That(copy.Rows.Length, Is.EqualTo(value.Rows.Length));
            Assert.That(copy.Rows[0].RuntimeCache, Is.Zero);
            Assert.That(copy.Callback, Is.Null);
        }

        [Test]
        public void RuntimeOnlyValuesAndCollectionCapacityDoNotChangeCloneAccounting()
        {
            var value = new RuntimeSnapshotFixture_GRC { Numbers = new List<int> { 3, 5 }, Indices = new[] { 7, 11 } };
            var expected = _codec.EstimateSchemaValueBytes(value);
            value.RuntimeStamp = 17;
            value.LifecycleCalls = 19;
            value.Callback = () => { };
            value.Nested.RuntimeCache = 23;
            value.Numbers.Capacity = 1024;
            value.Indices[0] = 29;
            value.Count = int.MaxValue;

            Assert.That(_codec.EstimateSchemaValueBytes(value), Is.EqualTo(expected));
        }

        [Test]
        public void SnapshotAccountsItsOwnedPatchAndKeepsEstimateIndependentOfMutableGraphs()
        {
            var patch = new RuntimeObjectPatch("authoring", RuntimeObjectPatchRepresentation.AuthoringCanonicalJson);
            var component = new ComponentPatch(3, ComponentPatchKind.Fields);
            component.Fields.Add(FieldPatch.Authoring(5, FieldPatchKind.Set, " { \"z\" : 1, \"a\" : [true, null] } " + new string(' ', 128)));
            patch.Components.Add(component);
            var value = new RuntimeSnapshotFixture_GRC { Patch = patch };
            var snapshot = new RuntimeComponentValueSnapshot(_registry, value);
            var copy = snapshot.Copy<RuntimeSnapshotFixture_GRC>();
            var ownedBytes = snapshot.EstimatedBytes;

            Assert.That(ownedBytes, Is.EqualTo(_codec.EstimateSchemaValueBytes(copy)));
            copy.Patch.Components[0].Fields[0].CanonicalJson = "\"" + new string('x', 512) + "\"";
            Assert.That(_codec.EstimateSchemaValueBytes(copy), Is.GreaterThan(ownedBytes));
            value.Patch.SchemaHash = new string('y', 1024);
            Assert.That(snapshot.EstimatedBytes, Is.EqualTo(ownedBytes));
        }

        [Test]
        public void ReadonlySchemaSupportsReadOnlyEstimateWithoutAdvertisingRestore()
        {
            var codec = _registry.Get(typeof(RuntimeSnapshotReadonlyFixture_GRC));
            var value = new RuntimeSnapshotReadonlyFixture_GRC { Value = new RuntimeSnapshotReadonlyValue(31) };

            Assert.That(codec.SupportsSchemaValueEstimate, Is.True);
            Assert.That(codec.SupportsPreparedSchemaRestore, Is.False);
            Assert.That(codec.EstimateSchemaValueBytes(value), Is.GreaterThanOrEqualTo(RuntimeSchemaValueMemory.OBJECT_BYTES));
        }

        [Test]
        public void EstimateRejectsNullWrongConcreteTypeAndUnsupportedHandwrittenCodec()
        {
            Assert.Throws<ArgumentNullException>(() => _codec.EstimateSchemaValueBytes(null));
            Assert.Throws<InvalidOperationException>(() => _codec.EstimateSchemaValueBytes(new RuntimeSnapshotDerivedFixture_GRC()));
            var unsupported = new RuntimePatchArrayObservationCodec();
            Assert.That(unsupported.SupportsSchemaValueEstimate, Is.False);
            Assert.Throws<NotSupportedException>(() => unsupported.EstimateSchemaValueBytes(new RuntimePatchArrayFixture_GRC()));
        }

        [Test]
        public void DeclaredMemoryChargesRejectNegativeBoundsAndCheckedOverflow()
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => RuntimeSchemaValueMemory.Align(-1));
            Assert.Throws<ArgumentOutOfRangeException>(() => RuntimeSchemaValueMemory.ArrayBytes(-1, 1));
            Assert.Throws<ArgumentOutOfRangeException>(() => RuntimeSchemaValueMemory.ArrayBytes(1, 0));
            Assert.Throws<ArgumentOutOfRangeException>(() => RuntimeSchemaValueMemory.ListBytes(-1, 1));
            Assert.Throws<ArgumentOutOfRangeException>(() => RuntimeSchemaValueMemory.ListBytes(0, 0));
            Assert.Throws<OverflowException>(() => RuntimeSchemaValueMemory.Align(long.MaxValue));
            Assert.Throws<OverflowException>(() => RuntimeSchemaValueMemory.ArrayBytes(long.MaxValue, 8));
            Assert.Throws<OverflowException>(() => RuntimeSchemaValueMemory.ListBytes(int.MaxValue, long.MaxValue));
        }
    }
}
