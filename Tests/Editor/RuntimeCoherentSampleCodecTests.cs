using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using DingoGameObjectsCMS.Mirror.Protocol;
using DingoGameObjectsCMS.RuntimeObjects;
using DingoGameObjectsCMS.RuntimeObjects.Objects;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;
using DingoGameObjectsCMS.RuntimeObjects.Temporal;
using DingoGameObjectsCMS.Tests.Editor.Generated;
using NUnit.Framework;
using Unity.Collections;
using Unity.Mathematics;
using UnityEngine;

namespace DingoGameObjectsCMS.Tests.Editor
{
    /// <summary>Reuses emitted schema codecs as isolated values, without installing executable commands into a live Store catalog.</summary>
    public class RuntimeCoherentSampleCodecTests
    {
        private readonly List<IDisposable> _owned = new();
        private RuntimeTemporalHistoryBudget _budget;
        private RuntimePatchCodecRegistry _registry;
        private RuntimeCoherentSampleProfile _profile;
        private RuntimeCoherentSampleProfileRegistry _profiles;
        private RuntimeCoherentSampleCache _server, _client;
        private RuntimeCoherentSampleCodec _encoder, _decoder;
        private readonly NetStoreRef _store = new(new FixedString32Bytes("sample-codec"), 4);
        private readonly RuntimeCoherentStreamIdentity _stream = new(1, 2, 3, 4);

        [SetUp]
        public void SetUp() => Initialize(new RuntimeInputConsumptionAtomFixtureGenerated_CommandCodec_1());

        [TearDown]
        public void TearDown()
        {
            foreach (var value in _owned.AsEnumerable().Reverse())
            {
                value.Dispose();
            }
            _owned.Clear();
            _server.Dispose(); _client.Dispose();
            Assert.That(_budget.RetainedBytes, Is.Zero);
            Assert.That(_budget.ActiveReadLeases, Is.Zero);
        }

        [Test]
        public void CanonicalHashPreservesArbitraryDeclarationOrderAndRejectsDuplicateSlots()
        {
            using var sample = Frame(10, new Dictionary<long, GameRuntimeComponent> { [3] = Atom(3), [1] = Atom(1), [2] = Atom(2) });
            var frame = sample.Frame;
            var values = Enumerable.Range(0, frame.Count).Select(frame.ComponentAt).Reverse().ToArray();
            var objects = frame.Manifest.Objects.Reverse().ToArray();
            Assert.That(RuntimeCoherentSampleStateCanonical.CalculateHash(_registry, frame.ReferenceMap.Context, objects, values), Is.EqualTo(frame.Manifest.CanonicalStateHash));
            Assert.That(RuntimeCoherentSampleStateCanonical.CalculateHash(_registry, frame.ReferenceMap.Context, frame.Manifest, values), Is.EqualTo(frame.Manifest.CanonicalStateHash));
            values[1] = values[0];
            Assert.Throws<ArgumentException>(() => RuntimeCoherentSampleStateCanonical.CalculateHash(_registry, frame.ReferenceMap.Context, objects, values));
            Assert.Throws<ArgumentException>(() => RuntimeCoherentSampleStateCanonical.CalculateHash(_registry, frame.ReferenceMap.Context, frame.Manifest, values));
        }

        [Test]
        public void CanonicalAppendPreservesPrefixSuffixAndFloatCanonicalBytes()
        {
            using var sample = Frame(10, new Dictionary<long, GameRuntimeComponent> { [1] = Atom(1) });
            var codec = _registry.Get(1);
            var value = Atom(1);
            value.Motion = new float2(BitConverter.Int32BitsToSingle(unchecked((int)0x80000000)), BitConverter.Int32BitsToSingle(unchecked((int)0xffc00123)));
            var context = sample.Frame.ReferenceMap.Context;
            var expected = codec.EncodeCanonical(value, context);
            using var writer = new CanonicalPatchBinaryWriter();
            writer.WriteUInt32(0x12345678);
            var block = writer.BeginLengthPrefixedBlock();
            codec.WriteCanonicalTo(writer, value, context);
            writer.EndLengthPrefixedBlock(block);
            writer.WriteUInt32(0x87654321);
            var reader = new CanonicalPatchBinaryReader(writer.ToArray());
            Assert.That(reader.ReadUInt32(), Is.EqualTo(0x12345678u));
            Assert.That(reader.ReadBytes(), Is.EqualTo(expected));
            Assert.That(reader.ReadUInt32(), Is.EqualTo(0x87654321u));
            reader.RequireEnd();
        }

        [Test]
        public void EncodingFreezesCustomPayloadBeforeTheNextCodecReusesItsArray()
        {
            Reset(new RuntimeCoherentSampleReusedPayloadCodec());
            using var baseline = Frame(10, new Dictionary<long, GameRuntimeComponent> { [1] = Atom(1), [2] = Atom(2) });
            using var current = Frame(11, new Dictionary<long, GameRuntimeComponent> { [1] = Atom(31), [2] = Atom(47) }, baseline);
            Assert.That(_decoder.Decode(_encoder.Encode(baseline), References(baseline.Frame.Manifest, 9), null, out var decodedBase), Is.EqualTo(RuntimeTemporalHistoryResult.Success));
            _owned.Add(decodedBase);
            var encoded = _encoder.Encode(current, baseline);
            Assert.That(_decoder.Decode(encoded, References(current.Frame.Manifest, 9), decodedBase, out var decoded), Is.EqualTo(RuntimeTemporalHistoryResult.Success));
            _owned.Add(decoded);
            Assert.That(decoded.Frame.Copy<RuntimeInputConsumptionAtomTestCommand>(_store, 1).Motion, Is.EqualTo(new float2(31, 32)));
            Assert.That(decoded.Frame.Copy<RuntimeInputConsumptionAtomTestCommand>(_store, 2).Motion, Is.EqualTo(new float2(47, 48)));
        }

        [Test]
        public void AbsoluteRoundTripOwnsValuesAndNeverExecutesRuntimeBindings()
        {
            var source = Atom(1);
            using var original = Frame(10, new Dictionary<long, GameRuntimeComponent> { [1] = source });
            var encoded = _encoder.Encode(original);
            source.Motion = new float2(99, 100);
            Assert.That(_decoder.Decode(encoded, References(original.Frame.Manifest, 99), null, out var decoded), Is.EqualTo(RuntimeTemporalHistoryResult.Success));
            _owned.Add(decoded);
            var copy = decoded.Frame.Copy<RuntimeInputConsumptionAtomTestCommand>(_store, 1);
            Assert.That(copy.Motion, Is.EqualTo(new float2(1, 2)));
            copy.Motion = new float2(200, 300);
            Assert.That(decoded.Frame.Copy<RuntimeInputConsumptionAtomTestCommand>(_store, 1).Motion, Is.EqualTo(new float2(1, 2)));
            Assert.That(decoded.Frame.Manifest.ManifestHash, Is.EqualTo(original.Frame.Manifest.ManifestHash));
        }

        [Test]
        public void WholeEnvelopeCarriesTheExactEmptyInputProofSetAndCommitsItsHash()
        {
            var proofs = new RuntimeCoherentSampleInputProofSet(new RuntimeCoherentSampleIdentity(_stream, 10), new RuntimeCoherentSampleBoundary(7, 8, 9, 10), Array.Empty<RuntimeTickInputConsumptionProof>());
            using var sample = Frame(10, new Dictionary<long, GameRuntimeComponent> { [1] = Atom(1) }, proofHash: proofs.ProofHash);
            var encoded = _encoder.Encode(sample, null, proofs);
            Assert.That(_decoder.ReadInputProofs(encoded).ProofHash, Is.EqualTo(proofs.ProofHash));
            Assert.That(_decoder.Decode(encoded, References(sample.Frame.Manifest, 99), null, out var decoded), Is.EqualTo(RuntimeTemporalHistoryResult.Success));
            _owned.Add(decoded);
            Assert.That(decoded.Frame.Manifest.InputProofHash, Is.EqualTo(proofs.ProofHash));
        }

        [Test]
        public void InputProofBodyCannotBeSubstitutedUnderAnExistingManifest()
        {
            var sampleId = new RuntimeCoherentSampleIdentity(_stream, 10);
            var proofs = new RuntimeCoherentSampleInputProofSet(sampleId, new RuntimeCoherentSampleBoundary(7, 8, 9, 10), Array.Empty<RuntimeTickInputConsumptionProof>());
            var other = new RuntimeCoherentSampleInputProofSet(sampleId, new RuntimeCoherentSampleBoundary(7, 8, 9, 11), Array.Empty<RuntimeTickInputConsumptionProof>());
            using var sample = Frame(10, new Dictionary<long, GameRuntimeComponent> { [1] = Atom(1) }, proofHash: proofs.ProofHash);
            Assert.Throws<ArgumentException>(() => _encoder.Encode(sample, null, other));
            var reader = new CanonicalPatchBinaryReader(_encoder.Encode(sample, null, proofs));
            reader.ReadUInt32(); reader.ReadUInt32();
            var manifest = reader.ReadBytes(); var values = reader.ReadBytes();
            using var writer = new CanonicalPatchBinaryWriter();
            writer.WriteUInt32(RuntimeCoherentSampleCodec.FORMAT_MAGIC); writer.WriteUInt32(RuntimeCoherentSampleCodec.FORMAT_VERSION); writer.WriteBytes(manifest); writer.WriteBytes(values); writer.WriteBytes(RuntimeCoherentSampleInputProofCodec.Encode(other));
            Assert.Throws<FormatException>(() => _decoder.Decode(writer.ToArray(), References(sample.Frame.Manifest, 99), null, out _));
            Assert.That(_client.IndexedCount, Is.Zero);
        }

        [Test]
        public void OneChangedFieldDeltaHasConstantWireSizeAsUnchangedCohortGrows()
        {
            int EncodedDelta(int count, ulong start)
            {
                var values = Enumerable.Range(1, count).ToDictionary(index => (long)index, index => (GameRuntimeComponent)Atom(index));
                using var baseline = Frame(start, values);
                var changed = values.ToDictionary(pair => pair.Key, pair => pair.Value);
                var first = Atom(1);
                first.Motion = new float2(50, 60);
                changed[1] = first;
                using var next = Frame(start + 1, changed, baseline);
                var encoded = _encoder.Encode(next, baseline);
                Assert.That(ValuePatchKinds(encoded), Is.EqualTo(new[] { ComponentPatchKind.Fields }));
                Assert.That(_decoder.Decode(_encoder.Encode(baseline), References(baseline.Frame.Manifest, 1), null, out var decodedBase), Is.EqualTo(RuntimeTemporalHistoryResult.Success));
                _owned.Add(decodedBase);
                Assert.That(_decoder.Decode(encoded, References(next.Frame.Manifest, 1), decodedBase, out var decoded), Is.EqualTo(RuntimeTemporalHistoryResult.Success));
                _owned.Add(decoded);
                Assert.That(decoded.Frame.Copy<RuntimeInputConsumptionAtomTestCommand>(_store, count).Motion, Is.EqualTo(new float2(count, count + 1)));
                return encoded.Length;
            }
            var small = EncodedDelta(8, 10);
            var large = EncodedDelta(128, 20);
            Assert.That(large, Is.EqualTo(small), "Unchanged object/component manifests and values are inherited from the exact base, not resent.");
        }

        [Test]
        public void ExactB10RemainsUsableWhileNewerB12IsIndexedAndWrongBaseIsRejected()
        {
            using var ten = Frame(10, new Dictionary<long, GameRuntimeComponent> { [1] = Atom(10) });
            using var eleven = Frame(11, new Dictionary<long, GameRuntimeComponent> { [1] = Atom(11) }, ten);
            var encoded = _encoder.Encode(eleven, ten);
            Assert.That(_decoder.Decode(_encoder.Encode(ten), References(ten.Frame.Manifest, 7), null, out var baseTen), Is.EqualTo(RuntimeTemporalHistoryResult.Success));
            _owned.Add(baseTen);
            using var twelve = Frame(12, new Dictionary<long, GameRuntimeComponent> { [1] = Atom(120) });
            Assert.That(_decoder.Decode(_encoder.Encode(twelve), References(twelve.Frame.Manifest, 7), null, out var baseTwelve), Is.EqualTo(RuntimeTemporalHistoryResult.Success));
            _owned.Add(baseTwelve);
            Assert.That(_decoder.Decode(encoded, References(eleven.Frame.Manifest, 7), baseTwelve, out var wrong), Is.EqualTo(RuntimeTemporalHistoryResult.BaselineMismatch));
            Assert.That(wrong, Is.Null);
            Assert.That(_decoder.Decode(encoded, References(eleven.Frame.Manifest, 7), baseTen, out var correct), Is.EqualTo(RuntimeTemporalHistoryResult.Success));
            _owned.Add(correct);
            Assert.That(correct.Frame.Copy<RuntimeInputConsumptionAtomTestCommand>(_store, 1).Motion, Is.EqualTo(new float2(11, 12)));
            Assert.That(baseTwelve.Frame.Copy<RuntimeInputConsumptionAtomTestCommand>(_store, 1).Motion, Is.EqualTo(new float2(120, 121)));
        }

        [Test]
        public void ChangedObjectOrComponentIncarnationRequiresAbsoluteComponentAdd()
        {
            using var baseline = Frame(10, new Dictionary<long, GameRuntimeComponent> { [1] = Atom(1), [2] = Atom(2) });
            using var changedObject = Frame(11, new Dictionary<long, GameRuntimeComponent> { [1] = Atom(1), [2] = Atom(2) }, baseline, objectIncarnations: new Dictionary<long, ulong> { [1] = 2 });
            using var changedComponent = Frame(12, new Dictionary<long, GameRuntimeComponent> { [1] = Atom(1), [2] = Atom(2) }, baseline, componentIncarnations: new Dictionary<long, ulong> { [2] = 2 });
            Assert.That(ValuePatchKinds(_encoder.Encode(changedObject, baseline)), Is.EqualTo(new[] { ComponentPatchKind.Add }));
            Assert.That(ValuePatchKinds(_encoder.Encode(changedComponent, baseline)), Is.EqualTo(new[] { ComponentPatchKind.Add }));
        }

        [Test]
        public void ExplicitTopologyRemovalAndAbsentComponentCannotInheritOldValues()
        {
            using var baseline = Frame(10, new Dictionary<long, GameRuntimeComponent> { [0] = Atom(0), [1] = Atom(1), [2] = Atom(2) });
            using var next = Frame(11, new Dictionary<long, GameRuntimeComponent> { [0] = Atom(0), [1] = null }, baseline);
            Assert.That(_decoder.Decode(_encoder.Encode(baseline), References(baseline.Frame.Manifest, 1), null, out var decodedBase), Is.EqualTo(RuntimeTemporalHistoryResult.Success));
            _owned.Add(decodedBase);
            Assert.That(_decoder.Decode(_encoder.Encode(next, baseline), References(next.Frame.Manifest, 1), decodedBase, out var decoded), Is.EqualTo(RuntimeTemporalHistoryResult.Success));
            _owned.Add(decoded);
            Assert.That(decoded.Frame.TryGet(_store, 2, 1, out _), Is.False);
            Assert.That(decoded.Frame.Copy<RuntimeInputConsumptionAtomTestCommand>(_store, 1), Is.Null);
            Assert.That(decoded.Frame.Copy<RuntimeInputConsumptionAtomTestCommand>(_store, 0).Motion, Is.EqualTo(new float2(0, 1)));
        }

        [Test]
        public void UnchangedReferenceIsRemappedToNewLocalEpochBeforePatchApplication()
        {
            var oldValue = Atom(1); oldValue.Target = new RuntimeInstance { StoreId = _store.StoreId, Id = 2, Epoch = 1 };
            using var baseline = Frame(10, new Dictionary<long, GameRuntimeComponent> { [1] = oldValue, [2] = Atom(2) });
            var current = Atom(1); current.Motion = new float2(20, 30); current.Target = new RuntimeInstance { StoreId = _store.StoreId, Id = 2, Epoch = 1 };
            using var next = Frame(11, new Dictionary<long, GameRuntimeComponent> { [1] = current, [2] = Atom(2) }, baseline);
            Assert.That(_decoder.Decode(_encoder.Encode(baseline), References(baseline.Frame.Manifest, 7), null, out var decodedBase), Is.EqualTo(RuntimeTemporalHistoryResult.Success));
            _owned.Add(decodedBase);
            Assert.That(_decoder.Decode(_encoder.Encode(next, baseline), References(next.Frame.Manifest, 9), decodedBase, out var decoded), Is.EqualTo(RuntimeTemporalHistoryResult.Success));
            _owned.Add(decoded);
            var result = decoded.Frame.Copy<RuntimeInputConsumptionAtomTestCommand>(_store, 1);
            Assert.That(result.Target.Epoch, Is.EqualTo(9));
            Assert.That(result.Target.Id, Is.EqualTo(2));
            Assert.That(decodedBase.Frame.Copy<RuntimeInputConsumptionAtomTestCommand>(_store, 1).Target.Epoch, Is.EqualTo(7));
        }

        [Test]
        public void GeneratedCustomCollectionCodecPreservesAtomicContentAndOrder()
        {
            Reset(new RuntimeInputConsumptionFixtureGenerated_CommandCodec_1());
            RuntimeInputConsumptionTestCommand Value(int aim) => new() { Actor = 1, Motion = new RuntimeInputConsumptionTestMotion { Axes = 2, Look = 3 }, Transitions = new List<RuntimeInputConsumptionTestTransition> { new(RuntimeInputConsumptionTestTransitionKind.Release, aim, 10), new(RuntimeInputConsumptionTestTransitionKind.Press, 20, 11) } };
            using var baseline = Frame(10, new Dictionary<long, GameRuntimeComponent> { [1] = Value(10) });
            using var next = Frame(11, new Dictionary<long, GameRuntimeComponent> { [1] = Value(99) }, baseline);
            var encoded = _encoder.Encode(next, baseline);
            Assert.That(ValuePatchKinds(encoded), Is.EqualTo(new[] { ComponentPatchKind.Custom }));
            Assert.That(_decoder.Decode(_encoder.Encode(baseline), References(baseline.Frame.Manifest, 1), null, out var decodedBase), Is.EqualTo(RuntimeTemporalHistoryResult.Success));
            _owned.Add(decodedBase);
            Assert.That(_decoder.Decode(encoded, References(next.Frame.Manifest, 1), decodedBase, out var decoded), Is.EqualTo(RuntimeTemporalHistoryResult.Success));
            _owned.Add(decoded);
            Assert.That(decoded.Frame.Copy<RuntimeInputConsumptionTestCommand>(_store, 1).Transitions.Select(value => (value.Kind, value.Aim)), Is.EqualTo(new[] { (RuntimeInputConsumptionTestTransitionKind.Release, 99), (RuntimeInputConsumptionTestTransitionKind.Press, 20) }));
        }

        [Test]
        public void CorruptValueAndTruncatedOrOversizedFramingCannotPublishCacheEntry()
        {
            using var source = Frame(10, new Dictionary<long, GameRuntimeComponent> { [1] = Atom(1) });
            var encoded = _encoder.Encode(source);
            var before = _client.IndexedCount;
            var corrupt = (byte[])encoded.Clone(); corrupt[^1] ^= 0x40;
            Assert.Throws<FormatException>(() => _decoder.Decode(corrupt, References(source.Frame.Manifest, 1), null, out _));
            Assert.Throws<FormatException>(() => _decoder.Decode(encoded.Take(encoded.Length - 1).ToArray(), References(source.Frame.Manifest, 1), null, out _));
            var oversized = (byte[])encoded.Clone(); BinaryPrimitives.WriteInt32LittleEndian(oversized.AsSpan(8, 4), int.MaxValue);
            Assert.Throws<FormatException>(() => _decoder.Decode(oversized, References(source.Frame.Manifest, 1), null, out _));
            Assert.That(_client.IndexedCount, Is.EqualTo(before));
        }

        [Test]
        public void DecodedValuesAreCanonicalizedOnceAtTheirCacheAdmissionBoundary()
        {
            var codec = new RuntimeCoherentSampleAtomEncodeProbe();
            Reset(codec);
            using var source = Frame(10, new Dictionary<long, GameRuntimeComponent> { [1] = Atom(1), [2] = Atom(2) });
            var encoded = _encoder.Encode(source);
            codec.EncodeCalls = 0;

            Assert.That(_decoder.Decode(encoded, References(source.Frame.Manifest, 99), null, out var decoded), Is.EqualTo(RuntimeTemporalHistoryResult.Success));
            _owned.Add(decoded);

            Assert.That(codec.EncodeCalls, Is.EqualTo(2), "Decoded values have one canonical commitment check, including cache admission.");
            Assert.That(decoded.Frame.Copy<RuntimeInputConsumptionAtomTestCommand>(_store, 1).Motion, Is.EqualTo(new float2(1, 2)));
            Assert.That(decoded.Frame.Copy<RuntimeInputConsumptionAtomTestCommand>(_store, 2).Motion, Is.EqualTo(new float2(2, 3)));
        }

        [Test]
        public void StructurallyValidSubstitutedValuesFailCanonicalCommitmentWithoutPublication()
        {
            using var source = Frame(10, new Dictionary<long, GameRuntimeComponent> { [1] = Atom(1) });
            using var different = Frame(11, new Dictionary<long, GameRuntimeComponent> { [1] = Atom(99) });
            var original = _encoder.Encode(source);
            var changedReader = new CanonicalPatchBinaryReader(_encoder.Encode(different));
            changedReader.ReadUInt32(); changedReader.ReadUInt32(); changedReader.ReadBytes();
            var substituted = RewriteEnvelope(original, values: changedReader.ReadBytes());
            var retained = _budget.RetainedBytes;
            var pins = _budget.ActiveReadLeases;

            var error = Assert.Throws<FormatException>(() => _decoder.Decode(substituted, References(source.Frame.Manifest, 99), null, out _));

            Assert.That(error.Message, Does.Contain("canonical state commitment"));
            Assert.That(_client.IndexedCount, Is.Zero);
            Assert.That(_client.RetainedCount, Is.Zero);
            Assert.That(_budget.RetainedBytes, Is.EqualTo(retained));
            Assert.That(_budget.ActiveReadLeases, Is.EqualTo(pins));
        }

        [Test]
        public void ValidCanonicalValuesWithConflictingRetainedIdentityReturnBaselineMismatch()
        {
            using var source = Frame(10, new Dictionary<long, GameRuntimeComponent> { [1] = Atom(1) });
            var encoded = _encoder.Encode(source);
            Assert.That(_decoder.Decode(encoded, References(source.Frame.Manifest, 99), null, out var first), Is.EqualTo(RuntimeTemporalHistoryResult.Success));
            _owned.Add(first);
            var original = source.Frame.Manifest;
            var changed = new RuntimeCoherentSampleManifest(original.Sample, new RuntimeCoherentSampleBoundary(original.Boundary.ClockId, original.Boundary.ClockIncarnation, original.Boundary.ConfigurationVersion, original.Boundary.CompletedTick + 1), original.Base, original.Profile, original.CanonicalStateHash, original.InputProofHash, original.Stores, original.Objects, original.Components, original.Dependencies);
            var conflicting = RewriteEnvelope(encoded, manifest: new RuntimeCoherentSampleManifestCodec(_registry, _profiles).Encode(changed));
            var retained = _budget.RetainedBytes;
            var pins = _budget.ActiveReadLeases;

            Assert.That(_decoder.Decode(conflicting, References(changed, 99), null, out var rejected), Is.EqualTo(RuntimeTemporalHistoryResult.BaselineMismatch));

            Assert.That(rejected, Is.Null);
            Assert.That(_client.IndexedCount, Is.EqualTo(1));
            Assert.That(_client.RetainedCount, Is.EqualTo(1));
            Assert.That(first.Frame.Manifest.ManifestHash, Is.EqualTo(original.ManifestHash));
            Assert.That(first.Frame.Copy<RuntimeInputConsumptionAtomTestCommand>(_store, 1).Motion, Is.EqualTo(new float2(1, 2)));
            Assert.That(_budget.RetainedBytes, Is.EqualTo(retained));
            Assert.That(_budget.ActiveReadLeases, Is.EqualTo(pins));
        }

        [Test]
        public void NoOpCompletedBoundaryDeltaHasNoValueRecordsAndNoFullManifestCollections()
        {
            var values = Enumerable.Range(1, 64).ToDictionary(index => (long)index, index => (GameRuntimeComponent)Atom(index));
            using var baseline = Frame(10, values);
            using var next = Frame(11, values, baseline);
            var encoded = _encoder.Encode(next, baseline);
            Assert.That(ValuePatchKinds(encoded), Is.Empty);
            var header = _encoder.ReadHeader(encoded);
            Assert.That(header.Boundary.CompletedTick, Is.EqualTo(11));
            Assert.That(header.SampleBase.Sample, Is.EqualTo(baseline.Frame.Manifest.Sample));
            Assert.That(_encoder.ReadManifest(encoded, baseline).Components.Count, Is.EqualTo(64));
            Assert.That(encoded.Length, Is.LessThan(1024));
        }

        [Test]
        public void UnnegotiatedProfileIsRejectedBeforeCacheAdmission()
        {
            using var source = Frame(10, new Dictionary<long, GameRuntimeComponent> { [1] = Atom(1) });
            var encoded = _encoder.Encode(source);
            var decoder = new RuntimeCoherentSampleCodec(_registry, RuntimeCoherentSampleProfileRegistry.CreateEmptySealed(), _client);
            var bytes = _budget.RetainedBytes;
            Assert.Throws<FormatException>(() => decoder.Decode(encoded, References(source.Frame.Manifest, 1), null, out _));
            Assert.That(_client.IndexedCount, Is.Zero);
            Assert.That(_budget.RetainedBytes, Is.EqualTo(bytes));
        }

        [Test]
        public void UnknownComponentAndDuplicateMetadataSlotAreRejectedBeforeValuesAreAdmitted()
        {
            using var source = Frame(10, new Dictionary<long, GameRuntimeComponent> { [1] = Atom(1), [2] = Atom(2) });
            var encoded = _encoder.Encode(source);
            var unknown = RewriteAbsoluteMetadata(encoded, (manifest, objects, components) => BinaryPrimitives.WriteUInt32LittleEndian(manifest.AsSpan(components + 13, 4), uint.MaxValue));
            var duplicate = RewriteAbsoluteMetadata(encoded, (manifest, objects, components) => BinaryPrimitives.WriteInt64LittleEndian(manifest.AsSpan(objects + 22 + 5, 8), 1));
            var bytes = _budget.RetainedBytes;
            Assert.Throws<FormatException>(() => _decoder.Decode(unknown, References(source.Frame.Manifest, 1), null, out _));
            var duplicateError = Assert.Throws<FormatException>(() => _decoder.Decode(duplicate, References(source.Frame.Manifest, 1), null, out _));
            Assert.That(duplicateError.Message, Does.Contain("one slot more than once"));
            Assert.That(_client.IndexedCount, Is.Zero);
            Assert.That(_budget.RetainedBytes, Is.EqualTo(bytes));
        }

        [Test]
        public void DecodeWorkspaceLeaseAndRetiredOwnerFailuresLeaveNoPartialEntry()
        {
            using var source = Frame(10, new Dictionary<long, GameRuntimeComponent> { [1] = Atom(1) });
            var encoded = _encoder.Encode(source);
            var references = References(source.Frame.Manifest, 1);
            var tinyBudget = new RuntimeTemporalHistoryBudget(RuntimeCoherentSampleCache.OWNER_BYTES, 1);
            using (var tiny = new RuntimeCoherentSampleCache(_registry, _profile, _stream, tinyBudget, 1, 1))
            {
                var decoder = new RuntimeCoherentSampleCodec(_registry, _profiles, tiny);
                Assert.That(decoder.Decode(encoded, references, null, out var denied), Is.EqualTo(RuntimeTemporalHistoryResult.BudgetExceeded));
                Assert.That(denied, Is.Null);
                Assert.That(tiny.IndexedCount, Is.Zero);
                Assert.That(tinyBudget.RetainedBytes, Is.EqualTo(RuntimeCoherentSampleCache.OWNER_BYTES));
            }
            Assert.That(tinyBudget.RetainedBytes, Is.Zero);
            var bytes = _budget.RetainedBytes;
            var reservedLeases = 0;
            try
            {
                while (_budget.ActiveReadLeases < _budget.MaxReadLeases)
                {
                    Assert.That(_budget.TryAcquireLease(), Is.EqualTo(RuntimeTemporalHistoryResult.Success));
                    reservedLeases++;
                }
                Assert.That(_decoder.Decode(encoded, references, null, out var denied), Is.EqualTo(RuntimeTemporalHistoryResult.LeaseLimitExceeded));
                Assert.That(denied, Is.Null);
                Assert.That(_client.IndexedCount, Is.Zero);
            }
            finally
            {
                for (var i = 0; i < reservedLeases; i++)
                {
                    _budget.ReleaseLease();
                }
            }
            Assert.That(_budget.RetainedBytes, Is.EqualTo(bytes));
            _client.Dispose();
            Assert.That(_decoder.Decode(encoded, references, null, out var retired), Is.EqualTo(RuntimeTemporalHistoryResult.StaleOwner));
            Assert.That(retired, Is.Null);
        }

        private void Initialize(RuntimeComponentPatchCodec codec)
        {
            _budget = new RuntimeTemporalHistoryBudget(64 * 1024 * 1024, 512);
            _registry = new RuntimePatchCodecRegistry(new string('a', 64));
            _registry.Register(codec);
            _profile = new RuntimeCoherentSampleProfile("test/coherent-codec", 1, _registry.SchemaHash, "canonical", 1, new string('b', 64), codec.ComponentTypeId);
            _profiles = new RuntimeCoherentSampleProfileRegistry(); _profiles.Register(_profile); _profiles.Seal();
            _server = new RuntimeCoherentSampleCache(_registry, _profile, _stream, _budget, 2, 32);
            _client = new RuntimeCoherentSampleCache(_registry, _profile, _stream, _budget, 2, 32);
            _encoder = new RuntimeCoherentSampleCodec(_registry, _profiles, _server);
            _decoder = new RuntimeCoherentSampleCodec(_registry, _profiles, _client);
        }

        private void Reset(RuntimeComponentPatchCodec codec)
        {
            foreach (var value in _owned.AsEnumerable().Reverse())
            {
                value.Dispose();
            }
            _owned.Clear(); _server.Dispose(); _client.Dispose();
            Assert.That(_budget.RetainedBytes, Is.Zero);
            Initialize(codec);
        }

        private RuntimeCoherentSampleLease Frame(ulong sequence, IReadOnlyDictionary<long, GameRuntimeComponent> components, RuntimeCoherentSampleLease baseline = null, IReadOnlyDictionary<long, ulong> objectIncarnations = null, IReadOnlyDictionary<long, ulong> componentIncarnations = null, string proofHash = null)
        {
            var objects = components.Keys.OrderBy(id => id).Select(id => new RuntimeCoherentObjectPresence(_store, id, objectIncarnations?.GetValueOrDefault(id, 1ul) ?? 1ul, RuntimeCoherentPresence.Present)).ToArray();
            var values = components.OrderBy(pair => pair.Key).Select(pair => new RuntimeCoherentSampleValue(new RuntimeCoherentComponentPresence(_store, pair.Key, 1, pair.Value == null ? 0ul : componentIncarnations?.GetValueOrDefault(pair.Key, 1ul) ?? 1ul, pair.Value == null ? RuntimeCoherentPresence.Absent : RuntimeCoherentPresence.Present), pair.Value == null ? null : new RuntimeComponentValueSnapshot(_registry, pair.Value))).ToArray();
            var map = new RuntimeCoherentSampleReferenceMap(new[] { new RuntimeCoherentStoreEpoch(_store, 1) }, objects, Array.Empty<RuntimeCoherentDependency>());
            var hash = RuntimeCoherentSampleStateCanonical.CalculateHash(_registry, map.Context, objects, values);
            var manifest = new RuntimeCoherentSampleManifest(new RuntimeCoherentSampleIdentity(_stream, sequence), new RuntimeCoherentSampleBoundary(7, 8, 9, sequence), baseline == null ? new RuntimeCoherentSampleBase(RuntimeCoherentSampleEncoding.Absolute) : new RuntimeCoherentSampleBase(RuntimeCoherentSampleEncoding.Delta, baseline.Frame.Manifest.Sample, baseline.Frame.Manifest.ManifestHash), _profile, hash, proofHash ?? new string('c', 64), new[] { new RuntimeCoherentStoreDependency(_store, sequence) }, objects, values.Select(value => value.Slot).ToArray(), Array.Empty<RuntimeCoherentDependency>());
            Assert.That(_server.TryStoreDecoded(manifest, map, values, out var lease), Is.EqualTo(RuntimeTemporalHistoryResult.Success));
            return lease;
        }

        private RuntimeCoherentSampleReferenceMap References(RuntimeCoherentSampleManifest manifest, uint epoch) => new(new[] { new RuntimeCoherentStoreEpoch(_store, epoch) }, manifest.Objects, manifest.Dependencies);
        private RuntimeInputConsumptionAtomTestCommand Atom(int value) => new() { Cell = new Vector2Int(value, 2), Grid = new int2(3, 4), Hash = new Hash128(5, 6, 7, 8), Motion = new float2(value, value + 1) };

        private static byte[] RewriteEnvelope(byte[] encoded, byte[] manifest = null, byte[] values = null)
        {
            var reader = new CanonicalPatchBinaryReader(encoded);
            reader.ReadUInt32(); reader.ReadUInt32();
            var originalManifest = reader.ReadBytes(); var originalValues = reader.ReadBytes(); var proofs = reader.ReadBytes();
            reader.RequireEnd();
            using var writer = new CanonicalPatchBinaryWriter();
            writer.WriteUInt32(RuntimeCoherentSampleCodec.FORMAT_MAGIC); writer.WriteUInt32(RuntimeCoherentSampleCodec.FORMAT_VERSION); writer.WriteBytes(manifest ?? originalManifest); writer.WriteBytes(values ?? originalValues); writer.WriteBytes(proofs);
            return writer.ToArray();
        }

        private byte[] RewriteAbsoluteMetadata(byte[] encoded, Action<byte[], int, int> rewrite)
        {
            var outer = new CanonicalPatchBinaryReader(encoded);
            outer.ReadUInt32(); outer.ReadUInt32();
            var manifest = outer.ReadBytes(); var values = outer.ReadBytes(); var proofs = outer.ReadBytes();
            var reader = new CanonicalPatchBinaryReader(manifest);
            new RuntimeCoherentSampleManifestCodec(_registry, _profiles).ReadHeader(reader);
            var stores = reader.ReadInt32();
            for (var i = 0; i < stores; i++)
            {
                Assert.That(reader.ReadByte(), Is.EqualTo(1));
                reader.ReadString(); reader.ReadUInt32(); reader.ReadUInt64();
            }
            var count = reader.ReadInt32();
            var objectRecords = reader.Position;
            for (var i = 0; i < count; i++)
            {
                Assert.That(reader.ReadByte(), Is.EqualTo(1));
                reader.ReadInt32(); reader.ReadInt64(); reader.ReadUInt64(); reader.ReadByte();
            }
            reader.ReadInt32();
            rewrite(manifest, objectRecords, reader.Position);
            using var writer = new CanonicalPatchBinaryWriter();
            writer.WriteUInt32(RuntimeCoherentSampleCodec.FORMAT_MAGIC); writer.WriteUInt32(RuntimeCoherentSampleCodec.FORMAT_VERSION); writer.WriteBytes(manifest); writer.WriteBytes(values); writer.WriteBytes(proofs);
            return writer.ToArray();
        }

        private ComponentPatchKind[] ValuePatchKinds(byte[] encoded)
        {
            var reader = new CanonicalPatchBinaryReader(encoded);
            reader.ReadUInt32(); reader.ReadUInt32(); reader.ReadBytesReader(RuntimeCoherentSampleManifestCodec.MAX_MANIFEST_BYTES, "manifest");
            var values = reader.ReadBytesReader(RuntimeCoherentSampleCodec.MAX_ENCODED_BYTES, "values");
            var result = new List<ComponentPatchKind>();
            var count = values.ReadInt32();
            var codec = new RuntimeObjectPatchNetworkCodec(_registry);
            for (var i = 0; i < count; i++)
            {
                values.ReadInt32(); values.ReadInt64(); values.ReadUInt32();
                result.Add(codec.Decode(values.ReadBytesReader(RuntimeCoherentSampleCodec.MAX_COMPONENT_BYTES, "component")).Components.Single().Kind);
            }
            return result.ToArray();
        }
    }

    public class RuntimeCoherentSampleAtomEncodeProbe : RuntimeInputConsumptionAtomFixtureGenerated_CommandCodec_1
    {
        public int EncodeCalls;

        protected override void WriteCanonicalTyped(CanonicalPatchBinaryWriter writer, RuntimeInputConsumptionAtomTestCommand value, RuntimePatchCodecContext context)
        {
            EncodeCalls++;
            base.WriteCanonicalTyped(writer, value, context);
        }
    }

    public class RuntimeCoherentSampleReusedPayloadCodec : RuntimeInputConsumptionAtomFixtureGenerated_CommandCodec_1
    {
        private byte[] _shared;

        protected override bool TryBuildCustomPatchTyped(RuntimeInputConsumptionAtomTestCommand baseline, RuntimeInputConsumptionAtomTestCommand current, RuntimePatchCodecContext context, out byte[] payload)
        {
            var encoded = EncodeCanonical(current, context);
            if (_shared == null || _shared.Length != encoded.Length)
                _shared = new byte[encoded.Length];
            Array.Copy(encoded, _shared, encoded.Length);
            payload = _shared;
            return true;
        }

        protected override RuntimeInputConsumptionAtomTestCommand ApplyCustomPatchTyped(RuntimeInputConsumptionAtomTestCommand baseline, byte[] payload, RuntimePatchCodecContext context) => (RuntimeInputConsumptionAtomTestCommand)DecodeCanonical(payload, context);
    }
}
