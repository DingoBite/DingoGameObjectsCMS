using System;
using System.Collections.Generic;
using System.Linq;
using DingoGameObjectsCMS.AssetLibrary;
using DingoGameObjectsCMS.Protocol;
using DingoGameObjectsCMS.RuntimeObjects;
using DingoGameObjectsCMS.RuntimeObjects.Commands;
using DingoGameObjectsCMS.RuntimeObjects.Objects;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;
using DingoGameObjectsCMS.RuntimeObjects.Replay;
using DingoGameObjectsCMS.RuntimeObjects.Stores;
using DingoGameObjectsCMS.Sessions;
using DingoGameObjectsCMS.Stores;
using DingoGameObjectsCMS.Tests.Fixtures;
using NUnit.Framework;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Scripting.APIUpdating;

namespace DingoGameObjectsCMS.Tests.Editor
{
    [MovedFrom(true, sourceAssembly: "Assembly-CSharp-Editor")]
    public class RuntimeCommandJournalNetworkTestCommand : GameRuntimeComponent, ICommandLogic
    {
        public static int ExecutionCount;
        public static bool ThrowOnExecute;

        public int Value;

        public void Execute(GameRuntimeCommand command)
        {
            if (ThrowOnExecute)
            {
                throw new InvalidOperationException(
                    "Expected journal apply failure.");
            }

            ExecutionCount++;
            Value++;
        }
    }

    public class RuntimeCommandJournalNetworkTests
    {
        private sealed class RecordingRestoreTransaction :
            IRuntimeCheckpointStageRestoreTransaction
        {
            public bool IsCommitted { get; private set; }
            public bool IsPrepared { get; private set; }
            public bool IsDisposed { get; private set; }
            public bool ThrowOnPrepare { get; set; }

            public void PrepareCommit()
            {
                if (IsDisposed)
                    throw new ObjectDisposedException(nameof(RecordingRestoreTransaction));
                if (ThrowOnPrepare)
                {
                    throw new InvalidOperationException(
                        "Expected project checkpoint commit preparation failure.");
                }
                IsPrepared = true;
            }

            public void Commit()
            {
                if (IsDisposed)
                    throw new ObjectDisposedException(nameof(RecordingRestoreTransaction));
                if (!IsPrepared)
                    throw new InvalidOperationException("Restore transaction was not prepared.");
                IsCommitted = true;
            }

            public void Dispose()
            {
                IsDisposed = true;
            }
        }

        private const uint COMMAND_TYPE_ID = 4301;
        private const string CHECKPOINT_HASH =
            "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        private const string NEXT_CHECKPOINT_HASH =
            "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
        private const string THIRD_CHECKPOINT_HASH =
            "cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc";

        private RuntimeSessionTestScope _scope;
        private RuntimeSessionContext _replica;

        [SetUp]
        public void SetUp()
        {
            RuntimeCommandJournalNetworkTestCommand.ExecutionCount = 0;
            RuntimeCommandJournalNetworkTestCommand.ThrowOnExecute = false;
            _scope = new RuntimeSessionTestScope(RuntimeExecutionRole.ServerAuthoritative, label: nameof(RuntimeCommandJournalNetworkTests), preserveInstalledRuntimeTypes: true);
            _replica = _scope.AddPeer(RuntimeExecutionRole.ClientReplica, "Command journal replica");
        }

        [TearDown]
        public void TearDown()
        {
            _scope?.Dispose();
            _scope = null;
            _replica = null;
        }

        [Test]
        public void Handshake_RejectsMismatchedProtocolVersion()
        {
            var expected = CreateDescriptor(RuntimeProtocol.VERSION);
            var actual = CreateDescriptor((ushort)(RuntimeProtocol.VERSION + 1));

            Assert.That(RuntimeProtocol.VERSION, Is.EqualTo(10));
            Assert.That(
                RuntimeSessionDescriptorValidator.Validate(expected, actual),
                Is.EqualTo(RuntimeProtocolRejectCode.ProtocolVersionMismatch));
        }

        [Test]
        public void BaselineChunks_CarryOneCheckpointBoundaryAndRejectMixedTransfer()
        {
            var store = new NetStoreRef(
                new FixedString32Bytes("map"),
                1);
            var boundary = new RuntimeCheckpointBoundary(
                "world",
                10,
                7,
                CHECKPOINT_HASH);
            var chunks = RuntimeBaselineChunker.Split(
                1,
                store,
                1,
                1,
                0,
                new byte[RuntimeProtocol.BASELINE_CHUNK_BYTES + 1],
                boundary);
            var assembler = new RuntimeBaselineChunkAssembler();

            Assert.That(chunks.Count, Is.EqualTo(2));
            Assert.That(chunks[0].CheckpointGroupId, Is.EqualTo("world"));
            Assert.That(chunks[0].CompletedTick, Is.EqualTo(10));
            Assert.That(chunks[0].JournalCursor, Is.EqualTo(7));
            Assert.That(chunks[0].CheckpointHash, Is.EqualTo(CHECKPOINT_HASH));
            Assert.That(
                assembler.Accept(chunks[0], 0d, out _),
                Is.EqualTo(RuntimeBaselineChunkResult.Accepted));

            var conflicting = chunks[1];
            conflicting.CheckpointHash =
                "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
            Assert.That(
                assembler.Accept(conflicting, 0d, out _),
                Is.EqualTo(RuntimeBaselineChunkResult.ConflictingTransfer));
        }

        [Test]
        public void ClientCoordinator_RetiredOwnerPreservesReplacementOutboundDispatcher()
        {
            var store = new NetStoreRef(new FixedString32Bytes("map"), 1);
            var fixture = CreateProtocolFixture(store);
            var bus = CreateBus();
            RuntimeProtocolContext CreateContext(RuntimeSessionContext owner) => new RuntimeProtocolContext(
                RuntimeSessionClientExpectation.FromServerTemplate(fixture.Manifest),
                fixture.AssetCatalog, fixture.AssetLock, fixture.Templates, fixture.PatchCodecs,
                fixture.Policies, owner.World, fixture.Streams, commandsBus: bus,
                commandEncoder: (GameRuntimeCommand encodedCommand, in RuntimeExecutionState encodedAuthority, ulong sequence, out RuntimeCommandEnvelope envelope) =>
                {
                    envelope = new RuntimeCommandEnvelope
                    {
                        CommandTypeId = COMMAND_TYPE_ID,
                        ClientSequence = sequence,
                        ExpectedStoreGeneration = store.StoreGeneration,
                        Payload = BitConverter.GetBytes(encodedCommand.Get<RuntimeCommandJournalNetworkTestCommand>().Value),
                    };
                    return true;
                }, life: owner.CurrentLife);
            var retiredPackets = new List<RuntimeCommandEnvelope>();
            var currentPackets = new List<RuntimeCommandEnvelope>();
            var retiredReplica = _scope.AddPeer(RuntimeExecutionRole.ClientReplica, "Retired command dispatcher");
            using var retired = new RuntimeProtocolClientCoordinator(CreateContext(retiredReplica),
                new RuntimeProtocolClientOutput((_, _) => { }, _ => { }, (_, _) => { }, _ => { }, _ => { }, retiredPackets.Add), 41);
            using var current = new RuntimeProtocolClientCoordinator(CreateContext(_replica),
                new RuntimeProtocolClientOutput((_, _) => { }, _ => { }, (_, _) => { }, _ => { }, _ => { }, currentPackets.Add), 42);
            var session = BeginClientSession(current, fixture, 43);
            var baseline = SendBaseline(current, fixture, session.SessionId, store, 1, 1, null);
            Assert.That(baseline.Kind, Is.EqualTo(RuntimeClientReceiveResultKind.BaselineApplied));
            Assert.That(current.IsReplicaReady, Is.True);

            retired.Dispose();
            Assert.That(bus.HasOutboundDispatcher, Is.True);
            var command = new GameRuntimeCommand();
            command.AddOrReplace(new RuntimeCommandJournalNetworkTestCommand { Value = 42 });
            var authority = new RuntimeExecutionState(RuntimeExecutionPhase.ClientReplicaReady, RuntimeExecutionRole.ClientReplica,
                StoreRealm.Client, StoreRealm.Client, false, true);
            bus.Dispatch(command, in authority);
            retired.Dispose();
            bus.Dispatch(command, in authority);
            Assert.That(retiredPackets, Is.Empty);
            Assert.That(currentPackets.Select(packet => packet.ClientSequence), Is.EqualTo(new ulong[] { 1, 2 }));
            Assert.That(currentPackets.All(packet => packet.CommandTypeId == COMMAND_TYPE_ID
                && packet.ExpectedStoreGeneration == store.StoreGeneration && BitConverter.ToInt32(packet.Payload, 0) == 42), Is.True);
            Assert.That(bus.QueuedCount, Is.Zero);

            current.Dispose();
            Assert.That(bus.HasOutboundDispatcher, Is.False);
            Assert.Throws<InvalidOperationException>(() => bus.Dispatch(command, in authority));
        }

        [Test]
        public void ClientCoordinator_CommitsCheckpointBeforeStoppingConsumersFromStorePublication()
        {
            var context = _replica;
            var life = context.CurrentLife;
            var store = new NetStoreRef(new FixedString32Bytes("checkpoint-stop-slice"), 1);
            var fixture = CreateProtocolFixture(store);
            var recovery = CreateRecoveryCheckpoint("world", 5, 0, new byte[] { 1, 2, 3 });
            var transaction = new RecordingRestoreTransaction();
            var acknowledged = 0;
            var released = false;
            var observerCalled = false;
            var readyChanges = new List<bool>();
            life.TryAddCleanup(() =>
            {
                Assert.That(transaction.IsCommitted, Is.True);
                Assert.That(transaction.IsDisposed, Is.True);
                released = true;
            });
            context.Stores.StoreLifecycleChanged += change =>
            {
                if (change.Kind != RuntimeStoreLifecycleKind.Registered)
                    return;
                observerCalled = true;
                Assert.That(transaction.IsPrepared, Is.True);
                Assert.That(transaction.IsCommitted, Is.False);
                life.StopConsumers();
                Assert.That(life.IsCurrent, Is.False);
                Assert.That(life.CancellationToken.IsCancellationRequested, Is.False);
            };

            using var coordinator = new RuntimeProtocolClientCoordinator(
                fixture.CreateClientContext(CreateBus(), new RuntimeCommandJournalScope(store.StoreId), _ => { },
                    (_, _, staged) =>
                    {
                        Assert.That(staged.Count, Is.EqualTo(1));
                        Assert.That(context.Stores.GetRuntimeStore(store.StoreId, StoreRealm.Client), Is.Null);
                        return transaction;
                    }),
                new RuntimeProtocolClientOutput((_, _) => { }, _ => { }, (_, _) => Assert.Fail("Stopped replica sent a rejection."),
                    _ => acknowledged++, _ => Assert.Fail("Stopped replica requested a resync."), _ => { }, _ => { }),
                clientNonce: 23);
            coordinator.ReplicaReadyChanged += readyChanges.Add;

            var handshake = BeginClientSession(coordinator, fixture, sessionId: 37);
            SendBaseline(coordinator, fixture, handshake.SessionId, store, baselineId: 1, deliverySequence: 1, recovery.Boundary);
            foreach (var chunk in RuntimeCheckpointChunker.Split(handshake.SessionId, recovery))
                coordinator.ReceiveCheckpointChunk(chunk, nowSeconds: 1);

            Assert.That(observerCalled, Is.True);
            Assert.That(transaction.IsCommitted && transaction.IsDisposed, Is.True);
            Assert.That(life.CancellationToken.IsCancellationRequested && released, Is.True);
            Assert.That(acknowledged, Is.Zero);
            Assert.That(readyChanges.Contains(true), Is.False);
            Assert.That(coordinator.IsReplicaReady, Is.False);
            Assert.That(context.Stores.GetRuntimeStore(store.StoreId, StoreRealm.Client), Is.Not.Null);
        }

        [Test]
        public void ClientCoordinator_RestoresCheckpointWhileStoresAreStagedBeforeJournal()
        {
            var store = new NetStoreRef(
                new FixedString32Bytes("map"),
                1);
            var fixture = CreateProtocolFixture(store);
            var bus = CreateBus();
            var recovery = CreateRecoveryCheckpoint(
                "world",
                completedTick: 5,
                cursor: 0,
                payload: new byte[] { 1, 2, 3 });
            var restoreCalls = 0;
            var playbackCalls = 0;
            RecordingRestoreTransaction restoreTransaction = null;
            using var coordinator =
                new RuntimeProtocolClientCoordinator(
                    fixture.CreateClientContext(
                        bus,
                        new RuntimeCommandJournalScope("map"),
                        _ => playbackCalls++,
                        (world, checkpoint, stagedStores) =>
                        {
                            restoreCalls++;
                            Assert.That(
                                RuntimeReplayHash.ToHex(
                                    checkpoint.OverallHash),
                                Is.EqualTo(
                                    recovery.Boundary.CheckpointHash));
                            Assert.That(stagedStores, Has.Count.EqualTo(1));
                            Assert.That(
                                _replica.Stores.TryGetRuntimeStore(
                                    store.StoreId,
                                    store.StoreGeneration,
                                    StoreRealm.Client,
                                    out _),
                                Is.False,
                                "Checkpoint restore must run while grouped stores are still invisible.");
                            restoreTransaction =
                                new RecordingRestoreTransaction();
                            return restoreTransaction;
                        }),
                    new RuntimeProtocolClientOutput(
                        (_, _) => { },
                        _ => { },
                        (_, _) => { },
                        _ => { },
                        _ => { },
                        _ => { },
                        _ => { }),
                    clientNonce: 23);
            var session = BeginClientSession(
                coordinator,
                fixture,
                sessionId: 35);

            var baselineResult = SendBaseline(
                coordinator,
                fixture,
                session.SessionId,
                store,
                baselineId: 1,
                deliverySequence: 1,
                recovery.Boundary);
            Assert.That(
                baselineResult.Kind,
                Is.EqualTo(RuntimeClientReceiveResultKind.Buffered));
            Assert.That(restoreCalls, Is.Zero);

            var chunks = RuntimeCheckpointChunker.Split(
                session.SessionId,
                recovery);
            RuntimeClientReceiveResult checkpointResult = default;
            for (var i = 0; i < chunks.Count; i++)
            {
                checkpointResult = coordinator.ReceiveCheckpointChunk(
                    chunks[i],
                    nowSeconds: i + 1);
            }

            Assert.That(restoreCalls, Is.EqualTo(1));
            Assert.That(restoreTransaction, Is.Not.Null);
            Assert.That(restoreTransaction.IsPrepared, Is.True);
            Assert.That(restoreTransaction.IsCommitted, Is.True);
            Assert.That(restoreTransaction.IsDisposed, Is.True);
            Assert.That(
                checkpointResult.Kind,
                Is.EqualTo(RuntimeClientReceiveResultKind.Buffered));
            Assert.That(
                _replica.Stores.TryGetRuntimeStore(
                    store.StoreId,
                    store.StoreGeneration,
                    StoreRealm.Client,
                    out _),
                Is.True);
            Assert.That(coordinator.IsReplicaReady, Is.False);

            var journalResult = coordinator.ReceiveJournalBatch(
                new RuntimeCommandJournalBatch(
                    session.SessionId,
                    recovery.Boundary.GroupId,
                    recovery.Boundary.CheckpointHash,
                    recovery.Boundary.JournalCursor,
                    recovery.Boundary.JournalCursor,
                    Array.Empty<RuntimeCommandJournalEntry>(),
                    completesCatchup: true));
            Assert.That(journalResult.Succeeded, Is.True);
            Assert.That(playbackCalls, Is.EqualTo(1));
            Assert.That(coordinator.IsReplicaReady, Is.True);
        }

        [TestCase(1)]
        [TestCase(2)]
        public void ClientCoordinator_PublicationObserverFailureCommitsCheckpointAndCompletesReadiness(int storeCount)
        {
            var stores = storeCount == 1
                ? new[] { new NetStoreRef(new FixedString32Bytes("map"), 1) }
                : new[] { new NetStoreRef(new FixedString32Bytes("map"), 1), new NetStoreRef(new FixedString32Bytes("units"), 1) };
            var scope = storeCount == 1 ? new RuntimeCommandJournalScope("map") : new RuntimeCommandJournalScope("map", "units");
            var fixture = CreateProtocolFixture(stores);
            var recovery = CreateRecoveryCheckpoint("world", 5, 0, new byte[] { 1, 2, 3 });
            var transaction = new RecordingRestoreTransaction();
            var restoreCalls = 0;
            var acknowledgements = new List<RtStoreAckData>();
            var resyncs = new List<RtStoreResyncData>();
            var rejects = new List<string>();
            using var coordinator = new RuntimeProtocolClientCoordinator(
                fixture.CreateClientContext(CreateBus(), scope, _ => { }, (_, _, stagedStores) =>
                {
                    restoreCalls++;
                    Assert.That(stagedStores, Has.Count.EqualTo(storeCount));
                    return transaction;
                }),
                new RuntimeProtocolClientOutput((_, _) => { }, _ => { }, (_, detail) => rejects.Add(detail),
                    acknowledgements.Add, resyncs.Add, _ => { }, _ => { }),
                clientNonce: 24);
            var session = BeginClientSession(coordinator, fixture, sessionId: 36);
            for (var i = 0; i < stores.Length; i++)
            {
                Assert.That(SendBaseline(coordinator, fixture, session.SessionId, stores[i], 1, 1, recovery.Boundary).Kind,
                    Is.EqualTo(RuntimeClientReceiveResultKind.Buffered));
            }

            var notifications = 0;
            Action<IReadOnlyDictionary<FixedString32Bytes, RuntimeStore>> failObserver = _ =>
            {
                notifications++;
                throw new InvalidOperationException("Expected committed checkpoint replica observer failure.");
            };
            _replica.Stores.ClientStores.OnValueChange += failObserver;
            try
            {
                UnityEngine.TestTools.LogAssert.Expect(LogType.Exception,
                    "InvalidOperationException: Expected committed checkpoint replica observer failure.");
                var chunks = RuntimeCheckpointChunker.Split(session.SessionId, recovery);
                RuntimeClientReceiveResult result = default;
                for (var i = 0; i < chunks.Count; i++)
                {
                    result = coordinator.ReceiveCheckpointChunk(chunks[i], i + 1);
                }
                Assert.That(result.Kind, Is.EqualTo(RuntimeClientReceiveResultKind.Buffered));
                Assert.That(transaction.IsPrepared, Is.True);
                Assert.That(transaction.IsCommitted, Is.True);
                Assert.That(transaction.IsDisposed, Is.True);
                Assert.That(restoreCalls, Is.EqualTo(1));
                Assert.That(notifications, Is.EqualTo(1));
                Assert.That(acknowledgements, Has.Count.EqualTo(storeCount));
                Assert.That(resyncs, Is.Empty);
                Assert.That(rejects, Is.Empty);
                var committed = new RuntimeStore[stores.Length];
                for (var i = 0; i < stores.Length; i++)
                {
                    committed[i] = _replica.Stores.GetRuntimeStore(stores[i].StoreId, StoreRealm.Client);
                    Assert.That(committed[i], Is.Not.Null);
                    Assert.That(committed[i].Retired, Is.False);
                }
                var duplicate = coordinator.ReceiveCheckpointChunk(chunks[0], 4);
                Assert.That(duplicate.Kind, Is.EqualTo(RuntimeClientReceiveResultKind.Duplicate));
                Assert.That(restoreCalls, Is.EqualTo(1), "An already committed cohort cannot restore its checkpoint twice.");
                var journalResult = coordinator.ReceiveJournalBatch(new RuntimeCommandJournalBatch(
                    session.SessionId, recovery.Boundary.GroupId, recovery.Boundary.CheckpointHash,
                    0, 0, Array.Empty<RuntimeCommandJournalEntry>(), completesCatchup: true));
                Assert.That(journalResult.Succeeded, Is.True);
                Assert.That(coordinator.IsReplicaReady, Is.True);
                Assert.That(notifications, Is.EqualTo(1));
                Assert.That(resyncs, Is.Empty);
                for (var i = 0; i < stores.Length; i++)
                {
                    Assert.That(_replica.Stores.GetRuntimeStore(stores[i].StoreId, StoreRealm.Client), Is.SameAs(committed[i]));
                    Assert.That(committed[i].Retired, Is.False);
                }
            }
            finally
            {
                _replica.Stores.ClientStores.OnValueChange -= failObserver;
            }
        }

        [Test]
        public void ClientCoordinator_RebaselineObserverFailureAcknowledgesCommittedReplacement()
        {
            var store = new NetStoreRef(new FixedString32Bytes("map"), 1);
            var fixture = CreateProtocolFixture(store);
            var acknowledgements = new List<RtStoreAckData>();
            var resyncs = new List<RtStoreResyncData>();
            using var coordinator = new RuntimeProtocolClientCoordinator(
                fixture.CreateClientContext(CreateBus(), null, null),
                new RuntimeProtocolClientOutput((_, _) => { }, _ => { }, (_, _) => { },
                    acknowledgements.Add, resyncs.Add, _ => { }),
                clientNonce: 25);
            var session = BeginClientSession(coordinator, fixture, sessionId: 37);
            Assert.That(SendBaseline(coordinator, fixture, session.SessionId, store, 1, 1, null).Kind,
                Is.EqualTo(RuntimeClientReceiveResultKind.BaselineApplied));
            var previous = _replica.Stores.GetRuntimeStore(store.StoreId, StoreRealm.Client);
            var notifications = 0;
            Action<IReadOnlyDictionary<FixedString32Bytes, RuntimeStore>> failObserver = _ =>
            {
                notifications++;
                throw new InvalidOperationException("Expected committed rebaseline observer failure.");
            };
            _replica.Stores.ClientStores.OnValueChange += failObserver;
            try
            {
                UnityEngine.TestTools.LogAssert.Expect(LogType.Exception,
                    "InvalidOperationException: Expected committed rebaseline observer failure.");
                Assert.That(SendBaseline(coordinator, fixture, session.SessionId, store, 2, 2, null).Kind,
                    Is.EqualTo(RuntimeClientReceiveResultKind.BaselineApplied));
                var current = _replica.Stores.GetRuntimeStore(store.StoreId, StoreRealm.Client);
                Assert.That(current, Is.Not.SameAs(previous));
                Assert.That(current.Retired, Is.False);
                Assert.That(previous.Retired, Is.True);
                Assert.That(coordinator.IsReplicaReady, Is.True);
                Assert.That(acknowledgements[acknowledgements.Count - 1].BaselineId, Is.EqualTo(2));
                Assert.That(resyncs, Is.Empty);
                Assert.That(notifications, Is.EqualTo(1));
                Assert.That(SendBaseline(coordinator, fixture, session.SessionId, store, 2, 2, null).Kind,
                    Is.EqualTo(RuntimeClientReceiveResultKind.Duplicate));
                Assert.That(notifications, Is.EqualTo(1));
                Assert.That(_replica.Stores.GetRuntimeStore(store.StoreId, StoreRealm.Client), Is.SameAs(current));
            }
            finally
            {
                _replica.Stores.ClientStores.OnValueChange -= failObserver;
            }
        }

        [Test]
        public void ClientCoordinator_ProjectCommitPreparationFailureDoesNotPublishOrBecomeReady()
        {
            var store = new NetStoreRef(
                new FixedString32Bytes("map"),
                1);
            var fixture = CreateProtocolFixture(store);
            var bus = CreateBus();
            var recovery = CreateRecoveryCheckpoint(
                "world",
                completedTick: 5,
                cursor: 0,
                payload: new byte[] { 1, 2, 3 });
            var transaction = new RecordingRestoreTransaction
            {
                ThrowOnPrepare = true,
            };
            using var coordinator = new RuntimeProtocolClientCoordinator(
                fixture.CreateClientContext(
                    bus,
                    new RuntimeCommandJournalScope("map"),
                    _ => { },
                    (_, _, _) => transaction),
                new RuntimeProtocolClientOutput(
                    (_, _) => { },
                    _ => { },
                    (_, _) => { },
                    _ => { },
                    _ => { },
                    _ => { },
                    _ => { }),
                clientNonce: 24);
            var session = BeginClientSession(
                coordinator,
                fixture,
                sessionId: 36);

            Assert.That(
                SendBaseline(
                    coordinator,
                    fixture,
                    session.SessionId,
                    store,
                    baselineId: 1,
                    deliverySequence: 1,
                    recovery.Boundary).Kind,
                Is.EqualTo(RuntimeClientReceiveResultKind.Buffered));
            var chunks = RuntimeCheckpointChunker.Split(
                session.SessionId,
                recovery);
            RuntimeClientReceiveResult result = default;
            UnityEngine.TestTools.LogAssert.Expect(
                LogType.Exception,
                "InvalidOperationException: Expected project checkpoint commit preparation failure.");
            for (var i = 0; i < chunks.Count; i++)
            {
                result = coordinator.ReceiveCheckpointChunk(
                    chunks[i],
                    nowSeconds: i + 1);
            }

            Assert.That(
                result.Kind,
                Is.EqualTo(RuntimeClientReceiveResultKind.ResyncRequested));
            Assert.That(transaction.IsDisposed, Is.True);
            Assert.That(transaction.IsCommitted, Is.False);
            Assert.That(coordinator.IsReplicaReady, Is.False);
            Assert.That(
                _replica.Stores.TryGetRuntimeStore(
                    store.StoreId,
                    store.StoreGeneration,
                    StoreRealm.Client,
                    out _),
                Is.False,
                "A fallible project commit preparation must run before grouped publication.");
        }

        [Test]
        public void ServerCoordinator_RebaselineIgnoresDelayedAckWithoutAcknowledgingNewQueue()
        {
            var store = RegisterServerStore("map");
            var fixture = CreateProtocolFixture(store);
            RuntimeSessionManifestSnapshot manifest = null;
            var rejections = new List<string>();
            using var coordinator = new RuntimeProtocolServerCoordinator(
                fixture.CreateServerContext(CreateBus(), null, null),
                new RuntimeProtocolServerOutput(
                    (_, value) => manifest = value,
                    (_, _, detail) => rejections.Add(detail),
                    (_, _) => { }, (_, _) => { }, (_, _) => { },
                    (in RuntimeReliableDeltaTransportEnvelope _) => true,
                    (in RuntimeBaselineChunk _) => RuntimeProtocol.BASELINE_CHUNK_BYTES));
            coordinator.AddConnection(1);
            Assert.That(coordinator.ReceiveHello(1, fixture.Manifest.Descriptor, 2).Accepted, Is.True);
            Assert.That(coordinator.ReceiveReady(1, manifest.SessionId).Accepted, Is.True);
            Assert.That(coordinator.TryGetConnectionStoreState(1, store, out var state), Is.True);

            for (var index = 0; index < 8; index++)
            {
                var delayed = new RtStoreAckData(manifest.SessionId, store,
                    state.BaselineId, state.HighestDeliverySequence);
                coordinator.RequestBaseline(1, store);
                var replacement = state.ActiveBaseline;
                var pending = state.PendingReliableCount;
                var acknowledged = state.AcknowledgedRevision;
                Assert.That(coordinator.ReceiveAck(1, delayed).Accepted, Is.True);
                Assert.That(coordinator.ReceiveAck(1, delayed).Accepted, Is.True, "A duplicate old ACK is harmless too.");
                Assert.That(rejections, Is.Empty);
                Assert.That(state.ActiveBaseline, Is.SameAs(replacement));
                Assert.That(state.PendingReliableCount, Is.EqualTo(pending));
                Assert.That(state.AcknowledgedRevision, Is.EqualTo(acknowledged));
                Assert.That(coordinator.ReceiveAck(1, new RtStoreAckData(manifest.SessionId, store,
                    state.BaselineId, state.HighestDeliverySequence)).Accepted, Is.True);
                Assert.That(state.ActiveBaseline, Is.Null);
                Assert.That(state.PendingReliableCount, Is.Zero);
            }

            var invalid = new[]
            {
                new RtStoreAckData(manifest.SessionId, store, state.BaselineId + 1, state.HighestDeliverySequence),
                new RtStoreAckData(manifest.SessionId, store, state.BaselineId, state.HighestDeliverySequence + 1),
                new RtStoreAckData(manifest.SessionId, store, 0, state.HighestDeliverySequence),
                new RtStoreAckData(manifest.SessionId, store, state.BaselineId, 0),
                new RtStoreAckData(manifest.SessionId + 1, store, state.BaselineId, state.HighestDeliverySequence),
                new RtStoreAckData(manifest.SessionId, new NetStoreRef(store.StoreId, store.StoreGeneration + 1),
                    state.BaselineId, state.HighestDeliverySequence),
            };
            foreach (var ack in invalid)
            {
                Assert.That(coordinator.ReceiveAck(1, ack).Accepted, Is.False,
                    "Ignoring superseded baselines must preserve envelope authorization and forged ACK rejection.");
            }
            Assert.That(rejections.Count, Is.EqualTo(invalid.Length));
        }

        [Test]
        public void ServerCoordinator_ManifestPreflightRejectsAndDisconnectsWithoutSendingManifestOrBaseline()
        {
            var store = RegisterServerStore("map");
            var fixture = CreateProtocolFixture(store);
            var manifests = 0;
            var baselines = 0;
            var rejects = new List<RuntimeProtocolRejectCode>();
            RuntimeProtocolServerCoordinator coordinator = null;
            coordinator = new RuntimeProtocolServerCoordinator(fixture.CreateServerContext(CreateBus(), null, null), new RuntimeProtocolServerOutput((_, _) => manifests++, (id, code, _) => { rejects.Add(code); coordinator.RemoveConnection(id); }, (_, _) => baselines++, (_, _) => { }, (_, _) => { }, (in RuntimeReliableDeltaTransportEnvelope _) => true, (in RuntimeBaselineChunk _) => RuntimeProtocol.BASELINE_CHUNK_BYTES, validateManifest: (_, _) => RuntimeSessionHandshakeResult.Reject(RuntimeProtocolRejectCode.InvalidManifest, "Manifest exceeds the configured transport budget.")));
            using (coordinator)
            {
                coordinator.AddConnection(1);

                var result = coordinator.ReceiveHello(1, fixture.Manifest.Descriptor, 2);

                Assert.That(result.RejectCode, Is.EqualTo(RuntimeProtocolRejectCode.InvalidManifest));
                Assert.That(rejects, Is.EqualTo(new[] { RuntimeProtocolRejectCode.InvalidManifest }));
                Assert.That(manifests, Is.Zero);
                Assert.That(baselines, Is.Zero);
                Assert.That(coordinator.ConnectionCount, Is.Zero);
                Assert.That(coordinator.GetReadyConnections(), Is.Empty);
            }
        }


        [Test]
        public void ServerCoordinator_DisposalRetiresEveryConnectionEvenWhenOneRemovalObserverFails()
        {
            var store = RegisterServerStore("map");
            var fixture = CreateProtocolFixture(store);
            var coordinator = new RuntimeProtocolServerCoordinator(fixture.CreateServerContext(CreateBus(), null, null), new RuntimeProtocolServerOutput((_, _) => { }, (_, _, _) => { }, (_, _) => { }, (_, _) => { }, (_, _) => { }, (in RuntimeReliableDeltaTransportEnvelope _) => true, (in RuntimeBaselineChunk _) => RuntimeProtocol.BASELINE_CHUNK_BYTES));
            var removed = new List<int>();
            coordinator.ConnectionRemoved += id =>
            {
                removed.Add(id);
                if (id == 1)
                    throw new InvalidOperationException("scripted removal observer failure");
            };
            coordinator.AddConnection(1);
            coordinator.AddConnection(2);

            var error = Assert.Throws<AggregateException>(coordinator.Dispose);

            Assert.That(error.InnerExceptions.Count, Is.EqualTo(1));
            Assert.That(error.InnerExceptions[0].Message, Is.EqualTo("scripted removal observer failure"));
            Assert.That(removed, Is.EquivalentTo(new[] { 1, 2 }));
            Assert.That(coordinator.ConnectionCount, Is.Zero);
            Assert.DoesNotThrow(coordinator.Dispose);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ServerCoordinator_LiveJournalFailureKeepsHealthyDeliveryAndSkipsTheOldReplacementSession(bool replace)
        {
            var store = RegisterServerStore("map");
            var fixture = CreateProtocolFixture(store);
            var journal = new RuntimeCommandJournal(() => 0d);
            var scope = new RuntimeCommandJournalScope("map");
            journal.ConfigureWindow("world", scope, new RuntimeCommandJournalRetentionPolicy(32, 1024, 60d));
            var bus = CreateBus(journal);
            var boundary = new RuntimeCheckpointBoundary("world", 0, 0, CHECKPOINT_HASH);
            var manifests = new Dictionary<int, RuntimeSessionManifestSnapshot>();
            var deliveries = new List<RuntimeCommandJournalBatch>();
            var failures = new List<string>();
            var failDelivery = false;
            RuntimeProtocolServerCoordinator coordinator = null;
            coordinator = new RuntimeProtocolServerCoordinator(fixture.CreateServerContext(bus, scope, () => boundary), new RuntimeProtocolServerOutput((id, manifest) => manifests[id] = manifest, (id, _, detail) =>
            {
                failures.Add(detail);
                coordinator.RemoveConnection(id);
                if (!replace)
                    return;
                coordinator.RemoveConnection(2);
                coordinator.AddConnection(2);
                Assert.That(coordinator.ReceiveHello(2, fixture.Manifest.Descriptor, 22).Accepted, Is.True);
                Assert.That(coordinator.ReceiveReady(2, manifests[2].SessionId).Accepted, Is.True);
            }, (_, _) => { }, (_, _) => { }, (_, _) => { }, (in RuntimeReliableDeltaTransportEnvelope _) => true, (in RuntimeBaselineChunk _) => RuntimeProtocol.BASELINE_CHUNK_BYTES, journalBatch: (id, batch) =>
            {
                if (!failDelivery)
                    return;
                if (id == 1)
                    throw new InvalidOperationException("scripted live journal delivery failure");
                deliveries.Add(batch);
            }));
            using (coordinator)
            {
                for (var id = 1; id <= 2; id++)
                {
                    coordinator.AddConnection(id);
                    Assert.That(coordinator.ReceiveHello(id, fixture.Manifest.Descriptor, (ulong)id + 1).Accepted, Is.True);
                    Assert.That(coordinator.ReceiveReady(id, manifests[id].SessionId).Accepted, Is.True);
                }
                failDelivery = true;

                journal.AppendInput(1, Encode(9), scope);

                Assert.That(failures, Has.Count.EqualTo(1));
                Assert.That(failures[0], Does.Contain("scripted live journal delivery failure"));
                Assert.That(deliveries, Has.Count.EqualTo(1));
                Assert.That(deliveries[0].SessionId, Is.EqualTo(manifests[2].SessionId));
                Assert.That(deliveries[0].Entries, Has.Count.EqualTo(1));
                Assert.That(deliveries[0].Entries[0].Sequence, Is.EqualTo(1));
            }
        }

        [Test]
        public void ServerCoordinator_SendsBaselineThenCheckpointThenJournal()
        {
            var store = RegisterServerStore("map");
            var fixture = CreateProtocolFixture(store);
            var journal = new RuntimeCommandJournal(() => 0d);
            var scope = new RuntimeCommandJournalScope("map");
            journal.ConfigureWindow(
                "world",
                scope,
                new RuntimeCommandJournalRetentionPolicy(
                    maxEntries: 32,
                    maxPayloadBytes: 1024,
                    maxAgeSeconds: 60d));
            var bus = CreateBus(journal);
            var recovery = CreateRecoveryCheckpoint(
                "world",
                completedTick: 0,
                cursor: 0,
                payload: new byte[] { 7, 8, 9 });
            var order = new List<string>();
            RuntimeSessionManifestSnapshot manifest = null;
            using var coordinator =
                new RuntimeProtocolServerCoordinator(
                    fixture.CreateServerRecoveryContext(
                        bus,
                        scope,
                        () => recovery),
                    new RuntimeProtocolServerOutput(
                        (_, value) => manifest = value,
                        (_, _, _) => { },
                        (_, _) => order.Add("baseline"),
                        (_, _) => { },
                        (_, _) => { },
                        (in RuntimeReliableDeltaTransportEnvelope _) => true,
                        (in RuntimeBaselineChunk _) =>
                            RuntimeProtocol.BASELINE_CHUNK_BYTES,
                        journalBatch: (_, _) => order.Add("journal"),
                        checkpointChunk: (_, _) =>
                            order.Add("checkpoint")),
                    firstSessionId: 41);
            coordinator.AddConnection(1);
            Assert.That(
                coordinator.ReceiveHello(
                    1,
                    fixture.Manifest.Descriptor,
                    clientNonce: 2).Accepted,
                Is.True);
            Assert.That(
                coordinator.ReceiveReady(
                    1,
                    manifest.SessionId).Accepted,
                Is.True);

            Assert.That(order, Does.Contain("baseline"));
            Assert.That(order, Does.Contain("checkpoint"));
            Assert.That(order, Does.Contain("journal"));
            Assert.That(
                order.LastIndexOf("baseline"),
                Is.LessThan(order.IndexOf("checkpoint")));
            Assert.That(
                order.LastIndexOf("checkpoint"),
                Is.LessThan(order.IndexOf("journal")));
        }

        [Test]
        public void Catchup_AppliesOrderedEntriesAndAdvancesOnlyToBatchHighWater()
        {
            var bus = CreateBus();
            var boundary = new RuntimeCheckpointBoundary(
                "world",
                4,
                0,
                CHECKPOINT_HASH);
            var receiver = new RuntimeCommandJournalCatchupReceiver(
                1,
                boundary,
                new RuntimeCommandJournalScope("map"),
                bus);
            var entries = new[]
            {
                Entry(5, 1, "map", 10),
                Entry(5, 3, "map", 20),
            };
            var batch = new RuntimeCommandJournalBatch(
                1,
                "world",
                CHECKPOINT_HASH,
                0,
                4,
                entries,
                completesCatchup: true);

            var result = receiver.Receive(batch);

            Assert.That(result.Status, Is.EqualTo(RuntimeCommandJournalReceiveStatus.Applied));
            Assert.That(result.AppliedEntryCount, Is.EqualTo(2));
            Assert.That(receiver.Cursor, Is.EqualTo(4));
            Assert.That(receiver.LastApplyBeforeTick, Is.EqualTo(5));
            Assert.That(receiver.NeedsResync, Is.False);
        }

        [Test]
        public void Catchup_GapCheckpointScopeAndTickFailuresRequireResync()
        {
            var boundary = new RuntimeCheckpointBoundary(
                "world",
                5,
                0,
                CHECKPOINT_HASH);

            AssertReceiveFailure(
                boundary,
                new RuntimeCommandJournalBatch(
                    1,
                    "world",
                    CHECKPOINT_HASH,
                    2,
                    3,
                    new[] { Entry(6, 3, "map", 1) }),
                RuntimeCommandJournalReceiveStatus.CursorGap);
            AssertReceiveFailure(
                boundary,
                new RuntimeCommandJournalBatch(
                    1,
                    "world",
                    "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb",
                    0,
                    1,
                    new[] { Entry(6, 1, "map", 1) }),
                RuntimeCommandJournalReceiveStatus.CheckpointMismatch);
            AssertReceiveFailure(
                boundary,
                new RuntimeCommandJournalBatch(
                    1,
                    "world",
                    CHECKPOINT_HASH,
                    0,
                    1,
                    new[] { Entry(6, 1, new[] { "map", "units" }, 1) }),
                RuntimeCommandJournalReceiveStatus.ScopeMismatch);
            AssertReceiveFailure(
                boundary,
                new RuntimeCommandJournalBatch(
                    1,
                    "world",
                    CHECKPOINT_HASH,
                    0,
                    1,
                    new[] { Entry(4, 1, "map", 1) }),
                RuntimeCommandJournalReceiveStatus.InvalidBatch);
            AssertReceiveFailure(
                boundary,
                new RuntimeCommandJournalBatch(
                    1,
                    "world",
                    CHECKPOINT_HASH,
                    0,
                    1,
                    new[]
                    {
                        new RuntimeCommandJournalEntry(
                            6,
                            1,
                            new RuntimeEncodedCommand(
                                999,
                                1,
                                new byte[] { 1 }),
                            new RuntimeCommandJournalScope("map")),
                    }),
                RuntimeCommandJournalReceiveStatus.UnknownCodec);
        }

        [Test]
        public void HardOverflow_ClosesRecoveryReadButLiveEntryStillAdvancesCaughtUpReceiver()
        {
            var journal = new RuntimeCommandJournal(() => 0d);
            journal.ConfigureWindow(
                "world",
                new RuntimeCommandJournalScope("map"),
                new RuntimeCommandJournalRetentionPolicy(
                    maxEntries: 1,
                    maxPayloadBytes: 1_000,
                    maxAgeSeconds: 100d,
                    checkpointWarningRatio: 0.5d));
            RuntimeCommandJournalEntry live = default;
            journal.EntryRecorded += entry => live = entry;

            journal.AppendInput(
                1,
                Encode(1),
                new RuntimeCommandJournalScope("map"));
            journal.AppendInput(
                1,
                Encode(2),
                new RuntimeCommandJournalScope("map"));
            Assert.That(
                journal.ReadAfter("world", 0).Status,
                Is.EqualTo(RuntimeCommandJournalReadStatus.RecoveryUnavailable));

            journal.AppendInput(
                1,
                Encode(3),
                new RuntimeCommandJournalScope("map"));
            Assert.That(live.Sequence, Is.EqualTo(3));

            var boundary = new RuntimeCheckpointBoundary(
                "world",
                0,
                0,
                CHECKPOINT_HASH);
            var receiver = new RuntimeCommandJournalCatchupReceiver(
                1,
                boundary,
                new RuntimeCommandJournalScope("map"),
                CreateBus());
            receiver.Receive(new RuntimeCommandJournalBatch(
                1,
                "world",
                CHECKPOINT_HASH,
                0,
                2,
                new[]
                {
                    Entry(1, 1, "map", 1),
                    Entry(1, 2, "map", 2),
                }));

            var result = receiver.Receive(new RuntimeCommandJournalBatch(
                1,
                "world",
                CHECKPOINT_HASH,
                2,
                3,
                new[] { live }));

            Assert.That(result.Status, Is.EqualTo(RuntimeCommandJournalReceiveStatus.Applied));
            Assert.That(receiver.Cursor, Is.EqualTo(3));
        }

        [Test]
        public void ClientCoordinator_PublishesTwoStoreBaselineAtomicallyAndBecomesReadyOnlyAfterFinalJournalBatch()
        {
            var stores = new[]
            {
                new NetStoreRef(new FixedString32Bytes("map"), 1),
                new NetStoreRef(new FixedString32Bytes("units"), 1),
            };
            var fixture = CreateProtocolFixture(stores);
            var bus = CreateBus();
            var playbackCount = 0;
            var readyChanges = new List<bool>();
            var journalResyncs =
                new List<RtCommandJournalResyncData>();
            using var coordinator =
                new RuntimeProtocolClientCoordinator(
                    fixture.CreateClientContext(
                        bus,
                        new RuntimeCommandJournalScope(
                            "map",
                            "units"),
                        _ => playbackCount++),
                    new RuntimeProtocolClientOutput(
                        (_, _) => { },
                        _ => { },
                        (_, _) => { },
                        _ => { },
                        _ => { },
                        _ => { },
                        journalResyncs.Add),
                    clientNonce: 17);
            coordinator.ReplicaReadyChanged +=
                readyChanges.Add;

            var session = BeginClientSession(
                coordinator,
                fixture,
                sessionId: 31);
            var boundary = new RuntimeCheckpointBoundary(
                "world",
                5,
                0,
                CHECKPOINT_HASH);

            var firstResult = SendBaseline(
                coordinator,
                fixture,
                session.SessionId,
                stores[0],
                baselineId: 1,
                deliverySequence: 1,
                boundary);

            Assert.That(
                firstResult.Kind,
                Is.EqualTo(
                    RuntimeClientReceiveResultKind.Buffered));
            Assert.That(
                _replica.Stores.TryGetRuntimeStore(
                    stores[0].StoreId,
                    stores[0].StoreGeneration,
                    StoreRealm.Client,
                    out _),
                Is.False,
                "No prefix of a grouped baseline may become visible.");

            var secondResult = SendBaseline(
                coordinator,
                fixture,
                session.SessionId,
                stores[1],
                baselineId: 1,
                deliverySequence: 1,
                boundary);

            Assert.That(
                secondResult.Kind,
                Is.EqualTo(
                    RuntimeClientReceiveResultKind.Buffered));
            Assert.That(
                _replica.Stores.TryGetRuntimeStore(
                    stores[0].StoreId,
                    stores[0].StoreGeneration,
                    StoreRealm.Client,
                    out _),
                Is.True);
            Assert.That(
                _replica.Stores.TryGetRuntimeStore(
                    stores[1].StoreId,
                    stores[1].StoreGeneration,
                    StoreRealm.Client,
                    out _),
                Is.True);
            Assert.That(coordinator.IsReplicaReady, Is.False);
            Assert.That(playbackCount, Is.Zero);

            var firstBatchResult =
                coordinator.ReceiveJournalBatch(
                    new RuntimeCommandJournalBatch(
                        session.SessionId,
                        boundary.GroupId,
                        boundary.CheckpointHash,
                        0,
                        1,
                        new[]
                        {
                            Entry(6, 1, "map", 1),
                        },
                        completesCatchup: false));

            Assert.That(
                firstBatchResult.Status,
                Is.EqualTo(
                    RuntimeCommandJournalReceiveStatus.Applied));
            Assert.That(playbackCount, Is.EqualTo(1));
            Assert.That(
                RuntimeCommandJournalNetworkTestCommand
                    .ExecutionCount,
                Is.EqualTo(1));
            Assert.That(coordinator.IsReplicaReady, Is.False);
            Assert.That(readyChanges, Is.Empty);

            var finalBatchResult =
                coordinator.ReceiveJournalBatch(
                    new RuntimeCommandJournalBatch(
                        session.SessionId,
                        boundary.GroupId,
                        boundary.CheckpointHash,
                        1,
                        2,
                        new[]
                        {
                            Entry(7, 2, "units", 2),
                        },
                        completesCatchup: true));

            Assert.That(
                finalBatchResult.Status,
                Is.EqualTo(
                    RuntimeCommandJournalReceiveStatus.Applied));
            Assert.That(playbackCount, Is.EqualTo(2));
            Assert.That(
                RuntimeCommandJournalNetworkTestCommand
                    .ExecutionCount,
                Is.EqualTo(2));
            Assert.That(coordinator.IsReplicaReady, Is.True);
            Assert.That(readyChanges, Is.EqualTo(new[] { true }));
            Assert.That(journalResyncs, Is.Empty);
        }

        [Test]
        public void ClientCoordinator_MixedCheckpointBaselineRequestsWholeGroupResync()
        {
            var stores = new[]
            {
                new NetStoreRef(
                    new FixedString32Bytes("map"),
                    1),
                new NetStoreRef(
                    new FixedString32Bytes("units"),
                    1),
            };
            var fixture = CreateProtocolFixture(stores);
            var storeResyncs = new List<RtStoreResyncData>();
            using var coordinator =
                new RuntimeProtocolClientCoordinator(
                    fixture.CreateClientContext(
                        CreateBus(),
                        new RuntimeCommandJournalScope(
                            "map",
                            "units"),
                        _ => { }),
                    new RuntimeProtocolClientOutput(
                        (_, _) => { },
                        _ => { },
                        (_, _) => { },
                        _ => { },
                        storeResyncs.Add,
                        _ => { },
                        _ => { }),
                    clientNonce: 19);
            var session = BeginClientSession(
                coordinator,
                fixture,
                sessionId: 32);
            var firstBoundary =
                new RuntimeCheckpointBoundary(
                    "world",
                    5,
                    0,
                    CHECKPOINT_HASH);
            var conflictingBoundary =
                new RuntimeCheckpointBoundary(
                    "world",
                    5,
                    0,
                    NEXT_CHECKPOINT_HASH);

            Assert.That(
                SendBaseline(
                    coordinator,
                    fixture,
                    session.SessionId,
                    stores[0],
                    baselineId: 1,
                    deliverySequence: 1,
                    firstBoundary).Kind,
                Is.EqualTo(
                    RuntimeClientReceiveResultKind.Buffered));
            var conflict = SendBaseline(
                coordinator,
                fixture,
                session.SessionId,
                stores[1],
                baselineId: 1,
                deliverySequence: 1,
                conflictingBoundary);

            Assert.That(
                conflict.Kind,
                Is.EqualTo(
                    RuntimeClientReceiveResultKind.ResyncRequested));
            Assert.That(storeResyncs, Has.Count.EqualTo(2));
            Assert.That(
                storeResyncs.Select(value => value.Store),
                Is.EquivalentTo(stores));
            Assert.That(
                storeResyncs.All(value => value.BaselineId == 0),
                Is.True);
            Assert.That(coordinator.IsReplicaReady, Is.False);
        }

        [Test]
        public void ClientCoordinator_EmptyTerminalMarkerCompletesPlaybackAndReadiness()
        {
            var store = new NetStoreRef(
                new FixedString32Bytes("map"),
                1);
            var fixture = CreateProtocolFixture(store);
            var bus = CreateBus();
            var playbackCount = 0;
            using var coordinator =
                new RuntimeProtocolClientCoordinator(
                    fixture.CreateClientContext(
                        bus,
                        new RuntimeCommandJournalScope("map"),
                        _ => playbackCount++),
                    new RuntimeProtocolClientOutput(
                        (_, _) => { },
                        _ => { },
                        (_, _) => { },
                        _ => { },
                        _ => { },
                        _ => { },
                        _ => { }),
                    clientNonce: 18);
            var session = BeginClientSession(
                coordinator,
                fixture,
                sessionId: 32);
            var boundary = new RuntimeCheckpointBoundary(
                "world",
                5,
                0,
                CHECKPOINT_HASH);

            SendBaseline(
                coordinator,
                fixture,
                session.SessionId,
                store,
                baselineId: 1,
                deliverySequence: 1,
                boundary);
            Assert.That(coordinator.IsReplicaReady, Is.False);

            var result = coordinator.ReceiveJournalBatch(
                new RuntimeCommandJournalBatch(
                    session.SessionId,
                    boundary.GroupId,
                    boundary.CheckpointHash,
                    boundary.JournalCursor,
                    boundary.JournalCursor,
                    Array.Empty<RuntimeCommandJournalEntry>(),
                    completesCatchup: true));

            Assert.That(
                result.Status,
                Is.EqualTo(
                    RuntimeCommandJournalReceiveStatus.Applied));
            Assert.That(playbackCount, Is.EqualTo(1));
            Assert.That(coordinator.IsReplicaReady, Is.True);
        }

        [Test]
        public void ClientCoordinator_ApplyFailureRequestsForcedCheckpointBaseline()
        {
            var store = new NetStoreRef(
                new FixedString32Bytes("map"),
                1);
            var fixture = CreateProtocolFixture(store);
            var bus = CreateBus();
            var journalResyncs =
                new List<RtCommandJournalResyncData>();
            using var coordinator =
                new RuntimeProtocolClientCoordinator(
                    fixture.CreateClientContext(
                        bus,
                        new RuntimeCommandJournalScope("map"),
                        _ => { }),
                    new RuntimeProtocolClientOutput(
                        (_, _) => { },
                        _ => { },
                        (_, _) => { },
                        _ => { },
                        _ => { },
                        _ => { },
                        journalResyncs.Add),
                    clientNonce: 19);
            var session = BeginClientSession(
                coordinator,
                fixture,
                sessionId: 33);
            var boundary = new RuntimeCheckpointBoundary(
                "world",
                5,
                0,
                CHECKPOINT_HASH);
            SendBaseline(
                coordinator,
                fixture,
                session.SessionId,
                store,
                baselineId: 1,
                deliverySequence: 1,
                boundary);
            RuntimeCommandJournalNetworkTestCommand
                .ThrowOnExecute = true;

            var result = coordinator.ReceiveJournalBatch(
                new RuntimeCommandJournalBatch(
                    session.SessionId,
                    boundary.GroupId,
                    boundary.CheckpointHash,
                    0,
                    1,
                    new[]
                    {
                        Entry(6, 1, "map", 1),
                    },
                    completesCatchup: true));

            Assert.That(
                result.Status,
                Is.EqualTo(
                    RuntimeCommandJournalReceiveStatus.ApplyFailed));
            Assert.That(coordinator.IsReplicaReady, Is.False);
            Assert.That(journalResyncs, Has.Count.EqualTo(1));
            Assert.That(
                journalResyncs[0].ForceCheckpointBaseline,
                Is.True);
            Assert.That(
                journalResyncs[0].ExpectedCursor,
                Is.EqualTo(0));
            Assert.That(
                journalResyncs[0].CheckpointHash,
                Is.EqualTo(CHECKPOINT_HASH));
        }

        [Test]
        public void ServerCoordinator_DeliversLiveEntriesAfterHardOverflowAndCanRebaselineWholeCheckpointGroup()
        {
            var map = RegisterServerStore("map");
            var units = RegisterServerStore("units");
            var stores = new[] { map, units };
            var fixture = CreateProtocolFixture(stores);
            var journal = new RuntimeCommandJournal(() => 0d);
            var scope = new RuntimeCommandJournalScope(
                "map",
                "units");
            journal.ConfigureWindow(
                "world",
                scope,
                new RuntimeCommandJournalRetentionPolicy(
                    maxEntries: 1,
                    maxPayloadBytes: 1_000,
                    maxAgeSeconds: 100d,
                    checkpointWarningRatio: 0.5d));
            var bus = CreateBus(journal);
            RuntimeCheckpointBoundary? providedBoundary =
                new RuntimeCheckpointBoundary(
                    "world",
                    0,
                    0,
                    CHECKPOINT_HASH);
            var manifests =
                new List<RuntimeSessionManifestSnapshot>();
            var baselines = new List<RuntimeBaselineChunk>();
            var batches =
                new List<RuntimeCommandJournalBatch>();
            var rejects =
                new List<RuntimeProtocolRejectCode>();
            using var coordinator =
                new RuntimeProtocolServerCoordinator(
                    fixture.CreateServerContext(
                        bus,
                        scope,
                        () => providedBoundary),
                    new RuntimeProtocolServerOutput(
                        (_, manifest) =>
                            manifests.Add(manifest),
                        (_, code, _) => rejects.Add(code),
                        (_, chunk) => baselines.Add(chunk),
                        (_, _) => { },
                        (_, _) => { },
                        (in RuntimeReliableDeltaTransportEnvelope _) =>
                            true,
                        (in RuntimeBaselineChunk _) =>
                            RuntimeProtocol.BASELINE_CHUNK_BYTES,
                        journalBatch: (_, batch) =>
                            batches.Add(batch)),
                    firstSessionId: 71);
            const int connectionId = 9;
            coordinator.AddConnection(connectionId);

            Assert.That(
                coordinator.ReceiveHello(
                    connectionId,
                    fixture.Manifest.Descriptor,
                    clientNonce: 81).Accepted,
                Is.True);
            var session = manifests.Single();
            Assert.That(
                coordinator.ReceiveReady(
                    connectionId,
                    session.SessionId).Accepted,
                Is.True);
            Assert.That(
                batches,
                Has.Count.EqualTo(1));
            Assert.That(batches[0].CompletesCatchup, Is.True);
            Assert.That(batches[0].Entries, Is.Empty);

            journal.AppendInput(
                1,
                Encode(1),
                new RuntimeCommandJournalScope("map"));
            journal.AppendInput(
                1,
                Encode(2),
                new RuntimeCommandJournalScope("units"));

            Assert.That(
                journal.ReadAfter("world", 0).Status,
                Is.EqualTo(
                    RuntimeCommandJournalReadStatus
                        .RecoveryUnavailable));
            Assert.That(batches, Has.Count.EqualTo(3));
            Assert.That(
                batches[1].Entries.Single().Sequence,
                Is.EqualTo(1));
            Assert.That(
                batches[2].Entries.Single().Sequence,
                Is.EqualTo(2));
            Assert.That(
                batches[2].ScannedThroughCursor,
                Is.EqualTo(2));
            Assert.That(rejects, Is.Empty);

            var oldBoundary = providedBoundary.Value;
            journal.CommitCheckpoint(
                "world",
                journal.Cursor);
            providedBoundary = new RuntimeCheckpointBoundary(
                "world",
                1,
                journal.Cursor,
                NEXT_CHECKPOINT_HASH);
            var baselineCount = baselines.Count;
            var recovery = coordinator.ReceiveJournalResync(
                connectionId,
                new RtCommandJournalResyncData(
                    session.SessionId,
                    oldBoundary.GroupId,
                    oldBoundary.CheckpointHash,
                    journal.Cursor,
                    forceCheckpointBaseline: true));

            Assert.That(recovery.Accepted, Is.True);
            var replacementChunks = baselines
                .Skip(baselineCount)
                .ToArray();
            Assert.That(
                replacementChunks
                    .Select(value => value.Store)
                    .Distinct()
                    .Count(),
                Is.EqualTo(2));
            Assert.That(
                replacementChunks.All(
                    value =>
                        value.CheckpointHash
                        == NEXT_CHECKPOINT_HASH),
                Is.True);
            Assert.That(
                batches[batches.Count - 1]
                    .CompletesCatchup,
                Is.True);
            Assert.That(
                batches[batches.Count - 1]
                    .CheckpointHash,
                Is.EqualTo(NEXT_CHECKPOINT_HASH));
            Assert.That(rejects, Is.Empty);

            journal.AppendInput(
                2,
                Encode(3),
                new RuntimeCommandJournalScope("map"));
            var secondBoundary =
                providedBoundary.Value;
            journal.CommitCheckpoint(
                "world",
                journal.Cursor);
            providedBoundary = new RuntimeCheckpointBoundary(
                "world",
                2,
                journal.Cursor,
                THIRD_CHECKPOINT_HASH);
            baselineCount = baselines.Count;

            var staleGapRecovery =
                coordinator.ReceiveJournalResync(
                    connectionId,
                    new RtCommandJournalResyncData(
                        session.SessionId,
                        secondBoundary.GroupId,
                        secondBoundary.CheckpointHash,
                        secondBoundary.JournalCursor,
                        forceCheckpointBaseline: false));

            Assert.That(staleGapRecovery.Accepted, Is.True);
            replacementChunks = baselines
                .Skip(baselineCount)
                .ToArray();
            Assert.That(
                replacementChunks
                    .Select(value => value.Store)
                    .Distinct()
                    .Count(),
                Is.EqualTo(2));
            Assert.That(
                replacementChunks.All(
                    value =>
                        value.CheckpointHash
                        == THIRD_CHECKPOINT_HASH),
                Is.True);
            Assert.That(
                batches[batches.Count - 1]
                    .CompletesCatchup,
                Is.True);
            Assert.That(
                batches[batches.Count - 1]
                    .CheckpointHash,
                Is.EqualTo(THIRD_CHECKPOINT_HASH));
            Assert.That(rejects, Is.Empty);
        }

        [Test]
        public void StoreSetJournalScope_MayBeManifestSubsetAndOnlyScopedBaselinesCarryBoundary()
        {
            var stores = new[]
            {
                RegisterServerStore("map"),
                RegisterServerStore("units"),
                RegisterServerStore("profile"),
            };
            var fixture = CreateProtocolFixture(stores);
            var journal = new RuntimeCommandJournal(
                () => 0d);
            var scope = new RuntimeCommandJournalScope(
                "map",
                "units");
            journal.ConfigureWindow(
                "world",
                scope,
                new RuntimeCommandJournalRetentionPolicy(
                    maxEntries: 10,
                    maxPayloadBytes: 1_000,
                    maxAgeSeconds: 100d));
            var boundary = new RuntimeCheckpointBoundary(
                "world",
                0,
                0,
                CHECKPOINT_HASH);
            var manifests =
                new List<RuntimeSessionManifestSnapshot>();
            var chunks = new List<RuntimeBaselineChunk>();
            using var coordinator =
                new RuntimeProtocolServerCoordinator(
                    fixture.CreateServerContext(
                        CreateBus(journal),
                        scope,
                        () => boundary),
                    new RuntimeProtocolServerOutput(
                        (_, manifest) =>
                            manifests.Add(manifest),
                        (_, _, _) => { },
                        (_, chunk) => chunks.Add(chunk),
                        (_, _) => { },
                        (_, _) => { },
                        (in RuntimeReliableDeltaTransportEnvelope _) =>
                            true,
                        (in RuntimeBaselineChunk _) =>
                            RuntimeProtocol.BASELINE_CHUNK_BYTES,
                        journalBatch: (_, _) => { }),
                    firstSessionId: 91);
            coordinator.AddConnection(1);

            Assert.That(
                coordinator.ReceiveHello(
                    1,
                    fixture.Manifest.Descriptor,
                    clientNonce: 1).Accepted,
                Is.True);
            Assert.That(
                coordinator.ReceiveReady(
                    1,
                    manifests.Single().SessionId).Accepted,
                Is.True);

            Assert.That(
                chunks.Where(
                        value =>
                            value.Store.StoreId.Equals(
                                new FixedString32Bytes("map"))
                            || value.Store.StoreId.Equals(
                                new FixedString32Bytes("units")))
                    .All(
                        value =>
                            value.CheckpointHash
                            == CHECKPOINT_HASH),
                Is.True);
            Assert.That(
                chunks.Where(
                        value =>
                            value.Store.StoreId.Equals(
                                new FixedString32Bytes("profile")))
                    .All(
                        value =>
                            string.IsNullOrEmpty(
                                value.CheckpointHash)),
                Is.True);
        }

        [Test]
        public void ClientCoordinator_UnscopedManifestStorePublishesWithCheckpointGroupButNeedsNoBoundary()
        {
            var stores = new[]
            {
                new NetStoreRef(
                    new FixedString32Bytes("map"),
                    1),
                new NetStoreRef(
                    new FixedString32Bytes("profile"),
                    1),
            };
            var fixture = CreateProtocolFixture(stores);
            using var coordinator =
                new RuntimeProtocolClientCoordinator(
                    fixture.CreateClientContext(
                        CreateBus(),
                        new RuntimeCommandJournalScope("map"),
                        _ => { }),
                    new RuntimeProtocolClientOutput(
                        (_, _) => { },
                        _ => { },
                        (_, _) => { },
                        _ => { },
                        _ => { },
                        _ => { },
                        _ => { }),
                    clientNonce: 92);
            var session = BeginClientSession(
                coordinator,
                fixture,
                sessionId: 93);
            var boundary = new RuntimeCheckpointBoundary(
                "world",
                0,
                0,
                CHECKPOINT_HASH);

            SendBaseline(
                coordinator,
                fixture,
                session.SessionId,
                stores[0],
                baselineId: 1,
                deliverySequence: 1,
                boundary);
            var publication = SendBaseline(
                coordinator,
                fixture,
                session.SessionId,
                stores[1],
                baselineId: 1,
                deliverySequence: 1,
                boundary: null);

            Assert.That(
                publication.Kind,
                Is.EqualTo(
                    RuntimeClientReceiveResultKind.Buffered));
            Assert.That(
                _replica.Stores.TryGetRuntimeStore(
                    stores[0].StoreId,
                    stores[0].StoreGeneration,
                    StoreRealm.Client,
                    out _),
                Is.True);
            Assert.That(
                _replica.Stores.TryGetRuntimeStore(
                    stores[1].StoreId,
                    stores[1].StoreGeneration,
                    StoreRealm.Client,
                    out _),
                Is.True);
            Assert.That(coordinator.IsReplicaReady, Is.False);

            var completion =
                coordinator.ReceiveJournalBatch(
                    new RuntimeCommandJournalBatch(
                        session.SessionId,
                        boundary.GroupId,
                        boundary.CheckpointHash,
                        boundary.JournalCursor,
                        boundary.JournalCursor,
                        Array.Empty<
                            RuntimeCommandJournalEntry>(),
                        completesCatchup: true));

            Assert.That(completion.Succeeded, Is.True);
            Assert.That(coordinator.IsReplicaReady, Is.True);
        }

        [Test]
        public void ReliableProjection_IgnoresObjectInterestForScopedStoreButKeepsItForOrdinaryStore()
        {
            var stores = _scope.Session.Stores;
            var scopedStore = stores.GetOrAddRuntimeStore(new FixedString32Bytes("map"));
            var ordinaryStore = stores.GetOrAddRuntimeStore(new FixedString32Bytes("profile"));
            var fixture = CreateProtocolFixture(
                new NetStoreRef(scopedStore.Id, scopedStore.StoreGeneration),
                new NetStoreRef(ordinaryStore.Id, ordinaryStore.StoreGeneration));
            var context = fixture.CreateServerContext(
                CreateBus(),
                new RuntimeCommandJournalScope("map"),
                () => new RuntimeCheckpointBoundary(
                    "world",
                    0,
                    0,
                    CHECKPOINT_HASH),
                (_, _, _) => false);
            scopedStore.Create();
            scopedStore.Create();
            ordinaryStore.Create();
            ordinaryStore.Create();

            var scopedProjection =
                RuntimeProjectedStoreSnapshotBuilder.Build(
                    scopedStore,
                    connectionId: 1,
                    context
                        .IsObjectVisibleForReliableProjection);
            var ordinaryProjection =
                RuntimeProjectedStoreSnapshotBuilder.Build(
                    ordinaryStore,
                    connectionId: 1,
                    context
                        .IsObjectVisibleForReliableProjection);

            Assert.That(scopedProjection.Count, Is.EqualTo(2));
            Assert.That(ordinaryProjection.Count, Is.Zero);
        }

        [Test]
        public void ClientJournalContext_RequiresExplicitPlaybackCompletionHook()
        {
            var store = new NetStoreRef(
                new FixedString32Bytes("map"),
                1);
            var fixture = CreateProtocolFixture(store);

            Assert.Throws<InvalidOperationException>(
                () => fixture.CreateClientContext(
                    CreateBus(),
                    new RuntimeCommandJournalScope("map"),
                    completeJournalCatchup: null));
        }

        [Test]
        public void ServerJournalContext_RequiresCheckpointBoundaryProvider()
        {
            var store = RegisterServerStore("map");
            var fixture = CreateProtocolFixture(store);

            Assert.Throws<InvalidOperationException>(
                () => fixture.CreateServerContext(
                    CreateBus(),
                    new RuntimeCommandJournalScope("map"),
                    checkpointBoundaryProvider: null));
        }

        [Test]
        public void SessionWideJournalScope_RejectsManifestThatOmitsActiveAuthoritativeStore()
        {
            var map = RegisterServerStore("map");
            RegisterServerStore("units");
            var fixture = CreateProtocolFixture(map);
            var journal = new RuntimeCommandJournal(
                () => 0d);
            journal.ConfigureWindow(
                "world",
                RuntimeCommandJournalScope.Session,
                new RuntimeCommandJournalRetentionPolicy(
                    maxEntries: 10,
                    maxPayloadBytes: 1_000,
                    maxAgeSeconds: 100d));

            Assert.Throws<InvalidOperationException>(
                () => fixture.CreateServerContext(
                    CreateBus(journal),
                    RuntimeCommandJournalScope.Session,
                    () => new RuntimeCheckpointBoundary(
                        "world",
                        0,
                        0,
                        CHECKPOINT_HASH)));
        }

        [Test]
        public void ServerCoordinator_FreezesEveryBaselineBeforePublicationCallbacks()
        {
            var first = RegisterServerStore("first");
            var second = RegisterServerStore("second");
            var fixture = CreateProtocolFixture(first, second);
            var before = _scope.Session.Stores.GetRuntimeStore(second.StoreId, StoreRealm.Server).StoreRevision;
            RuntimeSessionManifestSnapshot manifest = null;
            var sent = new Dictionary<NetStoreRef, ulong>();
            using var coordinator = new RuntimeProtocolServerCoordinator(fixture.CreateServerContext(CreateBus(), null, null), new RuntimeProtocolServerOutput((_, value) => manifest = value, (_, _, _) => { }, (_, chunk) => sent[chunk.Store] = chunk.StoreRevision, (_, _) => { }, (_, _) => { }, (in RuntimeReliableDeltaTransportEnvelope _) => true, (in RuntimeBaselineChunk _) => RuntimeProtocol.BASELINE_CHUNK_BYTES));
            var changed = false;
            coordinator.BaselineStarted += (_, _, _) =>
            {
                if (changed)
                    return;
                changed = true;
                var store = _scope.Session.Stores.GetRuntimeStore(second.StoreId, StoreRealm.Server);
                store.TakeRootRW();
                store.FlushToQuiescence();
            };
            coordinator.AddConnection(1);
            Assert.That(coordinator.ReceiveHello(1, fixture.Manifest.Descriptor, 2).Accepted, Is.True);
            Assert.That(coordinator.ReceiveReady(1, manifest.SessionId).Accepted, Is.True);
            Assert.That(sent[second], Is.EqualTo(before));
            Assert.That(_scope.Session.Stores.GetRuntimeStore(second.StoreId, StoreRealm.Server).StoreRevision, Is.GreaterThan(before));
        }

        [Test]
        public void ServerCoordinator_SplitsCatchupByActualTransportBudget()
        {
            var store = RegisterServerStore("map");
            var fixture = CreateProtocolFixture(store);
            var journal = new RuntimeCommandJournal(() => 0d);
            var scope = new RuntimeCommandJournalScope("map");
            journal.ConfigureWindow("world", scope, new RuntimeCommandJournalRetentionPolicy(32, 1024 * 1024, 60));
            var bus = CreateBus(journal);
            var recovery = CreateRecoveryCheckpoint("world", 0, 0, new byte[] { 1 });
            for (var index = 0; index < 3; index++)
            {
                bus.AppendOutcomeBatch(1, new RuntimeEncodedCommand(COMMAND_TYPE_ID, 1, new byte[100]), scope);
            }
            RuntimeSessionManifestSnapshot manifest = null;
            var batches = new List<RuntimeCommandJournalBatch>();
            using var coordinator = new RuntimeProtocolServerCoordinator(fixture.CreateServerContext(bus, scope, () => recovery.Boundary), new RuntimeProtocolServerOutput((_, value) => manifest = value, (_, _, _) => { }, (_, _) => { }, (_, _) => { }, (_, _) => { }, (in RuntimeReliableDeltaTransportEnvelope _) => true, (in RuntimeBaselineChunk _) => RuntimeProtocol.BASELINE_CHUNK_BYTES, journalBatch: (_, batch) => batches.Add(batch), journalBatchFitsTransport: batch => batch.Entries.Count <= 1));
            coordinator.AddConnection(1);
            Assert.That(coordinator.ReceiveHello(1, fixture.Manifest.Descriptor, 2).Accepted, Is.True);
            Assert.That(coordinator.ReceiveReady(1, manifest.SessionId).Accepted, Is.True);
            Assert.That(batches.Count, Is.EqualTo(3));
            Assert.That(batches[0].FromCursor, Is.Zero);
            Assert.That(batches[0].CompletesCatchup, Is.False);
            Assert.That(batches[1].CompletesCatchup, Is.False);
            Assert.That(batches[2].ScannedThroughCursor, Is.EqualTo(3));
            Assert.That(batches[2].CompletesCatchup, Is.True);
            bus.AppendOutcomeBatch(2, new RuntimeEncodedCommand(COMMAND_TYPE_ID, 1, new byte[100]), scope);
            Assert.That(batches.Count, Is.EqualTo(4));
            Assert.That(batches[3].Entries.Count, Is.EqualTo(1));
        }

        private NetStoreRef RegisterServerStore(
            string storeId)
        {
            var store = _scope.Session.Stores.GetOrAddRuntimeStore(
                new FixedString32Bytes(storeId),
                StoreNetDir.S2C);
            return new NetStoreRef(
                store.Id,
                store.StoreGeneration);
        }

        private static RuntimeSessionManifestSnapshot
            BeginClientSession(
                RuntimeProtocolClientCoordinator coordinator,
                ProtocolFixture fixture,
                ulong sessionId)
        {
            coordinator.BeginHandshake();
            var session =
                fixture.Manifest.CreateSnapshot(sessionId);
            var result = coordinator.ReceiveManifest(
                session.SessionId,
                session.Descriptor,
                session.CopyAssets(),
                session.CopyStores());
            Assert.That(result.Accepted, Is.True);
            return session;
        }

        private static RuntimeClientReceiveResult
            SendBaseline(
                RuntimeProtocolClientCoordinator coordinator,
                ProtocolFixture fixture,
                ulong sessionId,
                in NetStoreRef store,
                ulong baselineId,
                ulong deliverySequence,
                RuntimeCheckpointBoundary? boundary)
        {
            var payload =
                new RuntimeStoreBaselineCodec(
                        fixture.PatchCodecs)
                    .Encode(
                        new RuntimeStoreBaselinePayload
                        {
                            Store = store,
                            BaselineId = baselineId,
                            StoreRevision = 0,
                            RootPatch = new RuntimeObjectPatch(fixture.PatchCodecs.SchemaHash),
                        });
            var chunks = RuntimeBaselineChunker.Split(
                sessionId,
                store,
                baselineId,
                deliverySequence,
                0,
                payload,
                boundary);
            RuntimeClientReceiveResult result = default;
            for (var i = 0; i < chunks.Count; i++)
            {
                result = coordinator.ReceiveBaselineChunk(
                    chunks[i],
                    i * 0.01d);
            }

            return result;
        }

        private ProtocolFixture
            CreateProtocolFixture(
                params NetStoreRef[] stores)
        {
            return new ProtocolFixture(_scope.Session, _replica, stores);
        }

        private static void AssertReceiveFailure(
            in RuntimeCheckpointBoundary boundary,
            RuntimeCommandJournalBatch batch,
            RuntimeCommandJournalReceiveStatus expected)
        {
            var receiver = new RuntimeCommandJournalCatchupReceiver(
                1,
                boundary,
                new RuntimeCommandJournalScope("map"),
                CreateBus());

            var result = receiver.Receive(batch);

            Assert.That(result.Status, Is.EqualTo(expected));
            Assert.That(receiver.NeedsResync, Is.True);
        }

        private static RuntimeRecoveryCheckpoint
            CreateRecoveryCheckpoint(
                string groupId,
                long completedTick,
                ulong cursor,
                byte[] payload)
        {
            var pages = RuntimeReplayCheckpointPageUtils.Split(
                payload);
            var section = new RuntimeReplayCheckpointSection(
                1,
                1,
                pages,
                payload.Length,
                RuntimeReplayHash.CalculateSha256(
                    pages,
                    payload.Length));
            var envelope = RuntimeReplayCheckpointCodec.Create(
                completedTick,
                cursor,
                CHECKPOINT_HASH,
                new[] { section });
            return new RuntimeRecoveryCheckpoint(
                new RuntimeCheckpointBoundary(
                    groupId,
                    completedTick,
                    cursor,
                    RuntimeReplayHash.ToHex(
                        envelope.OverallHash)),
                envelope);
        }

        private static RuntimeCommandJournalEntry Entry(
            long tick,
            ulong sequence,
            string storeId,
            int value)
        {
            return Entry(tick, sequence, new[] { storeId }, value);
        }

        private static RuntimeCommandJournalEntry Entry(
            long tick,
            ulong sequence,
            string[] storeIds,
            int value)
        {
            return new RuntimeCommandJournalEntry(
                tick,
                sequence,
                Encode(value),
                new RuntimeCommandJournalScope(storeIds));
        }

        private static RuntimeEncodedCommand Encode(int value)
        {
            return new RuntimeEncodedCommand(
                COMMAND_TYPE_ID,
                1,
                BitConverter.GetBytes(value));
        }

        private static RuntimeCommandsBus CreateBus(
            RuntimeCommandJournal journal = null)
        {
            var registry = new RuntimeReplayCommandRegistry();
            registry.Register<RuntimeCommandJournalNetworkTestCommand>(
                COMMAND_TYPE_ID,
                "tests.network-journal.command",
                1,
                (command, _) =>
                    BitConverter.GetBytes(
                        command.Get<RuntimeCommandJournalNetworkTestCommand>().Value),
                (payload, _) =>
                {
                    var command = new GameRuntimeCommand();
                    command.AddOrReplace(
                        new RuntimeCommandJournalNetworkTestCommand
                        {
                            Value = BitConverter.ToInt32(payload, 0),
                        });
                    return command;
                });
            registry.Seal();
            return new RuntimeCommandsBus(
                RuntimeCommandsBusMode.ExternalTickBarrier,
                registry,
                journal: journal);
        }

        private static RuntimeSessionDescriptor CreateDescriptor(
            ushort version)
        {
            return new RuntimeSessionDescriptor
            {
                ContentTypeCatalogHash = RuntimeSessionDescriptorTestData.ContentTypeCatalogHash,
                ProtocolVersion = version,
                BuildId = "build",
                RuntimeSchemaHash = "schema",
                AssetCatalogHash = "assets",
                ResourceCatalogHash = "resources",
                StateStreamCatalogHash = "streams",
            };
        }

        private class ProtocolFixture
        {
            private readonly RuntimeSessionContext _authority;
            private readonly RuntimeSessionContext _replica;

            public readonly GameAssetLibraryLock AssetLock;
            public readonly RuntimeSessionAssetCatalog AssetCatalog;
            public readonly RuntimePatchCodecRegistry PatchCodecs;
            public readonly GameAssetTemplateCache Templates;
            public readonly RuntimeReplicationPolicyRegistry Policies;
            public readonly RuntimeStateStreamProfileRegistry Streams;
            public readonly RuntimeSessionManifestTemplate Manifest;

            public ProtocolFixture(
                RuntimeSessionContext authority,
                RuntimeSessionContext replica,
                IReadOnlyList<NetStoreRef> stores)
            {
                _authority = authority;
                _replica = replica;
                if (stores == null || stores.Count == 0)
                {
                    throw new ArgumentException(
                        "A protocol fixture requires at least one store.",
                        nameof(stores));
                }

                AssetLock =
                    CreateDummyAssetLock().Seal();
                AssetCatalog =
                    RuntimeSessionAssetCatalog.FromLock(
                        AssetLock);
                PatchCodecs =
                    new RuntimePatchCodecRegistry(
                        "journal-coordinator-tests");
                Templates = new GameAssetTemplateCache(
                    PatchCodecs,
                    RuntimeTemplatePatchCodecContext.Instance);
                Policies =
                    new RuntimeReplicationPolicyRegistry();
                Policies.Seal(Array.Empty<uint>());
                Streams =
                    RuntimeStateStreamProfileRegistry
                        .CreateEmptySealed();
                var storeCatalog =
                    new RuntimeStoreCatalogEntry[
                        stores.Count];
                for (var i = 0; i < stores.Count; i++)
                {
                    storeCatalog[i] =
                        new RuntimeStoreCatalogEntry
                        {
                            StoreId = stores[i].StoreId,
                            StoreGeneration =
                                stores[i].StoreGeneration,
                        };
                }

                var descriptor =
                    new RuntimeSessionDescriptor
                    {
                        ContentTypeCatalogHash = RuntimeSessionDescriptorTestData.ContentTypeCatalogHash,
                        ProtocolVersion =
                            RuntimeProtocol.VERSION,
                        BuildId =
                            "journal-coordinator-tests",
                        RuntimeSchemaHash =
                            PatchCodecs.SchemaHash,
                        AssetCatalogHash =
                            RuntimeSessionCatalogHasher
                                .CalculateAssets(
                                    AssetCatalog
                                        .ManifestEntries),
                        ResourceCatalogHash = "resources",
                        StateStreamCatalogHash =
                            Streams.CatalogHash,
                    };
                Manifest =
                    new RuntimeSessionManifestTemplate(
                        descriptor,
                        AssetCatalog.ManifestEntries,
                        storeCatalog);
            }

            public RuntimeProtocolContext
                CreateClientContext(
                    RuntimeCommandsBus bus,
                    RuntimeCommandJournalScope scope,
                    RuntimeJournalCatchupCompletion
                        completeJournalCatchup,
                    RuntimeCheckpointStageRestore
                        restoreCheckpointStage = null)
            {
                return new RuntimeProtocolContext(
                    RuntimeSessionClientExpectation
                        .FromServerTemplate(Manifest),
                    AssetCatalog,
                    AssetLock,
                    Templates,
                    PatchCodecs,
                    Policies,
                    _replica.World,
                    Streams,
                    commandsBus: bus,
                    journalSubscriptionScope: scope,
                    completeJournalCatchup:
                        completeJournalCatchup,
                    restoreCheckpointStage:
                        restoreCheckpointStage,
                    life: _replica.CurrentLife);
            }

            public RuntimeProtocolContext
                CreateServerRecoveryContext(
                    RuntimeCommandsBus bus,
                    RuntimeCommandJournalScope scope,
                    RuntimeRecoveryCheckpointProvider
                        recoveryCheckpointProvider)
            {
                return new RuntimeProtocolContext(
                    Manifest,
                    AssetCatalog,
                    AssetLock,
                    Templates,
                    PatchCodecs,
                    Policies,
                    _authority.World,
                    Streams,
                    commandsBus: bus,
                    journalSubscriptionScope: scope,
                    recoveryCheckpointProvider:
                        recoveryCheckpointProvider,
                    life: _authority.CurrentLife);
            }

            public RuntimeProtocolContext
                CreateServerContext(
                    RuntimeCommandsBus bus,
                    RuntimeCommandJournalScope scope,
                    RuntimeCheckpointBoundaryProvider
                        checkpointBoundaryProvider,
                    RuntimeObjectVisibility
                        isObjectVisible = null)
            {
                return new RuntimeProtocolContext(
                    Manifest,
                    AssetCatalog,
                    AssetLock,
                    Templates,
                    PatchCodecs,
                    Policies,
                    _authority.World,
                    Streams,
                    commandsBus: bus,
                    isObjectVisible: isObjectVisible,
                    checkpointBoundaryProvider:
                        checkpointBoundaryProvider,
                    journalSubscriptionScope: scope,
                    life: _authority.CurrentLife);
            }

            private static GameAssetLibraryLock
                CreateDummyAssetLock()
            {
                var result =
                    new GameAssetLibraryLock();
                var key = new GameAssetKey(
                    "tests",
                    "network",
                    "dummy",
                    "1.0.0");
                result.Set(
                    key,
                    new GameAssetLibraryLockEntry(
                        key,
                        UnityEngine.Hash128.Parse(
                            "11111111111111111111111111111111"),
                        "dummy-content"));
                return result;
            }
        }
    }
}
