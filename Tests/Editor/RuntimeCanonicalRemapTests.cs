using System;
using System.Collections;
using System.Collections.Generic;
using System.Text;
using DingoGameObjectsCMS.Protocol;
using DingoGameObjectsCMS.RuntimeObjects;
using DingoGameObjectsCMS.RuntimeObjects.Objects;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;
using DingoGameObjectsCMS.Tests.Editor.Generated;
using NUnit.Framework;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Scripting;
using UnityEngine.Scripting.APIUpdating;
using UnityEngine.TestTools;

namespace DingoGameObjectsCMS.Tests.Editor
{
    public enum RuntimeCanonicalRemapMode : ulong { Maximum = ulong.MaxValue }

    [Serializable, Preserve]
    public struct RuntimeCanonicalRemapNested
    {
        public double Weight;
        public string Name;
        public List<RuntimeInstance> Targets;
        [NonSerialized] public int RuntimeCache;
    }

    [Serializable, Preserve]
    [MovedFrom(true, sourceAssembly: "Assembly-CSharp-Editor")]
    public class RuntimeCanonicalRemapFixture_GRC : GameRuntimeComponent
    {
        public bool Flag;
        public byte Byte;
        public sbyte SignedByte;
        public short Short;
        public ushort UnsignedShort;
        public int Integer;
        public uint UnsignedInteger;
        public long Long;
        public ulong UnsignedLong;
        public RuntimeCanonicalRemapMode Mode;
        public float Single;
        public double Double;
        public string Text;
        public int2 Grid;
        public float2 Motion;
        public Vector2Int Cell;
        public Hash128 Hash;
        public RuntimeInstance Target;
        public RuntimeCanonicalRemapNested Nested;
        public RuntimeCanonicalRemapNested[] Rows;
        public List<RuntimeCanonicalRemapNested> Entries;
        public List<Vector2Int> Cells;
        public float[] Samples;
        public RuntimeObjectPatch Patch;
        [NonSerialized] public Action Binding;
    }

    public class RuntimeCanonicalRemapTests
    {
        private readonly RuntimeComponentValueSnapshotTests _generated = new();
        private RuntimePatchCodecRegistry _registry;
        private RuntimeComponentPatchCodec _codec;
        private RuntimeNetworkPatchCodecContext _original;
        private RuntimeNetworkPatchCodecContext _target;

        [UnityOneTimeSetUp]
        public IEnumerator CompileGeneratedCodecs() => _generated.CompileGeneratedCodecs();

        [SetUp]
        public void SetUp()
        {
            _registry = _generated.GetGeneratedRegistry();
            _codec = _registry.Get(typeof(RuntimeCanonicalRemapFixture_GRC));
            _original = NetworkContext(1);
            _target = NetworkContext(9);
        }

        [OneTimeTearDown]
        public void ReleaseCompilerFiles() => _generated.ReleaseCompilerFiles();

        [Test]
        public void GeneratedOwnedRemapMatchesCanonicalRoundTripForAllSupportedValues()
        {
            var snapshot = new RuntimeComponentValueSnapshot(_registry, Value());
            var owned = snapshot.Copy<RuntimeCanonicalRemapFixture_GRC>();
            var samples = owned.Samples;
            var entries = owned.Entries;
            var nestedTargets = owned.Nested.Targets;
            var expected = (RuntimeCanonicalRemapFixture_GRC)_codec.DecodeCanonical(_codec.EncodeCanonical(snapshot.Copy(), _original), _target);

            var actual = (RuntimeCanonicalRemapFixture_GRC)_codec.RemapCanonicalOwnedValues(owned, _original, _target);

            Assert.That(actual, Is.SameAs(owned));
            Assert.That(actual.Samples, Is.SameAs(samples));
            Assert.That(actual.Entries, Is.SameAs(entries));
            Assert.That(actual.Nested.Targets, Is.SameAs(nestedTargets));
            Assert.That(_codec.EncodeCanonical(actual, _target), Is.EqualTo(_codec.EncodeCanonical(expected, _target)));
            Assert.That(BitConverter.SingleToInt32Bits(actual.Single), Is.Zero);
            Assert.That(BitConverter.DoubleToInt64Bits(actual.Double), Is.EqualTo(unchecked((long)0x7ff8000000000000)));
            Assert.That(BitConverter.SingleToInt32Bits(actual.Motion.x), Is.EqualTo(unchecked((int)0x7fc00000)));
            Assert.That(BitConverter.SingleToInt32Bits(actual.Motion.y), Is.Zero);
            Assert.That(actual.Target.Epoch, Is.EqualTo(9));
            Assert.That(actual.Nested.Targets[0].Epoch, Is.EqualTo(9));
            Assert.That(actual.Nested.Targets[1], Is.EqualTo(default(RuntimeInstance)));
            Assert.That(actual.Rows[0].Targets[0].Epoch, Is.EqualTo(9));
            Assert.That(actual.Entries[0].Targets[0].Epoch, Is.EqualTo(9));
            Assert.That(actual.Binding, Is.Null);
            Assert.That(actual.Nested.RuntimeCache, Is.Zero);
            Assert.That(snapshot.Copy<RuntimeCanonicalRemapFixture_GRC>().Target.Epoch, Is.EqualTo(1));
            Assert.That(BitConverter.SingleToInt32Bits(snapshot.Copy<RuntimeCanonicalRemapFixture_GRC>().Single), Is.EqualTo(unchecked((int)0x80000000)));
        }

        [Test]
        public void NullAndEmptyCollectionsRetainTheirDistinctCanonicalMeaning()
        {
            var value = new RuntimeCanonicalRemapFixture_GRC { Samples = Array.Empty<float>(), Entries = new List<RuntimeCanonicalRemapNested>(), Text = string.Empty };
            var expected = _codec.DecodeCanonical(_codec.EncodeCanonical(value, _original), _target);
            var actual = (RuntimeCanonicalRemapFixture_GRC)_codec.RemapCanonicalOwnedValues(_codec.Clone(value), _original, _target);
            Assert.That(actual.Samples, Is.Empty);
            Assert.That(actual.Entries, Is.Empty);
            Assert.That(actual.Rows, Is.Null);
            Assert.That(actual.Cells, Is.Null);
            Assert.That(actual.Patch, Is.Null);
            Assert.That(_codec.EncodeCanonical(actual, _target), Is.EqualTo(_codec.EncodeCanonical(expected, _target)));
        }

        [Test]
        public void ReadonlyStructMemberUsesItsGeneratedReconstructionWithoutBinaryFallback()
        {
            var codec = _registry.Get(typeof(RuntimeSnapshotReadonlyFixture_GRC));
            var owned = new RuntimeSnapshotReadonlyFixture_GRC { Value = new RuntimeSnapshotReadonlyValue(79) };
            var expected = codec.DecodeCanonical(codec.EncodeCanonical(owned, _original), _target);
            var actual = codec.RemapCanonicalOwnedValues(owned, _original, _target);
            Assert.That(actual, Is.SameAs(owned));
            Assert.That(codec.EncodeCanonical(actual, _target), Is.EqualTo(codec.EncodeCanonical(expected, _target)));
        }

        [Test]
        public void GeneratedRemapPreservesStrictUtf8AndCollectionSizeValidation()
        {
            var invalidText = new RuntimeCanonicalRemapFixture_GRC { Text = "invalid\ud800" };
            Assert.Throws<EncoderFallbackException>(() => _codec.EncodeCanonical(invalidText, _original));
            Assert.Throws<EncoderFallbackException>(() => _codec.RemapCanonicalOwnedValues(_codec.Clone(invalidText), _original, _target));
            var oversized = new RuntimeCanonicalRemapFixture_GRC { Samples = new float[RuntimePatchGeneratedValueCodec.MAX_COLLECTION_ELEMENTS + 1] };
            Assert.Throws<InvalidOperationException>(() => _codec.EncodeCanonical(oversized, _original));
            Assert.Throws<InvalidOperationException>(() => _codec.RemapCanonicalOwnedValues(oversized, _original, _target));
        }

        [Test]
        public void GeneratedRemapRejectsReferenceOutsideItsOriginalContext()
        {
            var value = new RuntimeCanonicalRemapFixture_GRC { Target = new RuntimeInstance { StoreId = "remap", Id = 7, Epoch = 99 } };
            Assert.Throws<InvalidOperationException>(() => _codec.EncodeCanonical(value, _original));
            Assert.Throws<InvalidOperationException>(() => _codec.RemapCanonicalOwnedValues(_codec.Clone(value), _original, _target));
        }

        [Test]
        public void SubclassOfGeneratedCodecRetainsItsCustomCanonicalWriterAndReader()
        {
            var codec = new RuntimeCanonicalRemapCustomAtomCodec();
            var owned = new RuntimeInputConsumptionAtomTestCommand { Cell = new Vector2Int(7, 8) };
            var actual = (RuntimeInputConsumptionAtomTestCommand)codec.RemapCanonicalOwnedValues(owned, _original, _target);
            Assert.That(actual, Is.Not.SameAs(owned));
            Assert.That(actual.Cell, Is.EqualTo(owned.Cell));
            Assert.That(codec.Writes, Is.EqualTo(1));
            Assert.That(codec.Reads, Is.EqualTo(1));
        }

        [Test]
        public void CustomReferenceContextKeepsCanonicalFallbackAndRequiresFullConsumption()
        {
            var original = new RuntimeCanonicalRemapReferenceContext();
            var target = new RuntimeCanonicalRemapReferenceContext();
            var reference = new RuntimeInstance { StoreId = "custom", Id = 17, Epoch = 1 };
            Assert.That(original.RemapRuntimeInstance(reference, target).Id, Is.EqualTo(17));
            Assert.That(original.Writes, Is.EqualTo(1));
            Assert.That(target.Reads, Is.EqualTo(1));
            target.LeaveTrailing = true;
            Assert.Throws<FormatException>(() => original.RemapRuntimeInstance(reference, target));
        }

        [Test]
        public void GeneratedRemapPreservesWholeComponentWriteThenReadOrderForCustomContexts()
        {
            var trace = new List<string>();
            var original = new RuntimeCanonicalRemapReferenceContext { Trace = trace };
            var target = new RuntimeCanonicalRemapReferenceContext { Trace = trace };
            var owned = new RuntimeCanonicalRemapFixture_GRC
            {
                Target = new RuntimeInstance { StoreId = "custom", Id = 10, Epoch = 1 },
                Nested = new RuntimeCanonicalRemapNested { Targets = new List<RuntimeInstance> { new() { StoreId = "custom", Id = 11, Epoch = 1 } } },
            };
            _codec.DecodeCanonical(_codec.EncodeCanonical(owned, original), target);
            var expectedTrace = trace.ToArray();
            trace.Clear();
            var actual = (RuntimeCanonicalRemapFixture_GRC)_codec.RemapCanonicalOwnedValues(owned, original, target);
            Assert.That(actual, Is.Not.SameAs(owned));
            Assert.That(trace, Is.EqualTo(expectedTrace));
            Assert.That(trace.Count, Is.EqualTo(4));
            Assert.That(trace.FindIndex(value => value.StartsWith("read:", StringComparison.Ordinal)), Is.EqualTo(2));
            Assert.That(trace.FindLastIndex(value => value.StartsWith("write:", StringComparison.Ordinal)), Is.EqualTo(1));
            Assert.That(actual.Target.Epoch, Is.EqualTo(9));
            Assert.That(actual.Nested.Targets[0].Epoch, Is.EqualTo(9));
        }

        [Test]
        public void DefaultNetworkCallbacksPreserveWholeComponentWriteThenReadOrder()
        {
            var trace = new List<string>();
            var original = new RuntimeNetworkPatchCodecContext(value => { trace.Add($"write:{value.Id}"); return new NetObjectRef(new NetStoreRef("remap", 4), value.Id); }, _ => throw new InvalidOperationException());
            var target = new RuntimeNetworkPatchCodecContext(_ => throw new InvalidOperationException(), value => { trace.Add($"read:{value.ObjectId}"); return value.ToRuntimeInstance(9); });
            var owned = new RuntimeCanonicalRemapFixture_GRC
            {
                Target = new RuntimeInstance { StoreId = "remap", Id = 10, Epoch = 1 },
                Nested = new RuntimeCanonicalRemapNested { Targets = new List<RuntimeInstance> { new() { StoreId = "remap", Id = 11, Epoch = 1 } } },
            };
            _codec.DecodeCanonical(_codec.EncodeCanonical(owned, original), target);
            var expectedTrace = trace.ToArray();
            trace.Clear();
            var actual = (RuntimeCanonicalRemapFixture_GRC)_codec.RemapCanonicalOwnedValues(owned, original, target);
            Assert.That(original.SupportsIndependentCanonicalRemap, Is.False);
            Assert.That(target.SupportsIndependentCanonicalRemap, Is.False);
            Assert.That(actual, Is.Not.SameAs(owned));
            Assert.That(trace, Is.EqualTo(expectedTrace));
            Assert.That(trace.Count, Is.EqualTo(4));
            Assert.That(trace.FindIndex(value => value.StartsWith("read:", StringComparison.Ordinal)), Is.EqualTo(2));
            Assert.That(trace.FindLastIndex(value => value.StartsWith("write:", StringComparison.Ordinal)), Is.EqualTo(1));
            Assert.That(actual.Target.Epoch, Is.EqualTo(9));
            Assert.That(actual.Nested.Targets[0].Epoch, Is.EqualTo(9));
        }

        [Test]
        public void DirectNetworkReferenceRemapPreservesNullAndWhitespaceRejection()
        {
            var callbacks = 0;
            var original = new RuntimeNetworkPatchCodecContext(_ => { callbacks++; return new NetObjectRef(new NetStoreRef(" ", 1), 7); }, _ => throw new InvalidOperationException());
            var target = new RuntimeNetworkPatchCodecContext(_ => throw new InvalidOperationException(), _ => { callbacks++; return default; });
            Assert.That(original.RemapRuntimeInstance(default, target), Is.EqualTo(default(RuntimeInstance)));
            Assert.That(callbacks, Is.Zero);
            var value = new RuntimeInstance { StoreId = "remap", Id = 7, Epoch = 1 };
            Assert.Throws<FormatException>(() => original.RemapRuntimeInstance(value, target));
            Assert.That(callbacks, Is.EqualTo(1));
        }

        private static RuntimeNetworkPatchCodecContext NetworkContext(uint epoch)
        {
            return new RuntimeNetworkPatchCodecContext(value =>
            {
                if (value.StoreId.ToString() != "remap" || value.Epoch != epoch || value.Id != 7)
                    throw new InvalidOperationException("Reference does not belong to the fixture's immutable scope.");
                return new NetObjectRef(new NetStoreRef("remap", 4), value.Id);
            }, reference =>
            {
                if (!reference.Store.Equals(new NetStoreRef("remap", 4)) || reference.ObjectId != 7)
                    throw new InvalidOperationException("Reference does not belong to the fixture's immutable scope.");
                return reference.ToRuntimeInstance(epoch);
            }, supportsIndependentCanonicalRemap: true);
        }

        private static RuntimeCanonicalRemapFixture_GRC Value()
        {
            var reference = new RuntimeInstance { StoreId = "remap", Id = 7, Epoch = 1 };
            RuntimeCanonicalRemapNested Nested() => new() { Weight = BitConverter.Int64BitsToDouble(unchecked((long)0x8000000000000000)), Name = "nested😀", Targets = new List<RuntimeInstance> { reference, default }, RuntimeCache = 99 };
            var patch = new RuntimeObjectPatch("remap-patch");
            patch.Components.Add(new ComponentPatch(3, ComponentPatchKind.Add, new byte[] { 4, 5 }));
            return new RuntimeCanonicalRemapFixture_GRC
            {
                Flag = true, Byte = byte.MaxValue, SignedByte = sbyte.MinValue, Short = short.MinValue, UnsignedShort = ushort.MaxValue,
                Integer = int.MinValue, UnsignedInteger = uint.MaxValue, Long = long.MinValue, UnsignedLong = ulong.MaxValue, Mode = RuntimeCanonicalRemapMode.Maximum,
                Single = BitConverter.Int32BitsToSingle(unchecked((int)0x80000000)), Double = BitConverter.Int64BitsToDouble(unchecked((long)0xfff8000000000001)),
                Text = "UTF8: русский 😀\0", Grid = new int2(3, 4), Motion = new float2(BitConverter.Int32BitsToSingle(unchecked((int)0xffc00001)), -0f),
                Cell = new Vector2Int(-5, 6), Hash = new Hash128(1, 2, 3, 4), Target = reference, Nested = Nested(), Rows = new[] { Nested() },
                Entries = new List<RuntimeCanonicalRemapNested> { Nested() }, Cells = new List<Vector2Int> { new(1, 2), new(3, 4) },
                Samples = new[] { -0f, float.PositiveInfinity, float.NegativeInfinity, BitConverter.Int32BitsToSingle(1), BitConverter.Int32BitsToSingle(unchecked((int)0xffc00001)) },
                Patch = patch, Binding = () => { },
            };
        }
    }

    public class RuntimeCanonicalRemapCustomAtomCodec : RuntimeInputConsumptionAtomFixtureGenerated_CommandCodec_1
    {
        public int Writes, Reads;

        protected override void WriteCanonicalTyped(CanonicalPatchBinaryWriter writer, RuntimeInputConsumptionAtomTestCommand value, RuntimePatchCodecContext context)
        {
            Writes++;
            writer.WriteByte(73);
            base.WriteCanonicalTyped(writer, value, context);
        }

        protected override RuntimeInputConsumptionAtomTestCommand ReadCanonicalTyped(CanonicalPatchBinaryReader reader, RuntimePatchCodecContext context)
        {
            Reads++;
            if (reader.ReadByte() != 73)
                throw new FormatException("Custom fixture marker is missing.");
            return base.ReadCanonicalTyped(reader, context);
        }
    }

    public class RuntimeCanonicalRemapReferenceContext : RuntimePatchCodecContext
    {
        public int Writes, Reads;
        public bool LeaveTrailing;
        public List<string> Trace;

        public override void WriteRuntimeInstance(CanonicalPatchBinaryWriter writer, in RuntimeInstance value)
        {
            Writes++;
            Trace?.Add($"write:{value.Id}");
            writer.WriteInt64(value.Id);
        }

        public override RuntimeInstance ReadRuntimeInstance(CanonicalPatchBinaryReader reader)
        {
            Reads++;
            var id = LeaveTrailing ? reader.ReadInt32() : reader.ReadInt64();
            Trace?.Add($"read:{id}");
            return new RuntimeInstance { StoreId = "custom", Id = id, Epoch = 9 };
        }

        public override bool RuntimeInstancesEqual(in RuntimeInstance first, in RuntimeInstance second) => first.Id == second.Id;
    }
}
