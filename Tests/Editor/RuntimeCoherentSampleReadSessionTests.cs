using System;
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

namespace DingoGameObjectsCMS.Tests.Editor
{
    public class RuntimeCoherentSampleReadSessionTests
    {
        private readonly List<IDisposable> _owned = new();
        private readonly NetStoreRef _store = new(new FixedString32Bytes("coherent-read-session"), 4);
        private readonly RuntimeCoherentStreamIdentity _stream = new(31, 32, 33, 34);
        private RuntimeTemporalHistoryBudget _serverBudget, _clientBudget;
        private RuntimePatchCodecRegistry _registry;
        private RuntimeCoherentSampleProfile _profile;
        private RuntimeCoherentSampleProfileRegistry _profiles;
        private RuntimeCoherentSampleCache _server, _client;
        private RuntimeCoherentSampleCodec _encoder, _decoder;
        private RuntimeCoherentReadSessionProbe _probe;

        [SetUp]
        public void SetUp()
        {
            _probe = new RuntimeCoherentReadSessionProbe();
            _registry = new RuntimePatchCodecRegistry(RuntimeInputConsumptionAtomFixtureGenerated.CATALOG_HASH);
            _registry.Register(_probe);
            _profile = new RuntimeCoherentSampleProfile("test/read-session", 1, _registry.SchemaHash, "canonical", 1, new string('b', 64), 1);
            _profiles = new RuntimeCoherentSampleProfileRegistry();
            _profiles.Register(_profile);
            _profiles.Seal();
            _serverBudget = new RuntimeTemporalHistoryBudget(64 * 1024 * 1024, 128);
            _clientBudget = new RuntimeTemporalHistoryBudget(64 * 1024 * 1024, 128);
            _server = new RuntimeCoherentSampleCache(_registry, _profile, _stream, _serverBudget, 4, 16);
            _client = new RuntimeCoherentSampleCache(_registry, _profile, _stream, _clientBudget, 4, 16);
            _encoder = new RuntimeCoherentSampleCodec(_registry, _profiles, _server);
            _decoder = new RuntimeCoherentSampleCodec(_registry, _profiles, _client);
        }

        [TearDown]
        public void TearDown()
        {
            _probe.OnRead = null;
            for (var index = _owned.Count - 1; index >= 0; index--)
            {
                _owned[index].Dispose();
            }
            _owned.Clear();
            _client.Dispose();
            _server.Dispose();
            Assert.That(_serverBudget.RetainedBytes, Is.Zero);
            Assert.That(_clientBudget.RetainedBytes, Is.Zero);
            Assert.That(_serverBudget.ActiveReadLeases, Is.Zero);
            Assert.That(_clientBudget.ActiveReadLeases, Is.Zero);
        }

        [Test]
        public void OpenFreezesCallerBytesBeforeMetadataAndValuesArePrepared()
        {
            var source = Frame(10, 10);
            var encoded = _encoder.Encode(source);
            Success(_decoder.TryOpenRead(encoded, out var read));
            Own(read);
            Array.Clear(encoded, 0, encoded.Length);
            Assert.That(read.Header.Sample, Is.EqualTo(source.Frame.Manifest.Sample));
            Success(read.TryPrepare());
            Assert.That(read.InputProofs, Is.Null, "Standalone coherent value envelopes may omit input evidence.");
            Success(read.Decode(References(source.Frame.Manifest, 7), out var decoded));
            Own(decoded);
            Verify(decoded, 10, 7);
            Assert.That(decoded.Frame.Manifest.ManifestHash, Is.EqualTo(source.Frame.Manifest.ManifestHash));
        }

        [Test]
        public void CodecCallbackCannotChangeTheSessionByMutatingOriginalBytes()
        {
            var source = Frame(10, 20);
            var encoded = _encoder.Encode(source);
            Success(_decoder.TryOpenRead(encoded, out var read));
            Own(read);
            Success(read.TryPrepare());
            var callbacks = 0;
            _probe.OnRead = () =>
            {
                callbacks++;
                Array.Clear(encoded, 0, encoded.Length);
            };
            Success(read.Decode(References(source.Frame.Manifest, 9), out var decoded));
            Own(decoded);
            Assert.That(callbacks, Is.EqualTo(2));
            Verify(decoded, 20, 9);
            Assert.That(read.Manifest.ManifestHash, Is.EqualTo(source.Frame.Manifest.ManifestHash));
        }

        [Test]
        public void RepeatedDecodeUsesFreshValueCursorsAndIndependentCopies()
        {
            var proofs = new RuntimeCoherentSampleInputProofSet(new RuntimeCoherentSampleIdentity(_stream, 10), Boundary(10), Array.Empty<RuntimeTickInputConsumptionProof>());
            var source = Frame(10, 30, proofHash: proofs.ProofHash);
            Success(_decoder.TryOpenRead(_encoder.Encode(source, inputProofs: proofs), out var read));
            Own(read);
            Success(read.TryPrepare());
            var manifest = read.Manifest;
            var inputs = read.InputProofs;
            var preparedBytes = _clientBudget.RetainedBytes;
            Success(read.TryPrepare());
            Assert.That(read.Manifest, Is.SameAs(manifest));
            Assert.That(read.InputProofs, Is.SameAs(inputs));
            Assert.That(_clientBudget.RetainedBytes, Is.EqualTo(preparedBytes));
            Success(read.Decode(References(manifest, 7), out var first));
            Own(first);
            var copy = first.Frame.Copy<RuntimeInputConsumptionAtomTestCommand>(_store, 1);
            copy.Motion = new float2(-1, -2);
            Success(read.Decode(References(manifest, 7), out var second));
            Own(second);
            Assert.That(first, Is.Not.SameAs(second));
            Verify(first, 30, 7);
            Verify(second, 30, 7);
            Assert.That(read.InputProofs.ProofHash, Is.EqualTo(proofs.ProofHash));
        }

        [Test]
        public void RecursiveDecodeOfTheSameSessionReturnsBusyWithoutDisturbingItsOuterDecode()
        {
            var source = Frame(10, 40);
            Success(_decoder.TryOpenRead(_encoder.Encode(source), out var read));
            Own(read);
            Success(read.TryPrepare());
            var references = References(source.Frame.Manifest, 7);
            var callbacks = 0;
            _probe.OnRead = () =>
            {
                callbacks++;
                Assert.That(read.Decode(references, out var nested), Is.EqualTo(RuntimeTemporalHistoryResult.Busy));
                Assert.That(nested, Is.Null);
                Assert.That(read.TryPrepare(), Is.EqualTo(RuntimeTemporalHistoryResult.Busy));
            };
            Success(read.Decode(references, out var decoded));
            Own(decoded);
            Assert.That(callbacks, Is.EqualTo(2));
            Verify(decoded, 40, 7);
        }

        [Test]
        public void DisposeInsideDecodeDefersChargesWhileTheActiveOperationFinishes()
        {
            var source = Frame(10, 50);
            Success(_decoder.TryOpenRead(_encoder.Encode(source), out var read));
            Own(read);
            Success(read.TryPrepare());
            var references = References(source.Frame.Manifest, 7);
            var disposedDuringCallback = false;
            _probe.OnRead = () =>
            {
                _probe.OnRead = null;
                var chargedBeforeDispose = _clientBudget.RetainedBytes;
                read.Dispose();
                Assert.That(read.IsDisposed, Is.True);
                Assert.That(_clientBudget.RetainedBytes, Is.EqualTo(chargedBeforeDispose), "An active read cannot return its parsing workspace to the budget early.");
                Assert.That(read.Decode(references, out var refused), Is.EqualTo(RuntimeTemporalHistoryResult.StaleOwner));
                Assert.That(refused, Is.Null);
                disposedDuringCallback = true;
            };
            Success(read.Decode(references, out var decoded));
            Own(decoded);
            Assert.That(disposedDuringCallback, Is.True);
            Verify(decoded, 50, 7);
            Assert.That(read.Manifest, Is.Null);
            Assert.That(read.Decode(references, out _), Is.EqualTo(RuntimeTemporalHistoryResult.StaleOwner));
            var afterOperation = _clientBudget.RetainedBytes;
            read.Dispose();
            Assert.That(_clientBudget.RetainedBytes, Is.EqualTo(afterOperation));
        }

        [Test]
        public void DeltaRejectsWrongOrReleasedBaseAndOwnsTheCorrectOldBaseAfterPreparation()
        {
            var baseline = Frame(10, 60);
            var target = Frame(11, 61, baseline);
            var newer = Frame(12, 62);
            Success(_decoder.Decode(_encoder.Encode(baseline), References(baseline.Frame.Manifest, 7), null, out var decodedBase));
            Own(decodedBase);
            Success(_decoder.Decode(_encoder.Encode(newer), References(newer.Frame.Manifest, 7), null, out var decodedLatest));
            Own(decodedLatest);
            Success(_decoder.TryOpenRead(_encoder.Encode(target, baseline), out var read));
            Own(read);
            var unpreparedBytes = _clientBudget.RetainedBytes;
            Assert.That(read.TryPrepare(decodedLatest), Is.EqualTo(RuntimeTemporalHistoryResult.BaselineMismatch));
            Assert.That(read.Manifest, Is.Null);
            Assert.That(_clientBudget.RetainedBytes, Is.EqualTo(unpreparedBytes));
            decodedBase.Dispose();
            Assert.That(read.TryPrepare(decodedBase), Is.EqualTo(RuntimeTemporalHistoryResult.HistoryUnavailable));
            Success(_client.TryRead(baseline.Frame.Manifest.Sample, baseline.Frame.Manifest.ManifestHash, out var replacementPin));
            Own(replacementPin);
            Success(read.TryPrepare(replacementPin));
            var preparedManifest = read.Manifest;
            Assert.That(read.TryPrepare(decodedLatest), Is.EqualTo(RuntimeTemporalHistoryResult.BaselineMismatch));
            Assert.That(read.Manifest, Is.SameAs(preparedManifest));
            replacementPin.Dispose();
            Success(read.Decode(References(target.Frame.Manifest, 9), out var decoded));
            Own(decoded);
            Verify(decoded, 61, 9);
            Verify(decodedLatest, 62, 7);
        }

        [Test]
        public void AThrowingCodecAfterOneDecodedValueReleasesOnlyItsAttemptWorkspace()
        {
            var source = Frame(10, 70);
            Success(_decoder.TryOpenRead(_encoder.Encode(source), out var read));
            Own(read);
            Success(read.TryPrepare());
            var preparedBytes = _clientBudget.RetainedBytes;
            var calls = 0;
            _probe.OnRead = () =>
            {
                if (++calls == 2)
                    throw new InvalidOperationException("Injected second component read failure.");
            };
            Assert.Throws<FormatException>(() => read.Decode(References(source.Frame.Manifest, 7), out _));
            Assert.That(calls, Is.EqualTo(2));
            Assert.That(_client.IndexedCount, Is.Zero);
            Assert.That(_clientBudget.RetainedBytes, Is.EqualTo(preparedBytes));
            _probe.OnRead = null;
            Success(read.Decode(References(source.Frame.Manifest, 7), out var retried));
            Own(retried);
            Verify(retried, 70, 7);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void MalformedManifestOrProofPreparationClosesTheSessionAndReleasesItsCharges(bool corruptProof)
        {
            var identity = new RuntimeCoherentSampleIdentity(_stream, 10);
            var proofs = new RuntimeCoherentSampleInputProofSet(identity, Boundary(10), Array.Empty<RuntimeTickInputConsumptionProof>());
            var source = Frame(10, 80, proofHash: proofs.ProofHash);
            var encoded = Rewrite(_encoder.Encode(source, inputProofs: proofs), (manifest, values, body) =>
            {
                if (corruptProof)
                    body[0] ^= 0x80;
                else
                    manifest = manifest.Concat(new byte[] { 0 }).ToArray();
                return (manifest, values, body);
            });
            var beforeOpen = _clientBudget.RetainedBytes;
            Success(_decoder.TryOpenRead(encoded, out var read));
            Own(read);
            Assert.Throws<FormatException>(() => read.TryPrepare());
            Assert.That(read.IsDisposed, Is.True);
            Assert.That(_clientBudget.RetainedBytes, Is.EqualTo(beforeOpen));
            Assert.That(_client.IndexedCount, Is.Zero);
            Assert.That(read.TryPrepare(), Is.EqualTo(RuntimeTemporalHistoryResult.StaleOwner));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void AssemblyOuterIdentityOrManifestMismatchCannotOpenAReadSession(bool wrongSample)
        {
            var source = Frame(10, 90);
            var manifest = source.Frame.Manifest;
            var completed = Assemble(_encoder.Encode(source), wrongSample ? new RuntimeCoherentSampleIdentity(_stream, 20) : manifest.Sample, wrongSample ? manifest.ManifestHash : new string('d', 64));
            var beforeOpen = _clientBudget.RetainedBytes;
            Assert.That(_decoder.TryOpenRead(completed, out var read), Is.EqualTo(RuntimeTemporalHistoryResult.BaselineMismatch));
            Assert.That(read, Is.Null);
            Assert.That(_clientBudget.RetainedBytes, Is.EqualTo(beforeOpen));
            Assert.That(completed.IsReleased, Is.False);
            Assert.That(_client.IndexedCount, Is.Zero);
        }

        [Test]
        public void AssemblyCanBeReleasedAfterOpeningWithoutReleasingTheSessionCopy()
        {
            var source = Frame(10, 100);
            var manifest = source.Frame.Manifest;
            var completed = Assemble(_encoder.Encode(source), manifest.Sample, manifest.ManifestHash);
            Success(_decoder.TryOpenRead(completed, out var read));
            Own(read);
            completed.Dispose();
            Success(read.TryPrepare());
            Success(read.Decode(References(manifest, 9), out var decoded));
            Own(decoded);
            Verify(decoded, 100, 9);
        }

        [Test]
        public void RefusedOpenReservationLeavesNoReadOrLeaseBehind()
        {
            var source = Frame(10, 110);
            var encoded = _encoder.Encode(source);
            var budget = new RuntimeTemporalHistoryBudget(RuntimeCoherentSampleCache.OWNER_BYTES, 1);
            using (var cache = new RuntimeCoherentSampleCache(_registry, _profile, _stream, budget, 1, 1))
            {
                var codec = new RuntimeCoherentSampleCodec(_registry, _profiles, cache);
                Assert.That(codec.TryOpenRead(encoded, out var read), Is.EqualTo(RuntimeTemporalHistoryResult.BudgetExceeded));
                Assert.That(read, Is.Null);
                Assert.That(budget.RetainedBytes, Is.EqualTo(RuntimeCoherentSampleCache.OWNER_BYTES));
                Assert.That(budget.ActiveReadLeases, Is.Zero);
            }
            Assert.That(budget.RetainedBytes, Is.Zero);
        }

        private RuntimeCoherentSampleLease Frame(ulong sequence, int value, RuntimeCoherentSampleLease baseline = null, string proofHash = null)
        {
            var objects = new[] { new RuntimeCoherentObjectPresence(_store, 1, 1, RuntimeCoherentPresence.Present), new RuntimeCoherentObjectPresence(_store, 2, 1, RuntimeCoherentPresence.Present) };
            var values = objects.Select(item => new RuntimeCoherentSampleValue(new RuntimeCoherentComponentPresence(_store, item.ObjectId, 1, 1, RuntimeCoherentPresence.Present), new RuntimeComponentValueSnapshot(_registry, new RuntimeInputConsumptionAtomTestCommand { Grid = new int2(value + (int)item.ObjectId, 2), Motion = new float2(value, value + 1), Target = new RuntimeInstance { StoreId = _store.StoreId, Id = 2, Epoch = 1 } }))).ToArray();
            var references = new RuntimeCoherentSampleReferenceMap(new[] { new RuntimeCoherentStoreEpoch(_store, 1) }, objects, Array.Empty<RuntimeCoherentDependency>());
            var hash = RuntimeCoherentSampleStateCanonical.CalculateHash(_registry, references.Context, objects, values);
            var sampleBase = baseline == null ? new RuntimeCoherentSampleBase(RuntimeCoherentSampleEncoding.Absolute) : new RuntimeCoherentSampleBase(RuntimeCoherentSampleEncoding.Delta, baseline.Frame.Manifest.Sample, baseline.Frame.Manifest.ManifestHash);
            var manifest = new RuntimeCoherentSampleManifest(new RuntimeCoherentSampleIdentity(_stream, sequence), Boundary(sequence), sampleBase, _profile, hash, proofHash ?? new string('c', 64), new[] { new RuntimeCoherentStoreDependency(_store, sequence) }, objects, values.Select(item => item.Slot).ToArray(), Array.Empty<RuntimeCoherentDependency>());
            Success(_server.TryStoreDecoded(manifest, references, values, out var frame));
            return Own(frame);
        }

        private RuntimeCoherentSampleAssemblyLease Assemble(byte[] encoded, RuntimeCoherentSampleIdentity identity, string manifestHash)
        {
            var assembler = Own(new RuntimeCoherentSampleAssembler(_stream, _clientBudget, new RuntimeCoherentSampleAssemblyLimits(4, 4, 1024 * 1024, 1024, 10)));
            RuntimeCoherentSampleAssemblyLease completed = null;
            foreach (var fragment in RuntimeCoherentSampleFragmenter.Split(identity, manifestHash, encoded, 512))
            {
                var result = assembler.Receive(fragment, 0, out var lease);
                Assert.That(result, Is.EqualTo(lease == null ? RuntimeCoherentSampleAssemblyResult.Staged : RuntimeCoherentSampleAssemblyResult.Complete));
                if (lease != null)
                    completed = lease;
            }
            Assert.That(completed, Is.Not.Null);
            return Own(completed);
        }

        private void Verify(RuntimeCoherentSampleLease decoded, int value, uint epoch)
        {
            for (var id = 1; id <= 2; id++)
            {
                var copy = decoded.Frame.Copy<RuntimeInputConsumptionAtomTestCommand>(_store, id);
                Assert.That(copy.Grid, Is.EqualTo(new int2(value + id, 2)));
                Assert.That(copy.Motion, Is.EqualTo(new float2(value, value + 1)));
                Assert.That(copy.Target.Id, Is.EqualTo(2));
                Assert.That(copy.Target.Epoch, Is.EqualTo(epoch));
            }
        }

        private RuntimeCoherentSampleReferenceMap References(RuntimeCoherentSampleManifest manifest, uint epoch) => new(new[] { new RuntimeCoherentStoreEpoch(_store, epoch) }, manifest.Objects, manifest.Dependencies);
        private RuntimeCoherentSampleBoundary Boundary(ulong tick) => new(7, 8, 9, tick);
        private T Own<T>(T item) where T : IDisposable { _owned.Add(item); return item; }
        private static void Success(RuntimeTemporalHistoryResult result) => Assert.That(result, Is.EqualTo(RuntimeTemporalHistoryResult.Success));

        private static byte[] Rewrite(byte[] encoded, Func<byte[], byte[], byte[], (byte[] Manifest, byte[] Values, byte[] Proofs)> rewrite)
        {
            var reader = new CanonicalPatchBinaryReader(encoded);
            var magic = reader.ReadUInt32();
            var version = reader.ReadUInt32();
            var changed = rewrite(reader.ReadBytes(), reader.ReadBytes(), reader.ReadBytes());
            using var writer = new CanonicalPatchBinaryWriter();
            writer.WriteUInt32(magic); writer.WriteUInt32(version); writer.WriteBytes(changed.Manifest); writer.WriteBytes(changed.Values); writer.WriteBytes(changed.Proofs);
            return writer.ToArray();
        }
    }

    public class RuntimeCoherentReadSessionProbe : RuntimeInputConsumptionAtomFixtureGenerated_CommandCodec_1
    {
        public Action OnRead;
        protected override RuntimeInputConsumptionAtomTestCommand ReadCanonicalTyped(CanonicalPatchBinaryReader reader, RuntimePatchCodecContext context)
        {
            var value = base.ReadCanonicalTyped(reader, context);
            OnRead?.Invoke();
            return value;
        }
    }
}
