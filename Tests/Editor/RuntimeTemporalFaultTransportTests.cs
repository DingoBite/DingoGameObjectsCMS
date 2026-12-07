#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using DingoGameObjectsCMS.Protocol;
using DingoGameObjectsCMS.Transport;
using DingoGameObjectsCMS.RuntimeObjects.Temporal;
using NUnit.Framework;

namespace DingoGameObjectsCMS.Tests.Editor
{
    public class RuntimeTemporalFaultTransportTests
    {
        [Test]
        public void QueuedWovenBytesAndActualSingleMessageBatchSizesRemainOwnedAfterRawSourceMutation()
        {
            var transport = new RuntimeTemporalFaultTransport();
            var received = new List<ulong>();
            transport.Register<RtSessionReady>(RuntimeTemporalFaultDirection.ClientToServer, message => received.Add(message.SessionId));
            var bytes = RuntimeTemporalFaultWire.Pack(new RtSessionReady { SessionId = 17 });
            var record = transport.InjectRaw(RuntimeTemporalFaultDirection.ClientToServer, RuntimeTransportDelivery.ReliableOrdered, bytes, 3);
            var expected = (byte[])bytes.Clone();
            Array.Clear(bytes, 0, bytes.Length);
            var copy = record.CopyWovenBytes();
            Array.Clear(copy, 0, copy.Length);
            CollectionAssert.AreEqual(expected, record.CopyWovenBytes());
            Assert.That(received, Is.Empty);
            Assert.That(transport.AdvanceTo(2), Is.Zero);
            Assert.That(transport.AdvanceTo(3), Is.EqualTo(1));
            Assert.That(received, Is.EqualTo(new ulong[] { 17 }));
            Assert.That(record.IsAdversarial, Is.True);
            Assert.That(record.WovenBytes, Is.EqualTo(expected.Length));
            Assert.That(record.BatchedBytes, Is.EqualTo(expected.Length));
            Assert.That(transport.QueuedBytes, Is.Zero);
            Assert.That(transport.Deliveries[0].DeliveredStep, Is.EqualTo(3));
            Assert.That(transport.DeliveredBatchedBytes, Is.EqualTo(record.BatchedBytes));
            Assert.That(transport.AdversarialPackets, Is.EqualTo(1));
            Assert.That(transport.OfferedPackets, Is.Zero, "Adversarial injections are not ordinary transport offers.");
        }

        [Test]
        public void ExplicitLossReorderAndDuplicateScheduleIsReproducibleAndMeasuresEachDatagram()
        {
            var first = RunFaultTrace();
            var second = RunFaultTrace();
            CollectionAssert.AreEqual(first, second);
            CollectionAssert.AreEqual(new ulong[] { 3, 3, 2 }, first);
        }

        [Test]
        public void ReliableControlsKeepFifoAcrossTypesWhileDirectionsAndUnreliableRemainIndependent()
        {
            var transport = new RuntimeTemporalFaultTransport(info => new RuntimeTemporalFaultDecision(delaySteps: info.Ordinal == 1 ? 5 : 0));
            var received = new List<string>();
            transport.Register<RtSessionReady>(RuntimeTemporalFaultDirection.ClientToServer, message => received.Add("ready:" + message.SessionId));
            transport.Register<RtCoherentSampleRetired>(RuntimeTemporalFaultDirection.ClientToServer, _ => received.Add("close"));
            transport.Register<RtSessionReady>(RuntimeTemporalFaultDirection.ServerToClient, message => received.Add("reverse:" + message.SessionId));
            transport.Offer(RuntimeTemporalFaultDirection.ClientToServer, RuntimeTransportDelivery.ReliableOrdered, new RtSessionReady { SessionId = 1 });
            var close = transport.Offer(RuntimeTemporalFaultDirection.ClientToServer, RuntimeTransportDelivery.ReliableOrdered, new RtCoherentSampleRetired { Stream = Stream(), Reason = RuntimeCoherentSampleRetirementReason.OwnerRetired });
            transport.Offer(RuntimeTemporalFaultDirection.ServerToClient, RuntimeTransportDelivery.ReliableOrdered, new RtSessionReady { SessionId = 2 });
            transport.Offer(RuntimeTemporalFaultDirection.ClientToServer, RuntimeTransportDelivery.Unreliable, new RtSessionReady { SessionId = 3 });
            Assert.That(close.DueStep, Is.EqualTo(5));
            Assert.That(transport.AdvanceTo(0), Is.EqualTo(2));
            Assert.That(received, Is.EqualTo(new[] { "reverse:2", "ready:3" }));
            Assert.That(transport.AdvanceTo(5), Is.EqualTo(2));
            Assert.That(received, Is.EqualTo(new[] { "reverse:2", "ready:3", "ready:1", "close" }));
            Assert.That(transport.AdvanceTo(6), Is.Zero);
        }

        [TestCase("drop")]
        [TestCase("duplicate")]
        [TestCase("corrupt")]
        public void OrdinaryReliableFaultsCannotFabricateLossDuplicationOrCorruption(string fault)
        {
            var transport = new RuntimeTemporalFaultTransport(_ => fault == "drop" ? new RuntimeTemporalFaultDecision(drop: true) : fault == "duplicate" ? new RuntimeTemporalFaultDecision(duplicateCount: 1) : new RuntimeTemporalFaultDecision(corruptXor: 1));
            Assert.Throws<ArgumentException>(() => transport.Offer(RuntimeTemporalFaultDirection.ClientToServer, RuntimeTransportDelivery.ReliableOrdered, new RtSessionReady { SessionId = 1 }));
            Assert.That(transport.Records, Is.Empty);
            Assert.That(transport.OfferedPackets, Is.Zero);
            Assert.That(transport.QueuedPackets, Is.Zero);
        }

        [Test]
        public void CorruptedCoherentPayloadCrossesTheWovenBoundaryButCannotCompleteIntegrityAssembly()
        {
            var fragments = RuntimeCoherentSampleFragmenter.Split(new RuntimeCoherentSampleIdentity(Stream(), 1), Hash(), new byte[] { 1, 2, 3 }, 3);
            var message = new RtCoherentSampleFragment { Value = fragments[0] };
            var bytes = RuntimeTemporalFaultWire.Pack(message);
            var transport = new RuntimeTemporalFaultTransport(_ => new RuntimeTemporalFaultDecision(corruptByteOffset: bytes.Length - 1, corruptXor: 0x80));
            var budget = new RuntimeTemporalHistoryBudget(100_000, 8);
            using (var assembler = new RuntimeCoherentSampleAssembler(Stream(), budget, new RuntimeCoherentSampleAssemblyLimits(4, 2, 10_000, 16, 5)))
            {
                var result = RuntimeCoherentSampleAssemblyResult.Staged;
                transport.Register<RtCoherentSampleFragment>(RuntimeTemporalFaultDirection.ServerToClient, value =>
                {
                    result = assembler.Receive(value.Value, 0, out var lease);
                    Assert.That(lease, Is.Null);
                });
                transport.Offer(RuntimeTemporalFaultDirection.ServerToClient, RuntimeTransportDelivery.Unreliable, message);
                Assert.That(transport.AdvanceTo(0), Is.EqualTo(1));
                Assert.That(result, Is.EqualTo(RuntimeCoherentSampleAssemblyResult.Conflict));
                Assert.That(transport.CorruptedPackets, Is.EqualTo(1));
                Assert.That(transport.MalformedPackets, Is.Zero, "The valid woven fragment failed its whole-sample hash, not its framing.");
                Assert.That(transport.Records[0].IsCorrupted, Is.True);
                Assert.That(fragments[0].CopyPayload(), Is.EqualTo(new byte[] { 1, 2, 3 }));
            }
            Assert.That(budget.RetainedBytes, Is.Zero);
            Assert.That(budget.ActiveReadLeases, Is.Zero);
        }

        [Test]
        public void RepliesAndRecursivePumpsCannotCollapseTheExplicitQueuedBoundary()
        {
            var transport = new RuntimeTemporalFaultTransport();
            var received = new List<ulong>();
            transport.Register<RtSessionReady>(RuntimeTemporalFaultDirection.ClientToServer, value =>
            {
                received.Add(value.SessionId);
                Assert.Throws<InvalidOperationException>(() => transport.AdvanceTo(0));
                transport.Offer(RuntimeTemporalFaultDirection.ServerToClient, RuntimeTransportDelivery.ReliableOrdered, value);
            });
            transport.Register<RtSessionReady>(RuntimeTemporalFaultDirection.ServerToClient, value => received.Add(value.SessionId + 10));
            transport.Offer(RuntimeTemporalFaultDirection.ClientToServer, RuntimeTransportDelivery.ReliableOrdered, new RtSessionReady { SessionId = 7 });
            Assert.That(transport.AdvanceTo(0), Is.EqualTo(1));
            Assert.That(received, Is.EqualTo(new ulong[] { 7 }));
            Assert.That(transport.QueuedPackets, Is.EqualTo(1));
            Assert.That(transport.AdvanceTo(0), Is.EqualTo(1));
            Assert.That(received, Is.EqualTo(new ulong[] { 7, 17 }));
            Assert.Throws<ArgumentOutOfRangeException>(() => transport.AdvanceTo(-1));
        }

        [TestCase("packets")]
        [TestCase("bytes")]
        public void QueueExhaustionAdmitsNoPartialDuplicateSetAndDoesNotBecomeSilentPacketLoss(string limit)
        {
            var bytes = RuntimeTemporalFaultWire.Pack(new RtSessionReady { SessionId = 1 }).Length;
            var transport = new RuntimeTemporalFaultTransport(_ => new RuntimeTemporalFaultDecision(duplicateCount: 2), maxQueuedPackets: limit == "packets" ? 2 : 100, maxQueuedBytes: limit == "bytes" ? bytes * 2 : 10_000);
            Assert.Throws<InvalidOperationException>(() => transport.Offer(RuntimeTemporalFaultDirection.ClientToServer, RuntimeTransportDelivery.Unreliable, new RtSessionReady { SessionId = 1 }));
            Assert.That(transport.OfferedPackets, Is.Zero);
            Assert.That(transport.Records, Is.Empty);
            Assert.That(transport.QueuedPackets, Is.Zero);
            Assert.That(transport.QueuedBytes, Is.Zero);
            Assert.That(transport.PeakQueuedBytes, Is.Zero);
            Assert.That(transport.DroppedPackets, Is.Zero);
        }

        [TestCase("packets")]
        [TestCase("bytes")]
        public void DeliveredWireEvidenceHasItsOwnExplicitRetentionBound(string limit)
        {
            var bytes = RuntimeTemporalFaultWire.Pack(new RtSessionReady { SessionId = 1 }).Length;
            var transport = new RuntimeTemporalFaultTransport(maxRecordedPackets: limit == "packets" ? 1 : 100, maxRecordedBytes: limit == "bytes" ? bytes : 10_000);
            transport.Register<RtSessionReady>(RuntimeTemporalFaultDirection.ClientToServer, _ => { });
            transport.Offer(RuntimeTemporalFaultDirection.ClientToServer, RuntimeTransportDelivery.Unreliable, new RtSessionReady { SessionId = 1 });
            transport.AdvanceTo(0);
            Assert.That(transport.QueuedPackets, Is.Zero);
            Assert.Throws<InvalidOperationException>(() => transport.Offer(RuntimeTemporalFaultDirection.ClientToServer, RuntimeTransportDelivery.Unreliable, new RtSessionReady { SessionId = 2 }));
            Assert.That(transport.Records.Count, Is.EqualTo(1));
            Assert.That(transport.RetainedRecordBytes, Is.EqualTo(bytes));
            Assert.That(transport.OfferedPackets, Is.EqualTo(1));
        }

        [Test]
        public void TrailingAndTruncatedRawFramesAreRejectedBeforeEndpointInvocation()
        {
            var transport = new RuntimeTemporalFaultTransport();
            var invoked = 0;
            transport.Register<RtSessionReady>(RuntimeTemporalFaultDirection.ClientToServer, _ => invoked++);
            var original = RuntimeTemporalFaultWire.Pack(new RtSessionReady { SessionId = 1 });
            var trailing = new byte[original.Length + 1];
            Array.Copy(original, trailing, original.Length);
            transport.InjectRaw(RuntimeTemporalFaultDirection.ClientToServer, RuntimeTransportDelivery.ReliableOrdered, trailing, 0);
            Assert.Throws<FormatException>(() => transport.AdvanceTo(0));
            var truncated = new byte[original.Length - 1];
            Array.Copy(original, truncated, truncated.Length);
            transport.InjectRaw(RuntimeTemporalFaultDirection.ClientToServer, RuntimeTransportDelivery.ReliableOrdered, truncated, 0);
            Assert.Throws<EndOfStreamException>(() => transport.AdvanceTo(0));
            Assert.That(invoked, Is.Zero);
            Assert.That(transport.MalformedPackets, Is.EqualTo(2));
            Assert.That(transport.DeliveredPackets, Is.Zero);
            Assert.That(transport.AdversarialPackets, Is.EqualTo(2));
            Assert.That(transport.QueuedBytes, Is.Zero);
        }

        [Test]
        public void EndpointExceptionsRemainDistinctFromWireFailureAndDoNotDiscardOtherQueuedPackets()
        {
            var transport = new RuntimeTemporalFaultTransport();
            var delivered = new List<ulong>();
            transport.Register<RtSessionReady>(RuntimeTemporalFaultDirection.ClientToServer, value =>
            {
                delivered.Add(value.SessionId);
                if (value.SessionId == 1)
                    throw new FormatException("Endpoint error must not be counted as malformed framing.");
            });
            transport.Offer(RuntimeTemporalFaultDirection.ClientToServer, RuntimeTransportDelivery.ReliableOrdered, new RtSessionReady { SessionId = 1 });
            transport.Offer(RuntimeTemporalFaultDirection.ClientToServer, RuntimeTransportDelivery.ReliableOrdered, new RtSessionReady { SessionId = 2 });
            Assert.Throws<FormatException>(() => transport.AdvanceTo(0));
            Assert.That(transport.MalformedPackets, Is.Zero);
            Assert.That(transport.DeliveredPackets, Is.EqualTo(1));
            Assert.That(transport.QueuedPackets, Is.EqualTo(1));
            Assert.That(transport.AdvanceTo(0), Is.EqualTo(1));
            Assert.That(delivered, Is.EqualTo(new ulong[] { 1, 2 }));
        }

        [Test]
        public void UnreliableSingleMessageBatchesMustFitTheExplicitFixturePacketBudget()
        {
            var transport = new RuntimeTemporalFaultTransport(packetBudgetBytes: 100);
            var fragment = RuntimeCoherentSampleFragmenter.Split(new RuntimeCoherentSampleIdentity(Stream(), 1), Hash(), new byte[100], 100)[0];
            Assert.Throws<ArgumentException>(() => transport.Offer(RuntimeTemporalFaultDirection.ServerToClient, RuntimeTransportDelivery.Unreliable, new RtCoherentSampleFragment { Value = fragment }));
            Assert.That(transport.Records, Is.Empty);
            Assert.That(transport.OfferedPackets, Is.Zero);
        }

        [Test]
        public void ExplicitTeardownCancelsEvenTheRemainingPumpSnapshotAndPreservesWireEvidence()
        {
            var transport = new RuntimeTemporalFaultTransport();
            var received = new List<ulong>();
            transport.Register<RtSessionReady>(RuntimeTemporalFaultDirection.ClientToServer, value =>
            {
                received.Add(value.SessionId);
                Assert.That(transport.ClearQueue(), Is.EqualTo(1));
            });
            transport.Offer(RuntimeTemporalFaultDirection.ClientToServer, RuntimeTransportDelivery.ReliableOrdered, new RtSessionReady { SessionId = 1 });
            transport.Offer(RuntimeTemporalFaultDirection.ClientToServer, RuntimeTransportDelivery.ReliableOrdered, new RtSessionReady { SessionId = 2 });
            Assert.That(transport.AdvanceTo(0), Is.EqualTo(1));
            Assert.That(received, Is.EqualTo(new ulong[] { 1 }));
            Assert.That(transport.QueuedPackets, Is.Zero);
            Assert.That(transport.QueuedBytes, Is.Zero);
            Assert.That(transport.ClearedPackets, Is.EqualTo(1));
            Assert.That(transport.Records.Count, Is.EqualTo(2));
            Assert.That(transport.RetainedRecordBytes, Is.GreaterThan(0));
            Assert.That(transport.AdvanceTo(100), Is.Zero);
        }

        private static List<ulong> RunFaultTrace()
        {
            var transport = new RuntimeTemporalFaultTransport(info => info.TypeOrdinal == 1 ? new RuntimeTemporalFaultDecision(drop: true) : info.TypeOrdinal == 2 ? new RuntimeTemporalFaultDecision(delaySteps: 3) : new RuntimeTemporalFaultDecision(delaySteps: 1, duplicateCount: 1, duplicateSpacingSteps: 1));
            var received = new List<ulong>();
            transport.Register<RtSessionReady>(RuntimeTemporalFaultDirection.ClientToServer, message => received.Add(message.SessionId));
            for (ulong value = 1; value <= 3; value++)
            {
                transport.Offer(RuntimeTemporalFaultDirection.ClientToServer, RuntimeTransportDelivery.Unreliable, new RtSessionReady { SessionId = value });
            }
            Assert.That(transport.AdvanceTo(0), Is.Zero);
            Assert.That(transport.AdvanceTo(1), Is.EqualTo(1));
            Assert.That(transport.AdvanceTo(2), Is.EqualTo(1));
            Assert.That(transport.AdvanceTo(3), Is.EqualTo(1));
            Assert.That(transport.AdvanceTo(4), Is.Zero);
            Assert.That(transport.OfferedPackets, Is.EqualTo(3));
            Assert.That(transport.DroppedPackets, Is.EqualTo(1));
            Assert.That(transport.DuplicatedPackets, Is.EqualTo(1));
            Assert.That(transport.ScheduledPackets, Is.EqualTo(3));
            Assert.That(transport.DeliveredPackets, Is.EqualTo(3));
            Assert.That(transport.Records.Count, Is.EqualTo(4));
            Assert.That(transport.PeakQueuedPackets, Is.EqualTo(3));
            Assert.That(transport.PeakQueuedBytes, Is.EqualTo(transport.ScheduledWovenBytes));
            Assert.That(transport.OfferedWovenBytes + transport.Records[3].WovenBytes, Is.EqualTo(transport.ScheduledWovenBytes + transport.DroppedWovenBytes));
            Assert.That(transport.OfferedBatchedBytes + transport.Records[3].BatchedBytes, Is.EqualTo(transport.ScheduledBatchedBytes + transport.DroppedBatchedBytes));
            Assert.That(transport.QueuedPackets, Is.Zero);
            Assert.That(transport.QueuedBytes, Is.Zero);
            return received;
        }

        private static RuntimeCoherentStreamIdentity Stream() => new(7, 8, 9, 10);
        private static string Hash() => new('a', 64);
    }
}
#endif
