using System;
using System.Collections.Generic;
using System.Linq;
using DingoGameObjectsCMS.Protocol;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;
using DingoGameObjectsCMS.RuntimeObjects.Stores;
using DingoGameObjectsCMS.Sessions;
using DingoGameObjectsCMS.Stores;
using DingoGameObjectsCMS.Transport;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using Unity.Collections;
using Unity.Entities;

namespace DingoGameObjectsCMS.Tests.Editor
{
    public class RuntimeTransportSessionLifecycleTests
    {
        private static readonly FixedString32Bytes STORE_ID = new("stage5-test");
        private static readonly RuntimeTransportAddress ADDRESS = new("fixture", 5);

        [Test]
        public void DeferredRemoteCommandPreservesWireOrderAndAllowsIndependentApplicationMessages()
        {
            using var fixture = new RuntimeTransportSessionFixture(1100);
            var commands = 0;
            using var server = fixture.CreateAuthority("A", CreateCommandRegistry(() => commands++));
            using var client = fixture.CreateParticipant("A");
            fixture.Attach(server, client);
            fixture.Pump(server, client, 10);
            Assert.That(client.IsReplicaReady, Is.True);

            var order = new List<RuntimeWireKind>();
            fixture.Listener.EventReceived += message =>
            {
                if (message.Kind == RuntimeTransportEventKind.Payload && RuntimeWireCodec.TryReadHeader(new RuntimeWireReader(message.Payload), out var header))
                    order.Add(header.Kind);
            };
            Action complete = null;
            server.ScheduleRemoteCommand = (_, _, value, dispatch) => complete = () => dispatch(value);
            var applications = 0;
            server.ApplicationMessageReceived += (_, _, _) => applications++;
            SendCommand(fixture, client, 1, 7);
            Assert.That(client.SendApplicationMessage(13, default), Is.EqualTo(RuntimeTransportSendResult.Accepted));
            fixture.Listener.Poll();

            Assert.That(order, Is.EqualTo(new[] { RuntimeWireKind.CommandEnvelope, RuntimeWireKind.Application }));
            Assert.That(applications, Is.EqualTo(1));
            Assert.That(commands, Is.Zero);
            Assert.That(complete, Is.Not.Null);
            complete();
            complete();
            Assert.That(commands, Is.EqualTo(1));

            SendCommand(fixture, client, 2, 7);
            fixture.Listener.Poll();
            server.SuspendRuntime();
            complete();
            Assert.That(commands, Is.EqualTo(1));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void CompleteFragmentedCommandSchedulesOnceOnlyOnARemoteLink(bool sharesAuthority)
        {
            using var fixture = new RuntimeTransportSessionFixture(1100);
            var effects = 0;
            using var server = fixture.CreateAuthority("A", CreateCommandRegistry(() => effects++));
            using var client = fixture.CreateParticipant("A", sharesAuthority);
            fixture.Attach(server, client, sharesAuthority);
            fixture.Pump(server, client, 10);
            Assert.That(server.GetReadyConnections(), Has.Count.EqualTo(1));
            var scheduled = 0;
            server.ScheduleRemoteCommand = (_, _, value, dispatch) => { scheduled++; dispatch(value); };

            var command = new RuntimeCommandEnvelope { CommandTypeId = 1, ClientSequence = 1, ExpectedStoreGeneration = fixture.AuthorityStore.StoreGeneration, Payload = new byte[] { 7 } };
            using var packet = new RuntimeWireWriter();
            RuntimeWireCodec.Pack(new RtCommandEnvelope { SessionId = client.SessionId, Value = command }, packet, client.AuthorityGeneration, client.SessionId);
            var bytes = packet.ToArray();
            var split = bytes.Length / 2;
            SendPart(0, split);
            Assert.That(scheduled, Is.Zero);
            SendPart(split, bytes.Length - split);
            Assert.That(scheduled, Is.EqualTo(sharesAuthority ? 0 : 1));
            Assert.That(effects, Is.EqualTo(scheduled));

            void SendPart(int offset, int count)
            {
                using var part = new RuntimeWireWriter();
                RuntimeWireCodec.WriteHeader(part, RuntimeWireKind.ReliableFragment, client.AuthorityGeneration, client.SessionId);
                part.WriteULong(ulong.MaxValue);
                part.WriteInt(bytes.Length);
                part.WriteInt(offset);
                part.WriteBytes(bytes, offset, count);
                Assert.That(fixture.Client.Send(fixture.Connection, RuntimeTransportDelivery.ReliableOrdered, part.ToArraySegment()), Is.EqualTo(RuntimeTransportSendResult.Accepted));
                fixture.Listener.Poll();
            }
        }

        [Test]
        public void WrongInstanceTerminatesBeforeParticipantIsObservedAndCanConnectAgain()
        {
            using var fixture = new RuntimeTransportSessionFixture(1100);
            using var server = fixture.CreateAuthority("A");
            using var other = fixture.CreateParticipant("B");
            var terminal = new List<string>();
            var observed = new List<int>();
            other.TransportTerminated += terminal.Add;
            server.TransportConnected += (id, _) => observed.Add(id);
            fixture.Attach(server, other);

            fixture.Pump(server, other, 10);

            Assert.That(terminal, Has.Count.EqualTo(1));
            StringAssert.Contains("Expected instance 'B', endpoint serves 'A'", terminal[0]);
            Assert.That(observed, Is.Empty);
            Assert.That(server.GetReadyConnections(), Is.Empty);
            Assert.That(other.IsReplicaReady, Is.False);

            other.Dispose();
            using var replacement = fixture.CreateParticipant("A");
            fixture.Reconnect(replacement);
            fixture.Pump(server, replacement, 10);
            Assert.That(replacement.IsReplicaReady, Is.True);
            Assert.That(observed, Has.Count.EqualTo(1));
            Assert.That(terminal, Has.Count.EqualTo(1));
        }

        [Test]
        public void EarlyCommandAndIncompatibleManifestCannotAdmitParticipantBeforeCompatibleReconnectAcknowledgesBaseline()
        {
            using var fixture = new RuntimeTransportSessionFixture(1100);
            var applications = 0;
            using var server = fixture.CreateAuthority("A", CreateCommandRegistry(() => applications++));
            using var incompatible = fixture.CreateParticipant("A", requiredStoreId: "stage5-other");
            var terminal = new List<string>();
            var admitted = new List<(int Connection, ulong Session)>();
            var baselines = new List<int>();
            var wireCommands = ObserveMessages<RtCommandEnvelope>(fixture.Listener);
            var outcomes = new List<(ulong Session, ulong Sequence, RuntimeCommandRejectCode Code)>();
            server.CommandResultProduced += (_, session, result) => outcomes.Add((session, result.ClientSequence, result.RejectCode));
            var acks = ObserveMessages<RtStoreAck>(fixture.Listener);
            var manifest = default(RtSessionManifest);
            incompatible.TransportTerminated += terminal.Add;
            server.AdmitParticipant = (id, session) =>
            {
                admitted.Add((id, session));
                return true;
            };
            server.BaselineStarted += (id, _, _) => baselines.Add(id);

            void SendEarlyCommand(RuntimeTransportEvent value)
            {
                if (value.Kind != RuntimeTransportEventKind.Payload)
                    return;
                var reader = new RuntimeWireReader(value.Payload);
                if (!RuntimeWireCodec.TryReadHeader(reader, out var header) || header.Kind != RuntimeWireKind.SessionManifest)
                    return;
                manifest = reader.Read<RtSessionManifest>();
                Assert.That(header.SessionId, Is.EqualTo(manifest.SessionId).And.Not.Zero);
                Assert.That(header.Authority, Is.EqualTo(server.AuthorityGeneration));
                // This observer precedes the SDK client. The genuine negotiated identity is
                // already on the wire, but the client has yet to validate the manifest.
                SendCommand(fixture, header.SessionId, header.Authority, 1, 7);
                fixture.Listener.Poll();
            }

            fixture.Client.EventReceived += SendEarlyCommand;
            fixture.Attach(server, incompatible);
            fixture.Pump(server, incompatible, 10);
            fixture.Client.EventReceived -= SendEarlyCommand;

            Assert.That(wireCommands.Single().SessionId, Is.EqualTo(manifest.SessionId));
            Assert.That(outcomes, Is.EqualTo(new[] { (manifest.SessionId, 1UL, RuntimeCommandRejectCode.SessionNotReady) }));
            Assert.That(manifest.Stores.Single().StoreId, Is.EqualTo(STORE_ID));
            StringAssert.Contains("InvalidManifest", terminal.Single());
            StringAssert.Contains("Manifest StoreId set does not match", terminal[0]);
            Assert.That(admitted, Is.Empty);
            Assert.That(baselines, Is.Empty);
            Assert.That(acks, Is.Empty);
            Assert.That(applications, Is.Zero);
            Assert.That(server.GetReadyConnections(), Is.Empty);
            Assert.That(incompatible.IsReplicaReady, Is.False);
            Assert.That(fixture.Replica.Stores.GetRuntimeStore(STORE_ID, StoreRealm.Client), Is.Null);

            incompatible.Dispose();
            fixture.ReplaceReplicaRuntime();
            using var compatible = fixture.CreateParticipant("A");
            fixture.Reconnect(compatible);
            fixture.Pump(server, compatible, 10);

            Assert.That(compatible.IsReplicaReady, Is.True);
            Assert.That(compatible.SessionId, Is.Not.EqualTo(manifest.SessionId));
            Assert.That(admitted, Is.EqualTo(new[] { (compatible.AssignedConnectionId, compatible.SessionId) }));
            Assert.That(baselines, Is.EqualTo(new[] { compatible.AssignedConnectionId }));
            var store = new NetStoreRef(STORE_ID, fixture.AuthorityStore.StoreGeneration);
            var ack = acks.Single();
            Assert.That(ack.SessionId, Is.EqualTo(compatible.SessionId));
            Assert.That(ack.Store, Is.EqualTo(store));
            Assert.That(server.TryGetConnectionStoreState(compatible.AssignedConnectionId, store, out var replication), Is.True);
            Assert.That(replication.BaselineId, Is.EqualTo(ack.BaselineId).And.Not.Zero);
            Assert.That(replication.ActiveBaseline, Is.Null);
            Assert.That(replication.NeedsBaseline, Is.False);
            SendCommand(fixture, compatible, 1, 7);
            fixture.Listener.Poll();
            Assert.That(applications, Is.EqualTo(1));
            Assert.That(outcomes, Has.Count.EqualTo(2));
            Assert.That(outcomes[1], Is.EqualTo((compatible.SessionId, 1UL, RuntimeCommandRejectCode.None)));
            var descriptor = manifest.Descriptor;
            TestContext.WriteLine($"A06 wire={RuntimeWireCodec.VERSION} protocol={descriptor.ProtocolVersion} schema={descriptor.RuntimeSchemaHash} content={descriptor.ContentTypeCatalogHash} assets={descriptor.AssetCatalogHash} stateStreams={descriptor.StateStreamCatalogHash} reliable={fixture.Listener.GetMaxPayloadBytes(RuntimeTransportDelivery.ReliableOrdered)} maxBaseline={RuntimeProtocol.MAX_BASELINE_BYTES} maxPending={RuntimeProtocol.MAX_PENDING_ENVELOPE_BYTES}");
            TestContext.WriteLine($"A06 early session={manifest.SessionId} command={outcomes[0].Code} manifest store={STORE_ID} rejection=InvalidManifest pre-admission; fresh connection={compatible.AssignedConnectionId} session={compatible.SessionId} ACK={ack.BaselineId}/{ack.DeliverySequence} applications={applications} outcome={outcomes[1].Code}");
        }

        [Test]
        public void RequiredContentMismatchRejectsBeforeAdmissionAndCompatibleReconnectCanApplyACommand()
        {
            using var fixture = new RuntimeTransportSessionFixture(1100);
            var expected = new string('a', 64);
            var changed = new string('b', 64);
            var applications = 0;
            var admissions = 0;
            using var server = fixture.CreateAuthority("A", CreateCommandRegistry(() => applications++), expected);
            using var incompatible = fixture.CreateParticipant("A", requiredContentHash: changed);
            var terminal = new List<string>();
            var rejects = ObserveMessages<RtProtocolReject>(fixture.Client);
            incompatible.TransportTerminated += terminal.Add;
            server.AdmitParticipant = (_, _) =>
            {
                admissions++;
                return true;
            };

            fixture.Attach(server, incompatible);
            fixture.Pump(server, incompatible, 10);

            var reject = rejects.Single();
            Assert.That(reject.Code, Is.EqualTo(RuntimeProtocolRejectCode.RequiredContentMismatch));
            Assert.That(reject.Detail, Does.Contain(expected).And.Contain(changed));
            Assert.That(terminal.Single(), Does.Contain(nameof(RuntimeProtocolRejectCode.RequiredContentMismatch)));
            Assert.That(server.GetReadyConnections(), Is.Empty);
            Assert.That(incompatible.IsReplicaReady, Is.False);
            Assert.That(admissions, Is.Zero);
            Assert.That(applications, Is.Zero);
            Assert.That(fixture.Replica.Stores.GetRuntimeStore(STORE_ID, StoreRealm.Client), Is.Null);

            incompatible.Dispose();
            fixture.ReplaceReplicaRuntime();
            using var compatible = fixture.CreateParticipant("A", requiredContentHash: expected);
            fixture.Reconnect(compatible);
            fixture.Pump(server, compatible, 10);

            Assert.That(compatible.IsReplicaReady, Is.True);
            Assert.That(admissions, Is.EqualTo(1));
            SendCommand(fixture, compatible, 1, 7);
            fixture.Listener.Poll();
            Assert.That(applications, Is.EqualTo(1));
        }

        [Test]
        public void FragmentedManifestAndBaselinePublishInAnIndependentReplicaAndExposeInspection()
        {
            using var fixture = new RuntimeTransportSessionFixture(512, buildId: new string('b', 2048));
            using var server = fixture.CreateAuthority("A");
            using var client = fixture.CreateParticipant("A");
            fixture.Attach(server, client);

            fixture.Pump(server, client, 16);

            Assert.That(client.IsReplicaReady, Is.True);
            Assert.That(client.AuthorityGeneration, Is.EqualTo(server.AuthorityGeneration));
            Assert.That(server.GetReadyConnections().Single().ConnectionId, Is.EqualTo(client.AssignedConnectionId));
            var replicaStore = fixture.Replica.Stores.GetRuntimeStore(STORE_ID, StoreRealm.Client);
            Assert.That(replicaStore.World, Is.SameAs(fixture.ReplicaWorld));
            Assert.That(replicaStore.StoreGeneration, Is.EqualTo(fixture.AuthorityStore.StoreGeneration));
            var sourceInspection = fixture.Authority.CurrentLife.GetInspection().ReadServerReplication(fixture.AuthorityStore, client.AssignedConnectionId);
            var targetInspection = fixture.Replica.CurrentLife.GetInspection().ReadClientReplication(replicaStore, client.AssignedConnectionId);
            Assert.That((string)sourceInspection["state"], Is.EqualTo("connected"));
            Assert.That((string)targetInspection["state"], Is.EqualTo("ready"));
            Assert.That((string)targetInspection["authorityGeneration"], Is.EqualTo(server.AuthorityGeneration.ToString()));
        }

        [Test]
        public void ClosingRuntimeLivesBeforeEndpointDisposalStillRetiresBothProtocolEndpoints()
        {
            using var fixture = new RuntimeTransportSessionFixture(1100);
            using var server = fixture.CreateAuthority("A");
            using var client = fixture.CreateParticipant("A");
            fixture.Attach(server, client);
            fixture.Pump(server, client, 16);
            Assert.That(client.IsReplicaReady, Is.True);
            var connectionId = server.GetReadyConnections().Single().ConnectionId;
            var authorityLife = fixture.Authority.CurrentLife;
            var replicaLife = fixture.Replica.CurrentLife;
            Assert.That(authorityLife.GetInspection().ReadServerReplication?.Target, Is.SameAs(server));
            Assert.That(replicaLife.GetInspection().ReadClientReplication?.Target, Is.SameAs(client));
            var readiness = new List<bool>();
            var removals = new List<int>();
            var transportTerminals = new List<string>();
            client.ReplicaReadyChanged += readiness.Add;
            client.TransportTerminated += transportTerminals.Add;
            server.ConnectionRemoved += removals.Add;

            fixture.Replica.Dispose();
            fixture.Authority.Dispose();
            Assert.That(replicaLife.IsCurrent, Is.False);
            Assert.That(authorityLife.IsCurrent, Is.False);
            Assert.DoesNotThrow(client.Dispose);
            Assert.DoesNotThrow(server.Dispose);
            fixture.Client.Disconnect(fixture.Connection);
            fixture.Pump(server, client, 2);

            Assert.That(client.IsConnected, Is.False);
            Assert.That(client.IsReplicaReady, Is.False);
            Assert.That(server.GetReadyConnections(), Is.Empty);
            Assert.That(readiness, Is.EqualTo(new[] { false }));
            Assert.That(removals, Is.EqualTo(new[] { connectionId }));
            Assert.That(transportTerminals, Is.Empty);
        }

        [Test]
        public void InspectorReplicationMatchesTheSelectedServerConnectionAfterAcknowledgingItsEmptyBaseline()
        {
            using var content = new RuntimeSessionTestContent();
            using var fixture = new RuntimeTransportSessionFixture(1100, content: content);
            var store = fixture.AuthorityStore;
            var publication = store.DirtyPublishVersion;
            var address = InspectionAddress(fixture.Authority, store);
            var noChannel = RuntimeInspector.Read("replication", address);
            Assert.That(noChannel.Value<string>("state"), Is.EqualTo("channel-unavailable"));

            using var offlineWorld = new World("Inspector offline fixture");
            offlineWorld.GetOrCreateSystemManaged<EndSimulationEntityCommandBufferSystem>();
            using var offline = content.CreateContext(offlineWorld, RuntimeExecutionRole.OfflineAuthoritative);
            offline.BeginLife();
            var offlineStore = offline.Stores.GetOrAddRuntimeStore(STORE_ID);
            offlineStore.FlushToQuiescence();
            var offlineRead = RuntimeInspector.Read("replication", InspectionAddress(offline, offlineStore));
            Assert.That(offlineRead.Value<string>("state"), Is.EqualTo("offline"));

            using var server = fixture.CreateAuthority("A");
            var empty = RuntimeInspector.Read("replication", address);
            Assert.That(empty.Value<string>("state"), Is.EqualTo("no-ready-connections"));
            Assert.That(empty["connections"], Is.Empty);

            using var client = fixture.CreateParticipant("A");
            fixture.Attach(server, client);
            fixture.Pump(server, client, 16);
            var connection = server.GetReadyConnections().Single();
            var reference = new NetStoreRef(store.Id, store.StoreGeneration);
            Assert.That(client.IsReplicaReady, Is.True);
            Assert.That(connection.ConnectionId, Is.EqualTo(client.AssignedConnectionId));
            Assert.That(server.TryGetConnectionStoreState(connection.ConnectionId, reference, out var state), Is.True);
            Assert.That(state.ActiveBaseline, Is.Null);
            Assert.That(state.NeedsBaseline, Is.False);
            Assert.That(state.BaselineId, Is.Not.Zero);
            Assert.That(state.AcknowledgedMembershipCount, Is.Zero);

            var owner = new JObject
            {
                ["connectionId"] = connection.ConnectionId, ["session"] = connection.SessionId,
                ["instanceKey"] = server.InstanceKey, ["authorityGeneration"] = server.AuthorityGeneration.ToString(),
                ["baselineId"] = state.BaselineId, ["storeRevision"] = state.StoreRevision,
                ["projectedRevision"] = state.ProjectedRevision, ["acknowledgedRevision"] = state.AcknowledgedRevision,
                ["projectedObjects"] = state.ProjectedMembershipCount, ["acknowledgedObjects"] = state.AcknowledgedMembershipCount,
                ["pendingReliable"] = state.PendingReliableCount, ["publicationVersion"] = publication
            };
            address["connectionId"] = connection.ConnectionId;
            var connected = RuntimeInspector.Read("replication", address);
            Assert.That(connected.Value<string>("state"), Is.EqualTo("connected"));
            foreach (var field in owner.Properties())
                Assert.That(JToken.DeepEquals(connected[field.Name], field.Value), Is.True, field.Name);

            var wrongAddress = (JObject)address.DeepClone();
            wrongAddress["connectionId"] = connection.ConnectionId + 1;
            var missing = RuntimeInspector.Read("replication", wrongAddress);
            Assert.That(missing.Value<string>("state"), Is.EqualTo("connection-unavailable"));
            wrongAddress["connectionId"] = connection.ConnectionId;
            wrongAddress["storeGeneration"] = store.StoreGeneration + 1;
            var wrongGeneration = RuntimeInspector.Read("replication", wrongAddress);
            Assert.That(wrongGeneration.Value<string>("reason"), Is.EqualTo("store-unavailable"));
            Assert.That(store.DirtyPublishVersion, Is.EqualTo(publication));

            TestContext.Out.WriteLine(new JObject { ["owner"] = owner, ["inspector"] = connected, ["noChannel"] = noChannel,
                ["offline"] = offlineRead, ["empty"] = empty, ["missing"] = missing, ["wrongGeneration"] = wrongGeneration });
        }

        [Test]
        public void InspectorReplicationMatchesReplicaConnectionAndItsPublishedStore()
        {
            using var fixture = new RuntimeTransportSessionFixture(1100);
            using var server = fixture.CreateAuthority("A");
            using var client = fixture.CreateParticipant("A");
            fixture.Attach(server, client);
            fixture.Pump(server, client, 16);

            Assert.That(client.IsReplicaReady, Is.True);
            var store = fixture.Replica.Stores.GetRuntimeStore(STORE_ID, StoreRealm.Client);
            Assert.That(store, Is.Not.Null);
            var revision = store.StoreRevision;
            var publication = store.DirtyPublishVersion;
            var retiredSession = client.SessionId;
            var connectionId = client.AssignedConnectionId;
            var owner = new JObject
            {
                ["connectionId"] = connectionId, ["session"] = retiredSession, ["instanceKey"] = server.InstanceKey,
                ["authorityGeneration"] = client.AuthorityGeneration.ToString(), ["transportGeneration"] = fixture.Connection.Generation,
                ["localStoreRevision"] = revision, ["publicationVersion"] = publication
            };
            var address = InspectionAddress(fixture.Replica, store);
            address["connectionId"] = connectionId;
            var connected = RuntimeInspector.Read("replication", address);
            Assert.That(connected.Value<string>("state"), Is.EqualTo("ready"));
            foreach (var field in owner.Properties())
                Assert.That(JToken.DeepEquals(connected[field.Name], field.Value), Is.True, field.Name);

            var otherAddress = (JObject)address.DeepClone();
            otherAddress["connectionId"] = connectionId + 1;
            var wrong = RuntimeInspector.Read("replication", otherAddress);
            Assert.That(wrong.Value<string>("state"), Is.EqualTo("connection-unavailable"));
            Assert.That(store.StoreRevision, Is.EqualTo(revision));
            Assert.That(store.DirtyPublishVersion, Is.EqualTo(publication));

            client.SuspendRuntime();
            server.SuspendRuntime();
            server.ResumeRuntime(fixture.ReplaceAuthorityRuntime());
            client.ResumeRuntime(fixture.ReplaceReplicaRuntime());
            fixture.Pump(server, client, 16);
            Assert.That(client.IsReplicaReady, Is.True);
            Assert.That(client.AssignedConnectionId, Is.EqualTo(connectionId));
            Assert.That(client.SessionId, Is.Not.EqualTo(retiredSession));
            var stale = RuntimeInspector.Read("replication", address);
            Assert.That(stale.Value<string>("reason"), Is.EqualTo("life-unavailable"));

            var replacementStore = fixture.Replica.Stores.GetRuntimeStore(STORE_ID, StoreRealm.Client);
            var replacementAddress = InspectionAddress(fixture.Replica, replacementStore);
            replacementAddress["connectionId"] = connectionId;
            var replacement = RuntimeInspector.Read("replication", replacementAddress);
            Assert.That(replacement.Value<string>("state"), Is.EqualTo("ready"));
            Assert.That(replacement.Value<ulong>("session"), Is.EqualTo(client.SessionId));
            TestContext.Out.WriteLine(new JObject { ["owner"] = owner, ["inspector"] = connected, ["otherConnection"] = wrong,
                ["retiredLife"] = stale, ["replacement"] = replacement });
        }

        private static JObject InspectionAddress(RuntimeSessionContext context, RuntimeStore store)
        {
            var scope = new JObject { ["sessionId"] = context.SessionId, ["inspectionSessionId"] = context.InspectionSessionId,
                ["lifeGeneration"] = context.CurrentLife.LifeGeneration };
            var response = RuntimeInspector.Read("stores", scope);
            Assert.That(response.Value<bool>("ok"), Is.True, response.ToString());
            return response["rows"].OfType<JObject>().Single(row => row.Value<string>("storeId") == store.Id.ToString() &&
                row.Value<string>("realm") == store.Realm.ToString() && row.Value<uint>("storeGeneration") == store.StoreGeneration);
        }

        [Test]
        public void SuspendConsumesLateHelloAndResumeStartsFreshHandshakeOnRetainedConnection()
        {
            using var fixture = new RuntimeTransportSessionFixture(1100);
            using var server = fixture.CreateAuthority("A");
            using var client = fixture.CreateParticipant("A");
            var hellos = ObserveMessages<RtSessionHello>(fixture.Listener);
            var manifests = ObserveMessages<RtSessionManifest>(fixture.Client);
            var ready = new List<int>();
            var removed = new List<int>();
            var terminals = new List<string>();
            server.ConnectionReady += (id, _) => ready.Add(id);
            server.ConnectionRemoved += removed.Add;
            client.TransportTerminated += terminals.Add;
            fixture.Attach(server, client);
            fixture.Pump(server, client, 10);
            Assert.That(client.IsReplicaReady, Is.True);
            var connectionId = client.AssignedConnectionId;
            var handle = fixture.Connection;
            var retired = manifests.Single();
            var lateHello = hellos.Single();
            lateHello.ClientNonce = lateHello.ClientNonce == 1 ? 2UL : 1UL;

            server.SuspendRuntime();
            client.SuspendRuntime();
            SendWire(fixture.Client, handle, lateHello);
            fixture.Pump(server, client, 2);
            Assert.That(removed, Is.EqualTo(new[] { connectionId }));
            Assert.That(ready, Is.EqualTo(new[] { connectionId }));
            Assert.That(manifests, Has.Count.EqualTo(1));
            Assert.That(server.GetReadyConnections(), Is.Empty);

            server.ResumeRuntime(fixture.ReplaceAuthorityRuntime());
            client.ResumeRuntime(fixture.ReplaceReplicaRuntime());
            fixture.Pump(server, client, 10);
            Assert.That(client.IsReplicaReady, Is.True);
            Assert.That(fixture.Connection, Is.EqualTo(handle));
            Assert.That(hellos, Has.Count.EqualTo(3));
            Assert.That(manifests, Has.Count.EqualTo(2));
            Assert.That(manifests[1].ClientNonce, Is.EqualTo(hellos[2].ClientNonce).And.Not.EqualTo(retired.ClientNonce));
            Assert.That(manifests[1].SessionId, Is.EqualTo(client.SessionId).And.Not.EqualTo(retired.SessionId));
            Assert.That(ready, Is.EqualTo(new[] { connectionId, connectionId }));
            Assert.That(removed, Is.EqualTo(new[] { connectionId }));
            Assert.That(terminals, Is.Empty);
        }

        [Test]
        public void InputHandlersConsumeSuspendedPacketsAndRejectRetiredSessionAfterResume()
        {
            using var fixture = new RuntimeTransportSessionFixture(1100);
            var authority = fixture.ReplaceAuthorityRuntime();
            using var server = new RuntimeStoreNetServer(authority, "A", Guid.NewGuid());
            using var client = fixture.CreateParticipant("A");
            var receipts = ObserveMessages<RtInputReceipt>(fixture.Client);
            var terminals = new List<string>();
            client.TransportTerminated += terminals.Add;
            fixture.Attach(server, client);
            fixture.Pump(server, client, 10);
            Assert.That(client.IsReplicaReady, Is.True);
            var handle = fixture.Connection;
            var request = new RtInputEnvelope
            {
                SessionId = client.SessionId,
                Value = new RuntimeCommandEnvelope
                {
                    CommandTypeId = 1, ClientSequence = 1,
                    ExpectedStoreGeneration = fixture.AuthorityStore.StoreGeneration,
                    Payload = Array.Empty<byte>()
                }
            };
            SendWire(fixture.Client, handle, request, server.AuthorityGeneration, request.SessionId);
            fixture.Pump(server, client, 2);
            Assert.That(receipts.Single().Value.RejectCode, Is.EqualTo(RuntimeCommandRejectCode.UnknownCommand));
            Assert.That(receipts[0].SessionId, Is.EqualTo(request.SessionId));

            server.SuspendRuntime();
            client.SuspendRuntime();
            SendWire(fixture.Client, handle, request, server.AuthorityGeneration, request.SessionId);
            fixture.Pump(server, client, 2);
            Assert.That(receipts, Has.Count.EqualTo(1));

            server.ResumeRuntime(authority);
            client.ResumeRuntime(fixture.ReplaceReplicaRuntime());
            fixture.Pump(server, client, 10);
            Assert.That(client.IsReplicaReady, Is.True);
            Assert.That(client.SessionId, Is.Not.EqualTo(request.SessionId));
            Assert.That(fixture.Connection, Is.EqualTo(handle));
            Assert.That(fixture.AuthorityStore.StoreGeneration, Is.EqualTo(request.Value.ExpectedStoreGeneration));
            SendWire(fixture.Client, handle, request, server.AuthorityGeneration, request.SessionId);
            fixture.Pump(server, client, 2);
            Assert.That(receipts, Has.Count.EqualTo(1));

            request.SessionId = client.SessionId;
            SendWire(fixture.Client, handle, request, server.AuthorityGeneration, request.SessionId);
            fixture.Pump(server, client, 2);
            Assert.That(receipts, Has.Count.EqualTo(2));
            Assert.That(receipts[1].SessionId, Is.EqualTo(client.SessionId));
            Assert.That(receipts[1].Value.InputSequence, Is.EqualTo(request.Value.ClientSequence));
            Assert.That(receipts[1].Value.RejectCode, Is.EqualTo(RuntimeCommandRejectCode.UnknownCommand));
            Assert.That(terminals, Is.Empty);
        }

        [Test]
        public void ReplicaStatePublicationResumePreservesReplacementManifestHandler()
        {
            using var fixture = new RuntimeTransportSessionFixture(1100);
            using var server = fixture.CreateAuthority("A");
            using var client = fixture.CreateParticipant("A");
            var hellos = ObserveMessages<RtSessionHello>(fixture.Listener);
            var ready = ObserveMessages<RtSessionReady>(fixture.Listener);
            var manifests = ObserveMessages<RtSessionManifest>(fixture.Client);
            var terminals = new List<string>();
            client.TransportTerminated += terminals.Add;
            fixture.Attach(server, client);
            fixture.Pump(server, client, 10);
            Assert.That(client.IsReplicaReady, Is.True);
            Assert.That(ready.Single().SessionId, Is.EqualTo(manifests.Single().SessionId));
            Assert.That(hellos, Has.Count.EqualTo(1));
            var handle = fixture.Connection;
            var oldLife = fixture.Replica.CurrentLife;
            var oldStore = fixture.Replica.Stores.GetRuntimeStore(STORE_ID, StoreRealm.Client);
            var resumes = 0;
            void ResumeDuringPublication(RuntimeExecutionState state)
            {
                if (state.IsReplicaReady || resumes != 0)
                    return;
                resumes++;
                Assert.That(state.Phase, Is.EqualTo(RuntimeExecutionPhase.ClientConnectingReplica));
                Assert.That(oldLife.GetInspection().ReadClientReplication, Is.Null);
                client.ResumeRuntime(fixture.ReplaceReplicaRuntime());
            }

            server.SuspendRuntime();
            fixture.Replica.Execution.State.AddListener(ResumeDuringPublication);
            try
            {
                client.SuspendRuntime();
            }
            finally
            {
                fixture.Replica.Execution.State.RemoveListener(ResumeDuringPublication);
            }
            Assert.That(resumes, Is.EqualTo(1));
            Assert.That(oldLife.IsCurrent, Is.False);
            Assert.That(oldStore.Retired, Is.True);
            Assert.That(fixture.Replica.CurrentLife.GetInspection().ReadClientReplication?.Target, Is.SameAs(client));
            server.ResumeRuntime(fixture.ReplaceAuthorityRuntime());
            fixture.Pump(server, client, 10);
            Assert.That(client.IsReplicaReady, Is.True);
            Assert.That(hellos, Has.Count.EqualTo(2));
            Assert.That(ready, Has.Count.EqualTo(2));
            Assert.That(manifests, Has.Count.EqualTo(2));
            Assert.That(ready[1].SessionId, Is.EqualTo(client.SessionId).And.Not.EqualTo(ready[0].SessionId));

            server.SuspendRuntime();
            client.SuspendRuntime();
            var late = manifests[1];
            var oldSequence = new RuntimeCommandEnvelope { ClientSequence = 1, CommandTypeId = 1, ExpectedStoreGeneration = fixture.AuthorityStore.StoreGeneration, Payload = Array.Empty<byte>() };
            SendWire(fixture.Listener, fixture.ListenerConnection, late, server.AuthorityGeneration, late.SessionId);
            SendWire(fixture.Listener, fixture.ListenerConnection, new RtInputReceipt
            {
                SessionId = late.SessionId, Value = new RuntimeInputReceipt(1, 0, RuntimeCommandRejectCode.UnknownCommand, Array.Empty<RuntimeInputStoreRevision>())
            }, server.AuthorityGeneration, late.SessionId);
            SendWire(fixture.Listener, fixture.ListenerConnection, new RtCommandResult
            {
                SessionId = late.SessionId, ClientSequence = 1, RejectCode = RuntimeCommandRejectCode.None
            }, server.AuthorityGeneration, late.SessionId);
            SendWire(fixture.Listener, fixture.ListenerConnection, new RtServerCommandEnvelope
            {
                SessionId = late.SessionId, Value = oldSequence
            }, server.AuthorityGeneration, late.SessionId);
            fixture.Pump(server, client, 2);
            Assert.That(manifests, Has.Count.EqualTo(3));
            Assert.That(ready, Has.Count.EqualTo(2));
            Assert.That(client.SessionId, Is.Zero);
            Assert.That(client.IsReplicaReady, Is.False);

            server.ResumeRuntime(fixture.ReplaceAuthorityRuntime());
            client.ResumeRuntime(fixture.ReplaceReplicaRuntime());
            fixture.Pump(server, client, 10);
            Assert.That(client.IsReplicaReady, Is.True);
            Assert.That(fixture.Connection, Is.EqualTo(handle));
            Assert.That(hellos, Has.Count.EqualTo(3));
            Assert.That(ready, Has.Count.EqualTo(3));
            Assert.That(manifests, Has.Count.EqualTo(4));
            Assert.That(ready[2].SessionId, Is.EqualTo(client.SessionId).And.Not.EqualTo(late.SessionId));
            Assert.That(terminals, Is.Empty);
        }

        [Test]
        public void ProtocolRemovalResumePreservesReplacementEndpointHandlersAndExactNotificationsAcrossCycles()
        {
            using var content = new RuntimeSessionTestContent();
            using var first = new RuntimeTransportSessionFixture(1100, content: content);
            using var second = new RuntimeTransportSessionFixture(1100, content: content);
            using var server = first.CreateAuthority("A");
            using var firstClient = first.CreateParticipant("A");
            using var secondClient = second.CreateParticipant("A");
            var ready = new List<int>();
            var removed = new List<int>();
            var terminals = new List<string>();
            var resumeFromRemoval = false;
            var nestedResumes = 0;
            server.ConnectionReady += (id, _) => ready.Add(id);
            server.ConnectionRemoved += id =>
            {
                removed.Add(id);
                if (!resumeFromRemoval)
                    return;
                resumeFromRemoval = false;
                nestedResumes++;
                Assert.That(server.GetReadyConnections(), Is.Empty);
                server.ResumeRuntime(first.ReplaceAuthorityRuntime());
            };
            firstClient.TransportTerminated += terminals.Add;
            secondClient.TransportTerminated += terminals.Add;
            first.Attach(server, firstClient);
            second.Attach(server, secondClient);
            first.Pump(server, firstClient, 10);
            second.Pump(server, secondClient, 10);
            Assert.That(firstClient.IsReplicaReady && secondClient.IsReplicaReady, Is.True);
            var connections = new[] { firstClient.AssignedConnectionId, secondClient.AssignedConnectionId };
            Assert.That(connections[1], Is.Not.EqualTo(connections[0]));
            Assert.That(ready, Is.EquivalentTo(connections));
            var handles = new[] { first.Connection, second.Connection };

            for (var cycle = 0; cycle < 3; cycle++)
            {
                var previousLife = first.Authority.CurrentLife;
                var previousInspection = previousLife.GetInspection();
                var previousAddress = InspectionAddress(first.Authority, first.AuthorityStore);
                previousAddress["connectionId"] = connections[0];
                Assert.That(previousInspection.ReadServerReplication?.Target, Is.SameAs(server));
                Assert.That(RuntimeInspector.Read("replication", previousAddress).Value<string>("state"), Is.EqualTo("connected"));
                var firstSession = firstClient.SessionId;
                var secondSession = secondClient.SessionId;
                ready.Clear();
                removed.Clear();
                firstClient.SuspendRuntime();
                secondClient.SuspendRuntime();
                resumeFromRemoval = cycle == 0;
                server.SuspendRuntime();
                if (cycle != 0)
                    server.ResumeRuntime(first.ReplaceAuthorityRuntime());
                Assert.That(nestedResumes, Is.EqualTo(1));
                Assert.That(removed, Is.EquivalentTo(connections));
                Assert.That(ready, Is.Empty);
                Assert.That(previousLife.IsCurrent, Is.False);
                Assert.That(previousInspection.ReadServerReplication, Is.Null);
                Assert.That(RuntimeInspector.Read("replication", previousAddress).Value<string>("reason"), Is.EqualTo("life-unavailable"));
                Assert.That(first.Authority.CurrentLife.GetInspection().ReadServerReplication?.Target, Is.SameAs(server));

                firstClient.ResumeRuntime(first.ReplaceReplicaRuntime());
                secondClient.ResumeRuntime(second.ReplaceReplicaRuntime());
                first.Pump(server, firstClient, 10);
                second.Pump(server, secondClient, 10);
                Assert.That(firstClient.IsReplicaReady && secondClient.IsReplicaReady, Is.True);
                Assert.That(firstClient.SessionId, Is.Not.EqualTo(firstSession));
                Assert.That(secondClient.SessionId, Is.Not.EqualTo(secondSession));
                Assert.That(new[] { first.Connection, second.Connection }, Is.EqualTo(handles));
                Assert.That(ready, Is.EquivalentTo(connections));
                Assert.That(removed, Is.EquivalentTo(connections));
                Assert.That(server.GetReadyConnections().Select(link => link.ConnectionId), Is.EquivalentTo(connections));
            }
            Assert.That(terminals, Is.Empty);
        }

        [Test]
        public void RetainedConnectionUsesFreshStoreSessionAndRejectsLateAckAfterResume()
        {
            using var fixture = new RuntimeTransportSessionFixture(1100);
            using var server = fixture.CreateAuthority("A");
            using var client = fixture.CreateParticipant("A");
            server.AllowRetainedApplicationMessage(12);
            client.AllowRetainedApplicationMessage(12);
            fixture.Attach(server, client);
            fixture.Pump(server, client, 10);
            Assert.That(client.IsReplicaReady, Is.True);
            var retiredSession = client.SessionId;
            var oldConnectionId = client.AssignedConnectionId;
            var commands = 0;
            server.ApplicationMessageReceived += (_, _, _) => commands++;

            client.SuspendRuntime();
            server.SuspendRuntime();
            Assert.That(client.SendApplicationMessage(13, default), Is.EqualTo(RuntimeTransportSendResult.Closed));
            Assert.That(server.SendApplicationMessage(oldConnectionId, 13, default), Is.EqualTo(RuntimeTransportSendResult.Closed));
            Assert.That(client.SendApplicationMessage(12, new ArraySegment<byte>(new byte[] { 1 })), Is.EqualTo(RuntimeTransportSendResult.Accepted));
            fixture.Pump(server, client, 1);
            Assert.That(commands, Is.EqualTo(1));
            server.ResumeRuntime(fixture.ReplaceAuthorityRuntime());
            client.ResumeRuntime(fixture.ReplaceReplicaRuntime());
            fixture.Pump(server, client, 12);

            Assert.That(client.IsReplicaReady, Is.True);
            Assert.That(client.SessionId, Is.Not.EqualTo(retiredSession));
            Assert.That(client.AssignedConnectionId, Is.EqualTo(oldConnectionId));

            using var writer = new RuntimeWireWriter();
            RuntimeWireCodec.Pack(new RtStoreAck { SessionId = retiredSession }, writer, server.AuthorityGeneration, retiredSession);
            Assert.That(fixture.Client.Send(fixture.Connection, RuntimeTransportDelivery.ReliableOrdered, writer.ToArraySegment()), Is.EqualTo(RuntimeTransportSendResult.Accepted));
            using var oldApplication = new RuntimeWireWriter();
            RuntimeWireCodec.Pack(new RtApplication { Kind = 13 }, oldApplication, server.AuthorityGeneration, retiredSession);
            Assert.That(fixture.Client.Send(fixture.Connection, RuntimeTransportDelivery.ReliableOrdered, oldApplication.ToArraySegment()), Is.EqualTo(RuntimeTransportSendResult.Accepted));
            fixture.Pump(server, client, 2);
            Assert.That(commands, Is.EqualTo(1));
            Assert.That(client.SendApplicationMessage(13, default), Is.EqualTo(RuntimeTransportSendResult.Accepted));
            fixture.Pump(server, client, 2);
            Assert.That(commands, Is.EqualTo(2));
            Assert.That(client.IsReplicaReady, Is.True);
            Assert.That(server.GetReadyConnections().Single().SessionId, Is.EqualTo(client.SessionId));
        }

        [Test]
        public void RetiredAuthorityFramesCannotChangeReplacementOrNeighborWithMatchingNumericIds()
        {
            const ulong sequence = 1;
            using var content = new RuntimeSessionTestContent();
            using var neighbor = new RuntimeTransportSessionFixture(1100, content: content);
            using var neighborServer = neighbor.CreateAuthority("B", CreateActorRemovalCommand(neighbor, out var neighborActor));
            using var neighborClient = neighbor.CreateParticipant("B");
            var neighborBaseline = BeginPendingBaseline(neighbor, neighborServer, neighborClient, neighborActor.Store);
            var captured = new Dictionary<RuntimeWireKind, byte[]>();
            NetObjectRef originalActor;
            int originalConnection;
            Guid originalAuthority;
            RtStoreAck originalAck;
            using (var original = new RuntimeTransportSessionFixture(1100, content: content))
            using (var server = original.CreateAuthority("A", CreateActorRemovalCommand(original, out originalActor)))
            using (var client = original.CreateParticipant("A"))
            {
                var accepted = new List<RuntimeCommandRejectCode>();
                server.CommandResultProduced += (_, _, result) => accepted.Add(result.RejectCode);
                original.Listener.EventReceived += received =>
                {
                    if (received.Kind != RuntimeTransportEventKind.Payload ||
                        !RuntimeWireCodec.TryReadHeader(new RuntimeWireReader(received.Payload), out var header) ||
                        header.Kind is not (RuntimeWireKind.StoreAck or RuntimeWireKind.CommandEnvelope))
                        return;
                    captured.TryAdd(header.Kind, received.Payload.ToArray());
                };
                original.Attach(server, client);
                original.Pump(server, client, 10);
                Assert.That(client.IsReplicaReady, Is.True);
                originalAuthority = server.AuthorityGeneration;
                originalConnection = client.AssignedConnectionId;
                SendCommand(original, client, sequence, checked((byte)originalActor.ObjectId));
                original.Listener.Poll();
                Assert.That(accepted, Is.EqualTo(new[] { RuntimeCommandRejectCode.None }));
                Assert.That(original.AuthorityStore.TryTakeRO(originalActor.ObjectId, out _), Is.False);
                Assert.That(captured.Keys, Is.EquivalentTo(new[] { RuntimeWireKind.StoreAck, RuntimeWireKind.CommandEnvelope }));
                var ackReader = new RuntimeWireReader(captured[RuntimeWireKind.StoreAck]);
                Assert.That(RuntimeWireCodec.TryReadHeader(ackReader, out _), Is.True);
                originalAck = ackReader.Read<RtStoreAck>();
            }

            using var replacement = new RuntimeTransportSessionFixture(1100, content: content);
            using var replacementServer = replacement.CreateAuthority("A", CreateActorRemovalCommand(replacement, out var replacementActor));
            using var replacementClient = replacement.CreateParticipant("A");
            var replacementBaseline = BeginPendingBaseline(replacement, replacementServer, replacementClient, replacementActor.Store);
            Assert.That(neighbor.Authority.World, Is.Not.SameAs(replacement.Authority.World));
            Verify(neighbor, neighborServer, neighborClient, neighborActor, neighborBaseline);
            Verify(replacement, replacementServer, replacementClient, replacementActor, replacementBaseline);

            void Verify(RuntimeTransportSessionFixture destination, RuntimeStoreNetServer server, RuntimeStoreNetClient client,
                NetObjectRef actor, RuntimeConnectionStoreReplicationState replication)
            {
                Assert.That(server.AuthorityGeneration, Is.Not.EqualTo(originalAuthority), server.InstanceKey);
                Assert.That(client.SessionId, Is.Not.EqualTo(originalAck.SessionId), server.InstanceKey);
                Assert.That(client.AssignedConnectionId, Is.EqualTo(originalConnection), server.InstanceKey);
                Assert.That(actor.Store.StoreId, Is.EqualTo(originalActor.Store.StoreId), server.InstanceKey);
                Assert.That(actor.ObjectId, Is.EqualTo(originalActor.ObjectId), server.InstanceKey);
                var baseline = replication.ActiveBaseline;
                Assert.That(baseline.BaselineId, Is.EqualTo(originalAck.BaselineId), server.InstanceKey);
                Assert.That(baseline.DeliverySequence, Is.EqualTo(originalAck.DeliverySequence), server.InstanceKey);
                DeliverCaptured(destination, captured[RuntimeWireKind.StoreAck]);
                Assert.That(replication.ActiveBaseline, Is.SameAs(baseline), server.InstanceKey);
                Assert.That(client.IsReplicaReady, Is.False, server.InstanceKey);

                destination.Pump(server, client, 4);
                Assert.That(client.IsReplicaReady, Is.True, server.InstanceKey);
                Assert.That(replication.ActiveBaseline, Is.Null, server.InstanceKey);
                var authority = destination.AuthorityStore;
                var replica = destination.Replica.Stores.GetRuntimeStore(STORE_ID, StoreRealm.Client);
                Assert.That(replica.TryTakeRO(actor.ObjectId, out _), Is.True, server.InstanceKey);
                var results = new List<(ulong, RuntimeCommandRejectCode)>();
                server.CommandResultProduced += (_, _, result) => results.Add((result.ClientSequence, result.RejectCode));
                var revision = authority.StoreRevision;
                DeliverCaptured(destination, captured[RuntimeWireKind.CommandEnvelope]);
                authority.FlushToQuiescence();
                Assert.That(results, Is.Empty, server.InstanceKey);
                Assert.That(authority.StoreRevision, Is.EqualTo(revision), server.InstanceKey);
                Assert.That(authority.TryTakeRO(actor.ObjectId, out _), Is.True, server.InstanceKey);

                SendCommand(destination, client, sequence, checked((byte)actor.ObjectId));
                destination.Listener.Poll();
                authority.FlushToQuiescence();
                destination.Pump(server, client, 4);
                Assert.That(results, Is.EqualTo(new[] { (sequence, RuntimeCommandRejectCode.None) }), server.InstanceKey);
                Assert.That(authority.TryTakeRO(actor.ObjectId, out _), Is.False, server.InstanceKey);
                Assert.That(replica.TryTakeRO(actor.ObjectId, out _), Is.False, server.InstanceKey);
            }
        }

        [Test]
        public void RetiredBaselineChunkCannotPublishOnReplacementAndFreshBaselineAndCommandSucceed()
        {
            using var content = new RuntimeSessionTestContent();
            byte[] retiredWire = null;
            RuntimeWireHeader retiredHeader = default;
            RuntimeBaselineChunk retiredChunk = default;
            using (var original = new RuntimeTransportSessionFixture(1100, content: content))
            using (var originalServer = original.CreateAuthority("A", CreateActorRemovalCommand(original, out _)))
            using (var originalClient = original.CreateParticipant("A"))
            {
                original.Client.EventReceived += value =>
                {
                    if (value.Kind != RuntimeTransportEventKind.Payload)
                        return;
                    var reader = new RuntimeWireReader(value.Payload);
                    if (!RuntimeWireCodec.TryReadHeader(reader, out var header) || header.Kind != RuntimeWireKind.BaselineChunk)
                        return;
                    retiredHeader = header;
                    retiredChunk = reader.Read<RtBaselineChunk>().Value;
                    retiredWire = value.Payload.ToArray();
                };
                original.Attach(originalServer, originalClient);
                original.Pump(originalServer, originalClient, 10);
                Assert.That(originalClient.IsReplicaReady, Is.True);
                Assert.That(retiredWire, Is.Not.Null);
                Assert.That(retiredHeader.Authority, Is.EqualTo(originalServer.AuthorityGeneration));
                Assert.That(retiredHeader.SessionId, Is.EqualTo(originalClient.SessionId));
                Assert.That(retiredChunk.ChunkCount, Is.EqualTo(1));
                Assert.That(retiredChunk.Payload, Has.Length.EqualTo(retiredChunk.LogicalLength));
            }

            using var replacement = new RuntimeTransportSessionFixture(1100, content: content);
            using var server = replacement.CreateAuthority("A", CreateActorRemovalCommand(replacement, out var actor));
            using var client = replacement.CreateParticipant("A");
            var publications = new List<RuntimeStore>();
            replacement.Replica.Stores.StoreLifecycleChanged += change =>
            {
                if (change.Realm == StoreRealm.Client && change.StoreId.Equals(STORE_ID) && change.Kind != RuntimeStoreLifecycleKind.Removed)
                    publications.Add(change.Store);
            };
            var acknowledgements = ObserveMessages<RtStoreAck>(replacement.Listener);
            var results = new List<RuntimeCommandRejectCode>();
            var retirements = new List<int>();
            var terminal = new List<string>();
            server.CommandResultProduced += (_, _, result) => results.Add(result.RejectCode);
            server.ConnectionRemoved += retirements.Add;
            client.TransportTerminated += terminal.Add;
            replacement.Attach(server, client);
            for (var poll = 0; poll < 10 && client.SessionId == 0; poll++)
            {
                replacement.Listener.Poll();
                replacement.Client.Poll();
            }
            var currentConnection = client.AssignedConnectionId;
            var currentSession = client.SessionId;
            Assert.That(client.IsConnected, Is.True);
            Assert.That(currentSession, Is.Not.Zero.And.Not.EqualTo(retiredHeader.SessionId));
            Assert.That(client.AuthorityGeneration, Is.EqualTo(server.AuthorityGeneration).And.Not.EqualTo(retiredHeader.Authority));
            Assert.That(client.IsReplicaReady, Is.False);

            // Deliver the old bytes on the currently connected native handle before
            // polling the fresh Ready at the authority and releasing its baseline.
            DeliverCaptured(replacement.Listener, replacement.ListenerConnection,
                replacement.Client, replacement.Connection, retiredWire);
            Assert.That(client.IsConnected, Is.True);
            Assert.That(client.IsReplicaReady, Is.False);
            Assert.That(publications, Is.Empty);
            Assert.That(acknowledgements, Is.Empty);
            Assert.That(replacement.Replica.Stores.GetRuntimeStore(STORE_ID, StoreRealm.Client), Is.Null);

            replacement.Pump(server, client, 10);
            var replica = replacement.Replica.Stores.GetRuntimeStore(STORE_ID, StoreRealm.Client);
            var ack = acknowledgements.Single();
            Assert.That(client.IsReplicaReady, Is.True);
            Assert.That(publications.Single(), Is.SameAs(replica));
            Assert.That(ack.SessionId, Is.EqualTo(currentSession));
            Assert.That(ack.Store, Is.EqualTo(actor.Store));
            Assert.That(ack.BaselineId, Is.EqualTo(retiredChunk.BaselineId));
            Assert.That(server.TryGetConnectionStoreState(currentConnection, actor.Store, out var replication), Is.True);
            Assert.That(replication.ActiveBaseline, Is.Null);
            Assert.That(replica.TryTakeRO(actor.ObjectId, out _), Is.True);

            SendCommand(replacement, client, 1, checked((byte)actor.ObjectId));
            replacement.Listener.Poll();
            replacement.AuthorityStore.FlushToQuiescence();
            replacement.Pump(server, client, 4);
            Assert.That(results, Is.EqualTo(new[] { RuntimeCommandRejectCode.None }));
            Assert.That(replacement.AuthorityStore.TryTakeRO(actor.ObjectId, out _), Is.False);
            Assert.That(replica.TryTakeRO(actor.ObjectId, out _), Is.False);

            Assert.That(replacement.Listener.Send(replacement.ListenerConnection, RuntimeTransportDelivery.ReliableOrdered,
                new ArraySegment<byte>(retiredWire)), Is.EqualTo(RuntimeTransportSendResult.Accepted));
            Assert.That(replacement.Client.PendingPayloads, Is.EqualTo(1));
            Assert.That(replacement.Client.PendingBytes, Is.EqualTo(retiredWire.Length));
            replacement.Listener.Disconnect(replacement.ListenerConnection);
            Assert.That(replacement.Client.PendingPayloads, Is.Zero);
            Assert.That(replacement.Client.PendingBytes, Is.Zero);
            replacement.Pump(server, client, 4);
            Assert.That(publications, Has.Count.EqualTo(1));
            Assert.That(retirements, Is.EqualTo(new[] { currentConnection }));
            Assert.That(terminal, Has.Count.EqualTo(1));
            Assert.That(client.IsConnected, Is.False);
            TestContext.WriteLine($"A13 retired authority={retiredHeader.Authority} session={retiredHeader.SessionId} chunk={retiredChunk.BaselineId}/{retiredChunk.ChunkIndex} publish=0; replacement authority={server.AuthorityGeneration} session={currentSession} ACK={ack.BaselineId}/{ack.DeliverySequence} command=accepted queuedBytes={retiredWire.Length}->0");
        }

        [TestCase(false)]
        [TestCase(true)]
        public void MalformedCommandFencesLaterCommandBeforeServerMaintenance(bool malformedFirst)
        {
            using var fixture = new RuntimeTransportSessionFixture(1100);
            var applications = 0;
            using var server = fixture.CreateAuthority("A", CreateCommandRegistry(() => applications++));
            using var client = fixture.CreateParticipant("A");
            fixture.Attach(server, client);
            fixture.Pump(server, client, 10);
            Assert.That(client.IsReplicaReady, Is.True);
            var terminal = new List<string>();
            server.TransportDisconnected += (_, reason) => terminal.Add(reason);

            if (malformedFirst)
                SendIncompleteFrame(fixture.Client, fixture.Connection, client, new RtCommandEnvelope());
            SendCommand(fixture, client, 1, 7);
            fixture.Listener.Poll();

            Assert.That(applications, Is.EqualTo(malformedFirst ? 0 : 1));
            Assert.That(terminal, Is.Empty);
            server.Tick(0);
            Assert.That(terminal, Has.Count.EqualTo(malformedFirst ? 1 : 0));
            if (malformedFirst)
                StringAssert.Contains("Malformed CMS RtCommandEnvelope", terminal[0]);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void MalformedDeltaFencesLaterStorePublicationBeforeClientMaintenance(bool malformedFirst)
        {
            using var fixture = new RuntimeTransportSessionFixture(1100);
            using var server = fixture.CreateAuthority("A");
            using var client = fixture.CreateParticipant("A");
            fixture.Attach(server, client);
            fixture.Pump(server, client, 10);
            Assert.That(client.IsReplicaReady, Is.True);
            var replica = fixture.Replica.Stores.GetRuntimeStore(STORE_ID, StoreRealm.Client);
            var terminal = new List<string>();
            client.TransportTerminated += terminal.Add;

            if (malformedFirst)
                SendIncompleteFrame(fixture.Listener, fixture.ListenerConnection, client, new RtStoreDelta());
            var authority = fixture.AuthorityStore;
            var asset = new GameAssetReference(RuntimeSessionTestContent.AssetKey);
            var instance = GameAssetInstanceFactory.CreateForStore(authority, asset);
            var spawned = authority.Spawn(instance, fixture.Authority.Content.LibraryLock, fixture.Authority.Content.Templates);
            authority.FlushToQuiescence();
            Assert.That(fixture.Client.PendingPayloads, Is.GreaterThanOrEqualTo(malformedFirst ? 2 : 1));
            fixture.Client.Poll();

            Assert.That(replica.TryTakeRO(spawned.InstanceId, out _), Is.EqualTo(!malformedFirst));
            Assert.That(terminal, Is.Empty);
            client.Tick(0);
            Assert.That(terminal, Has.Count.EqualTo(malformedFirst ? 1 : 0));
            if (malformedFirst)
                StringAssert.Contains("Malformed CMS RtStoreDelta", terminal[0]);
        }

        [Test]
        public void DelayedCommandResultAndExactRetryReturnTheSameWireOutcomeWithOneApplication()
        {
            using var fixture = new RuntimeTransportSessionFixture(1100);
            var applications = 0;
            using var server = fixture.CreateAuthority("A", CreateCommandRegistry(() => applications++));
            using var client = fixture.CreateParticipant("A");
            fixture.Attach(server, client);
            fixture.Pump(server, client, 10);
            Assert.That(client.IsReplicaReady, Is.True);
            var outcomes = new List<(ulong, RuntimeCommandRejectCode)>();
            fixture.Client.EventReceived += received =>
            {
                if (received.Kind != RuntimeTransportEventKind.Payload)
                    return;
                var reader = new RuntimeWireReader(received.Payload);
                if (!RuntimeWireCodec.TryReadHeader(reader, out var header) || header.Kind != RuntimeWireKind.CommandResult)
                    return;
                Assert.That(header.SessionId, Is.EqualTo(client.SessionId));
                var result = reader.Read<RtCommandResult>();
                outcomes.Add((result.ClientSequence, result.RejectCode));
            };

            SendCommand(fixture, client, 1, 7);
            fixture.Listener.Poll();
            Assert.That(applications, Is.EqualTo(1));
            Assert.That(outcomes, Is.Empty);
            SendCommand(fixture, client, 1, 7);
            SendCommand(fixture, client, 1, 8);
            fixture.Listener.Poll();
            fixture.Client.Poll();

            Assert.That(outcomes, Is.EqualTo(new[]
            {
                (1UL, RuntimeCommandRejectCode.None),
                (1UL, RuntimeCommandRejectCode.None),
                (1UL, RuntimeCommandRejectCode.InvalidSequence)
            }));
            Assert.That(applications, Is.EqualTo(1));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void DeniedParticipantNeverReachesStorePublicationOrReady(bool sharesAuthority)
        {
            using var fixture = new RuntimeTransportSessionFixture(1100);
            using var server = fixture.CreateAuthority("A");
            using var client = fixture.CreateParticipant("A", sharesAuthority);
            var baseline = 0;
            var ready = 0;
            var admissions = 0;
            var terminal = new List<string>();
            client.TransportTerminated += terminal.Add;
            server.BaselineStarted += (_, _, _) => baseline++;
            server.ConnectionReady += (_, _) => ready++;
            server.AdmitParticipant = (_, session) =>
            {
                Assert.That(session, Is.Not.Zero);
                Assert.That(server.GetReadyConnections(), Is.Empty);
                Assert.That(baseline, Is.Zero);
                admissions++;
                return false;
            };
            fixture.Attach(server, client, sharesAuthority);

            fixture.Pump(server, client, 10);

            Assert.That(admissions, Is.EqualTo(1));
            Assert.That(ready, Is.Zero);
            Assert.That(baseline, Is.Zero);
            Assert.That(client.IsReplicaReady, Is.False);
            Assert.That(terminal, Has.Count.EqualTo(1));
            StringAssert.Contains("owner denied participant admission", terminal[0]);
        }

        [Test]
        public void EachNewFailedAttemptOnTheSameAdapterHasOneTerminalOutcome()
        {
            using var fixture = new RuntimeTransportSessionFixture(1100);
            using var client = fixture.CreateParticipant("A");
            client.AttachTransport(fixture.Client);
            var results = new List<string>();
            client.TransportTerminated += results.Add;
            for (var attempt = 0; attempt < 2; attempt++)
            {
                Assert.That(fixture.Client.TryConnect(ADDRESS, out var error), Is.True, error);
                fixture.Client.Poll();
                fixture.Client.Poll();
            }
            Assert.That(results, Has.Count.EqualTo(2));
            Assert.That(client.IsConnected, Is.False);
        }

        private static List<T> ObserveMessages<T>(IRuntimeTransport receiver) where T : struct
        {
            var messages = new List<T>();
            var kind = (RuntimeWireKind)RuntimeWireCodec.GetMessageId<T>();
            receiver.EventReceived += received =>
            {
                if (received.Kind != RuntimeTransportEventKind.Payload)
                    return;
                var reader = new RuntimeWireReader(received.Payload);
                if (RuntimeWireCodec.TryReadHeader(reader, out var header) && header.Kind == kind)
                    messages.Add(reader.Read<T>());
            };
            return messages;
        }

        private static void SendWire<T>(IRuntimeTransport sender, RuntimeTransportConnection connection, T message, Guid authority = default, ulong session = 0) where T : struct
        {
            using var writer = new RuntimeWireWriter();
            RuntimeWireCodec.Pack(message, writer, authority, session);
            Assert.That(sender.Send(connection, RuntimeTransportDelivery.ReliableOrdered, writer.ToArraySegment()), Is.EqualTo(RuntimeTransportSendResult.Accepted));
        }

        private static void SendIncompleteFrame<T>(IRuntimeTransport sender, RuntimeTransportConnection connection, RuntimeStoreNetClient client, T sample) where T : struct
        {
            using var writer = new RuntimeWireWriter();
            RuntimeWireCodec.Pack(sample, writer, client.AuthorityGeneration, client.SessionId);
            var frame = writer.ToArraySegment();
            var header = new ArraySegment<byte>(frame.Array, frame.Offset, RuntimeWireCodec.HEADER_BYTES);
            Assert.That(sender.Send(connection, RuntimeTransportDelivery.ReliableOrdered, header), Is.EqualTo(RuntimeTransportSendResult.Accepted));
        }

        private static void SendCommand(RuntimeTransportSessionFixture fixture, RuntimeStoreNetClient client, ulong sequence, byte value)
            => SendCommand(fixture, client.SessionId, client.AuthorityGeneration, sequence, value);

        private static void SendCommand(RuntimeTransportSessionFixture fixture, ulong session, Guid authority, ulong sequence, byte value)
        {
            var command = new RuntimeCommandEnvelope
            {
                CommandTypeId = 1,
                ClientSequence = sequence,
                ExpectedStoreGeneration = fixture.AuthorityStore.StoreGeneration,
                Payload = new[] { value }
            };
            SendWire(fixture.Client, fixture.Connection, new RtCommandEnvelope { SessionId = session, Value = command }, authority, session);
        }

        private static RuntimeConnectionStoreReplicationState BeginPendingBaseline(RuntimeTransportSessionFixture fixture, RuntimeStoreNetServer server,
            RuntimeStoreNetClient client, NetStoreRef store)
        {
            fixture.Attach(server, client);
            for (var poll = 0; poll < 10 && client.SessionId == 0; poll++)
            {
                fixture.Listener.Poll();
                fixture.Client.Poll();
            }
            Assert.That(client.SessionId, Is.Not.Zero);
            fixture.Listener.Poll();
            Assert.That(client.IsReplicaReady, Is.False);
            Assert.That(server.TryGetConnectionStoreState(client.AssignedConnectionId, store, out var replication), Is.True);
            Assert.That(replication.ActiveBaseline, Is.Not.Null);
            return replication;
        }

        private static void DeliverCaptured(RuntimeTransportSessionFixture fixture, byte[] payload)
            => DeliverCaptured(fixture.Client, fixture.Connection, fixture.Listener, fixture.ListenerConnection, payload);

        private static void DeliverCaptured(IRuntimeTransport sender, RuntimeTransportConnection sendingConnection,
            IRuntimeTransport receiver, RuntimeTransportConnection receivingConnection, byte[] payload)
        {
            var received = false;
            void Observe(RuntimeTransportEvent value)
            {
                if (value.Kind == RuntimeTransportEventKind.Payload && value.Connection == receivingConnection && value.Payload.AsSpan().SequenceEqual(payload))
                    received = true;
            }

            receiver.EventReceived += Observe;
            try
            {
                Assert.That(sender.Send(sendingConnection, RuntimeTransportDelivery.ReliableOrdered, new ArraySegment<byte>(payload)), Is.EqualTo(RuntimeTransportSendResult.Accepted));
                receiver.Poll();
                Assert.That(received, Is.True);
            }
            finally
            {
                receiver.EventReceived -= Observe;
            }
        }

        private static RuntimeCommandRegistry CreateActorRemovalCommand(RuntimeTransportSessionFixture fixture, out NetObjectRef actor)
        {
            var store = fixture.AuthorityStore;
            var asset = new GameAssetReference(RuntimeSessionTestContent.AssetKey);
            var instance = GameAssetInstanceFactory.CreateForStore(store, asset);
            var spawned = store.Spawn(instance, fixture.Authority.Content.LibraryLock, fixture.Authority.Content.Templates);
            store.FlushToQuiescence();
            var target = new NetObjectRef(new NetStoreRef(store.Id, store.StoreGeneration), spawned.InstanceId);
            actor = target;
            return CreateCommandRegistry(() => Assert.That(store.Remove(target.ObjectId), Is.True),
                (in byte value, in RuntimeCommandAuthority authority) => value == target.ObjectId && authority.CanAccessObject(target)
                    ? RuntimeCommandRejectCode.None : RuntimeCommandRejectCode.ValidationFailed);
        }

        private static RuntimeCommandRegistry CreateCommandRegistry(Action apply, RuntimeCommandValidator<byte> validator = null)
        {
            var registry = new RuntimeCommandRegistry();
            registry.Register(1, new ByteCommandCodec(),
                validator ?? ((in byte value, in RuntimeCommandAuthority authority) => RuntimeCommandRejectCode.None),
                (in byte value, in RuntimeCommandAuthority authority) => { apply(); },
                1, new RuntimeCommandRatePolicy(1, 1));
            return registry;
        }

        private sealed class ByteCommandCodec : IRuntimeCommandCodec<byte>
        {
            public bool TryRead(byte[] payload, out byte command)
            {
                command = payload.Length == 1 ? payload[0] : default;
                return payload.Length == 1;
            }

            public byte[] Write(in byte command) => new[] { command };
        }

        internal class RuntimeTransportSessionFixture : IDisposable
        {
            private readonly RuntimeSessionTestContent _content;
            private readonly bool _ownsContent;
            private readonly RuntimeReplicationPolicyRegistry _policies = new();
            private readonly RuntimeStateStreamProfileRegistry _streams = RuntimeStateStreamProfileRegistry.CreateEmptySealed();
            private readonly RuntimeSessionAssetCatalog _assets;
            private readonly RuntimeTransportAddress _address = ADDRESS;
            private readonly World _authorityWorld = new("Stage 5 authority fixture");
            private readonly string _buildId;

            public readonly World ReplicaWorld = new("Stage 5 replica fixture");
            public readonly RuntimeSessionContext Authority;
            public readonly RuntimeSessionContext Replica;
            public readonly RuntimeInMemoryTransport Listener;
            public readonly RuntimeInMemoryTransport Client;
            public RuntimeTransportConnection Connection;
            public RuntimeTransportConnection ListenerConnection;
            public RuntimeStore AuthorityStore { get; private set; }

            public RuntimeTransportSessionFixture(int limit, string buildId = "stage5-fixture", RuntimeSessionTestContent content = null)
            {
                _buildId = buildId;
                _ownsContent = content == null;
                _content = content ?? new RuntimeSessionTestContent();
                _authorityWorld.GetOrCreateSystemManaged<EndSimulationEntityCommandBufferSystem>();
                ReplicaWorld.GetOrCreateSystemManaged<EndSimulationEntityCommandBufferSystem>();
                _policies.Seal(Array.Empty<uint>());
                Authority = _content.CreateContext(_authorityWorld, RuntimeExecutionRole.HostAuthoritative);
                Replica = _content.CreateContext(ReplicaWorld, RuntimeExecutionRole.ClientReplica);
                _assets = RuntimeSessionAssetCatalog.FromLock(Authority.Content.LibraryLock);
                ReplaceAuthorityRuntime();
                ReplaceReplicaRuntime();
                var network = new RuntimeInMemoryTransportNetwork();
                Listener = new RuntimeInMemoryTransport(network, limit);
                Client = new RuntimeInMemoryTransport(network, limit);
                Listener.EventReceived += value => { if (value.Kind == RuntimeTransportEventKind.Connected) ListenerConnection = value.Connection; };
                Client.EventReceived += value => { if (value.Kind == RuntimeTransportEventKind.Connected) Connection = value.Connection; };
            }

            public RuntimeStoreNetServer CreateAuthority(string key, RuntimeCommandRegistry commands = null, string requiredContentHash = null)
                => new(CreateRuntime(Authority, _authorityWorld, commands, requiredContentHash: requiredContentHash), key, Guid.NewGuid());
            public RuntimeStoreNetClient CreateParticipant(string key, bool sharesAuthority = false, string requiredStoreId = null, string requiredContentHash = null)
                => sharesAuthority ? new RuntimeStoreNetClient(CreateRuntime(Authority, _authorityWorld, requiredContentHash: requiredContentHash), 21, key, sharesAuthority: true)
                    : new RuntimeStoreNetClient(CreateRuntime(Replica, ReplicaWorld, requiredStoreId: requiredStoreId, requiredContentHash: requiredContentHash), 21, key);

            public RuntimeProtocolContext ReplaceAuthorityRuntime()
            {
                Authority.BeginLife();
                AuthorityStore = Authority.Stores.GetOrAddRuntimeStore(STORE_ID, StoreNetDir.S2C);
                AuthorityStore.FlushToQuiescence();
                return CreateRuntime(Authority, _authorityWorld);
            }

            public RuntimeProtocolContext ReplaceReplicaRuntime()
            {
                Replica.BeginLife();
                return CreateRuntime(Replica, ReplicaWorld);
            }

            public void Attach(RuntimeStoreNetServer server, RuntimeStoreNetClient client, bool sharesAuthority = false)
            {
                server.AttachTransport(Listener, sharesAuthority);
                client.AttachTransport(Client);
                Assert.That(Listener.TryListen(_address, out var error), Is.True, error);
                Assert.That(Client.TryConnect(_address, out error), Is.True, error);
            }

            public void Reconnect(RuntimeStoreNetClient client)
            {
                client.AttachTransport(Client);
                Assert.That(Client.TryConnect(_address, out var error), Is.True, error);
            }

            public void Pump(RuntimeStoreNetServer server, RuntimeStoreNetClient client, int steps)
            {
                for (var index = 0; index < steps; index++)
                {
                    Listener.Poll();
                    Client.Poll();
                    server.Tick(0);
                    client.Tick(0);
                }
            }

            public void Dispose()
            {
                Client.Dispose();
                Listener.Dispose();
                Replica.Dispose();
                Authority.Dispose();
                ReplicaWorld.Dispose();
                _authorityWorld.Dispose();
                if (_ownsContent)
                    _content.Dispose();
            }

            private RuntimeProtocolContext CreateRuntime(RuntimeSessionContext session, World world, RuntimeCommandRegistry commands = null, string requiredStoreId = null, string requiredContentHash = null)
            {
                var descriptor = new RuntimeSessionDescriptor { ProtocolVersion = RuntimeProtocol.VERSION, BuildId = _buildId, ContentTypeCatalogHash = Authority.Content.ContentTypeCatalogHash, RuntimeSchemaHash = Authority.Content.RuntimeSchemaHash, RequiredContentHash = requiredContentHash, AssetCatalogHash = RuntimeSessionCatalogHasher.CalculateAssets(_assets.ManifestEntries), StateStreamCatalogHash = _streams.CatalogHash };
                if (requiredStoreId != null)
                {
                    var expectation = new RuntimeSessionClientExpectation(descriptor, _assets.ManifestEntries, new[] { requiredStoreId });
                    return new RuntimeProtocolContext(expectation, _assets, session.Content.LibraryLock, session.Content.Templates, session.Content.PatchCodecs, _policies, world, _streams, life: session.CurrentLife);
                }
                var template = new RuntimeSessionManifestTemplate(descriptor, _assets.ManifestEntries, new[] { new RuntimeStoreCatalogEntry { StoreId = STORE_ID, StoreGeneration = AuthorityStore.StoreGeneration } });
                return new RuntimeProtocolContext(template, _assets, session.Content.LibraryLock, session.Content.Templates, session.Content.PatchCodecs, _policies, world, _streams, commandRegistry: commands, life: session.CurrentLife);
            }
        }
    }
}
