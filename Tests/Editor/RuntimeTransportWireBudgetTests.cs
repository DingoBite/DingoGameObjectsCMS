using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using DingoGameObjectsCMS.Protocol;
using DingoGameObjectsCMS.RuntimeObjects.Stores;
using DingoGameObjectsCMS.Sessions;
using DingoGameObjectsCMS.Transport;
using DingoGameObjectsCMS.Transport.Steam;
using DingoGameObjectsCMS.Transport.UnityTransport;
using NUnit.Framework;
using UnityEngine;
using Fixture = DingoGameObjectsCMS.Tests.Editor.RuntimeTransportSessionLifecycleTests.RuntimeTransportSessionFixture;

namespace DingoGameObjectsCMS.Tests.Editor
{
    public class RuntimeTransportWireBudgetTests
    {
        private const string INSTANCE = "wire-budget";
        private const ushort APP_KIND = 23;
        private const uint STREAM_ID = 1;

        [TestCase("in-memory")]
        [TestCase("udp")]
        [TestCase("steam")]
        public void SingleFrameApplicationLimitUsesTheWorkingCodecAndAdapter(string profile)
        {
            using var fixture = new Fixture(512);
            var pair = CreatePair(profile);
            using var listener = pair.Listener;
            using var dialer = pair.Dialer;
            using var server = fixture.CreateAuthority(INSTANCE);
            using var client = fixture.CreateParticipant(INSTANCE);
            Start(server, client, listener, dialer, pair.Address);
            void Pump()
            {
                pair.PumpPlatform?.Invoke();
                listener.Poll();
                dialer.Poll();
                var now = Time.realtimeSinceStartupAsDouble;
                server.Tick(now);
                client.Tick(now);
                if (profile == "udp")
                    Thread.Sleep(1);
            }
            PumpUntil(Pump, () => client.IsReplicaReady && server.GetReadyConnections().Count == 1);
            var id = client.AssignedConnectionId;
            var sentByServer = new List<byte[]>();
            var sentByClient = new List<byte[]>();
            var serverWireLengths = new List<int>();
            var clientWireLengths = new List<int>();
            server.ApplicationMessageReceived += (source, kind, payload) =>
            {
                Assert.That(source, Is.EqualTo(id));
                Assert.That(kind, Is.EqualTo(APP_KIND));
                sentByClient.Add(payload.ToArray());
            };
            client.ApplicationMessageReceived += (kind, payload) =>
            {
                Assert.That(kind, Is.EqualTo(APP_KIND));
                sentByServer.Add(payload.ToArray());
            };
            ObserveApplicationLengths(listener, clientWireLengths);
            ObserveApplicationLengths(dialer, serverWireLengths);
            var wireLimit = listener.GetMaxPayloadBytes(RuntimeTransportDelivery.ReliableOrdered);
            Assert.That(dialer.GetMaxPayloadBytes(RuntimeTransportDelivery.ReliableOrdered), Is.EqualTo(wireLimit));
            var limit = wireLimit - RuntimeWireCodec.HEADER_BYTES - sizeof(ushort);
            var below = Bytes(limit - 1, 13);
            var exact = Bytes(limit, 37);
            var excess = Bytes(limit + 1, 29);
            foreach (var payload in new[] { below, exact, excess })
            {
                var expected = payload.Length > limit ? RuntimeTransportSendResult.TooLarge : RuntimeTransportSendResult.Accepted;
                Assert.That(server.SendApplicationMessage(id, APP_KIND, new ArraySegment<byte>(payload)), Is.EqualTo(expected));
                Assert.That(client.SendApplicationMessage(APP_KIND, new ArraySegment<byte>(payload)), Is.EqualTo(expected));
            }
            PumpUntil(Pump, () => sentByServer.Count == 2 && sentByClient.Count == 2);
            for (var poll = 0; poll < 4; poll++)
                Pump();
            Assert.That(sentByServer, Is.EqualTo(new[] { below, exact }));
            Assert.That(sentByClient, Is.EqualTo(new[] { below, exact }));
            Assert.That(serverWireLengths, Is.EqualTo(new[] { wireLimit - 1, wireLimit }));
            Assert.That(clientWireLengths, Is.EqualTo(serverWireLengths));
            Assert.That(client.IsReplicaReady, Is.True);
            TestContext.Out.WriteLine($"profile={profile} adapterReliable={wireLimit} adapterUnreliable={listener.GetMaxPayloadBytes(RuntimeTransportDelivery.Unreliable)} application={limit} wire={wireLimit - 1},{wireLimit} above=TooLarge");
        }

        [TestCase("in-memory")]
        [TestCase("udp")]
        [TestCase("steam")]
        public void StateStreamPublishesOnlyPacketsThatFitTheUnreliableBudgets(string profile)
        {
            using var fixture = new Fixture(512);
            var profiles = new RuntimeStateStreamProfileRegistry();
            profiles.Register(new CapacityStream());
            profiles.Seal();
            var store = new NetStoreRef(fixture.AuthorityStore.Id, fixture.AuthorityStore.StoreGeneration);
            var pair = CreatePair(profile);
            using var listener = pair.Listener;
            using var dialer = pair.Dialer;
            using var server = new RuntimeStoreNetServer(Context(fixture.Authority, store, profiles), INSTANCE, Guid.NewGuid());
            using var client = new RuntimeStoreNetClient(Context(fixture.Replica, store, profiles), 42, INSTANCE);
            Start(server, client, listener, dialer, pair.Address);
            void Pump()
            {
                pair.PumpPlatform?.Invoke();
                listener.Poll();
                dialer.Poll();
                var now = Time.realtimeSinceStartupAsDouble;
                server.Tick(now);
                client.Tick(now);
                if (profile == "udp")
                    Thread.Sleep(1);
            }
            PumpUntil(Pump, () => client.IsReplicaReady && server.GetReadyConnections().Count == 1);
            var frames = new List<byte[]>();
            var wireLengths = new List<int>();
            client.StateStreamFrameReceived += frame => frames.Add(frame.Samples.Single().PackedState);
            dialer.EventReceived += inbound =>
            {
                if (inbound.Kind != RuntimeTransportEventKind.Payload)
                    return;
                var reader = new RuntimeWireReader(inbound.Payload);
                if (RuntimeWireCodec.TryReadHeader(reader, out var header) && header.Kind == RuntimeWireKind.StateStreamFrame)
                {
                    Assert.That(inbound.Delivery, Is.EqualTo(RuntimeTransportDelivery.Unreliable));
                    wireLengths.Add(inbound.Payload.Count);
                }
            };
            var codec = new RuntimeStateStreamFrameCodec();
            var sample = codec.Encode(Frame(new byte[1], 1));
            using var writer = new RuntimeWireWriter();
            RuntimeWireCodec.Pack(new RtStateStreamFrame { SessionId = client.SessionId, Store = store, StreamTypeId = STREAM_ID, Sequence = 1, SimulationTick = 1, Payload = sample },
                writer, server.AuthorityGeneration, client.SessionId);
            var totalBudget = listener.GetMaxPayloadBytes(RuntimeTransportDelivery.Unreliable);
            var transportSampleBudget = totalBudget - writer.Position + 1;
            var codecSampleBudget = RuntimeStateStreamProtocol.MAX_PAYLOAD_BYTES - sample.Length + 1;
            var sampleBudget = Math.Min(transportSampleBudget, codecSampleBudget);
            var below = Bytes(sampleBudget - 1, 11);
            var exact = Bytes(sampleBudget, 31);
            var excess = Bytes(sampleBudget + 1, 79);
            var id = client.AssignedConnectionId;
            Assert.That(server.SendStateStream(id, Frame(below, 1)).Accepted, Is.True);
            PumpUntil(Pump, () => frames.Count == 1);
            Assert.That(server.SendStateStream(id, Frame(exact, 2)).Accepted, Is.True);
            PumpUntil(Pump, () => frames.Count == 2);
            if (transportSampleBudget < codecSampleBudget)
            {
                var rejected = server.SendStateStream(id, Frame(excess, 3));
                Assert.That(rejected.Accepted, Is.False);
                Assert.That(rejected.RejectCode, Is.EqualTo(RuntimeProtocolRejectCode.InvalidEnvelope));
                StringAssert.Contains("TooLarge", rejected.Detail);
            }
            else
                Assert.Throws<ArgumentOutOfRangeException>(() => Frame(excess, 3));
            for (var poll = 0; poll < 4; poll++)
                Pump();
            Assert.That(frames, Is.EqualTo(new[] { below, exact }));
            var effectiveFrameBudget = writer.Position - 1 + sampleBudget;
            Assert.That(wireLengths, Is.EqualTo(new[] { effectiveFrameBudget - 1, effectiveFrameBudget }));
            Assert.That(client.IsReplicaReady, Is.True);
            TestContext.Out.WriteLine($"profile={profile} adapterUnreliable={totalBudget} streamSample={sampleBudget} wire={effectiveFrameBudget - 1},{effectiveFrameBudget} limitingLayer={(transportSampleBudget < codecSampleBudget ? "adapter" : "codec")}");

            RuntimeStateStreamFrame Frame(byte[] payload, uint sequence) => new(store, STREAM_ID, sequence, sequence, false,
                new[] { new RuntimePackedStateStreamSample(new RuntimeStateStreamKey(1), RuntimeStateStreamSampleFlags.None, payload) });
        }

        [TestCase("intact", null)]
        [TestCase("duplicate", null)]
        [TestCase("retired-session", null)]
        [TestCase("missing", "does not continue the current frame")]
        [TestCase("reordered", "nonzero offset")]
        [TestCase("conflicting-copy", "changed its bytes")]
        [TestCase("expired", "timed out")]
        public void ReliableFragmentFaultsAreFencedByTheLiveCommandOwner(string fault, string failure)
        {
            using var fixture = new Fixture(1024);
            var applied = new List<byte[]>();
            var commands = new RuntimeCommandRegistry();
            commands.Register(1, new BytesCommandCodec(),
                (in byte[] value, in RuntimeCommandAuthority authority) => RuntimeCommandRejectCode.None,
                (in byte[] value, in RuntimeCommandAuthority authority) => { applied.Add(value); },
                4096, new RuntimeCommandRatePolicy(10, 4));
            var store = new NetStoreRef(fixture.AuthorityStore.Id, fixture.AuthorityStore.StoreGeneration);
            var context = Context(fixture.Authority, store,
                RuntimeStateStreamProfileRegistry.CreateEmptySealed(), commands);
            using var server = new RuntimeStoreNetServer(context, INSTANCE, Guid.NewGuid());
            using var client = new RuntimeStoreNetClient(Context(fixture.Replica, store, RuntimeStateStreamProfileRegistry.CreateEmptySealed()), 42, INSTANCE);
            fixture.Attach(server, client);
            fixture.Pump(server, client, 16);
            Assert.That(client.IsReplicaReady, Is.True);
            var results = new List<RuntimeCommandRejectCode>();
            var terminal = new List<string>();
            server.CommandResultProduced += (_, _, result) => results.Add(result.RejectCode);
            server.TransportDisconnected += (_, reason) => terminal.Add(reason);
            var command = Bytes(2400, 41);
            var fragments = CaptureFragments(fixture.Client.GetMaxPayloadBytes(RuntimeTransportDelivery.ReliableOrdered), server.AuthorityGeneration,
                client.SessionId, fixture.AuthorityStore.StoreGeneration, command);
            Assert.That(fragments, Has.Count.GreaterThanOrEqualTo(3));
            if (fault == "retired-session")
            {
                var retiredSession = client.SessionId;
                client.SuspendRuntime();
                server.SuspendRuntime();
                server.ResumeRuntime(context);
                fixture.ReplaceReplicaRuntime();
                client.ResumeRuntime(Context(fixture.Replica, store, RuntimeStateStreamProfileRegistry.CreateEmptySealed()));
                fixture.Pump(server, client, 16);
                Assert.That(client.IsReplicaReady, Is.True);
                Assert.That(client.SessionId, Is.Not.EqualTo(retiredSession));
                foreach (var fragment in fragments)
                    Send(fragment);
                fixture.Listener.Poll();
                Assert.That(applied, Is.Empty);
                Assert.That(results, Is.Empty);
                Assert.That(terminal, Is.Empty);
                fragments = CaptureFragments(fixture.Client.GetMaxPayloadBytes(RuntimeTransportDelivery.ReliableOrdered), server.AuthorityGeneration,
                    client.SessionId, fixture.AuthorityStore.StoreGeneration, command);
            }

            if (fault == "reordered")
                Send(fragments[1]);
            Send(fragments[0]);
            fixture.Listener.Poll();
            Assert.That(applied, Is.Empty, "No command may reach the owner from a partial transfer.");
            Assert.That(results, Is.Empty);
            if (fault == "duplicate")
                Send(fragments[0]);
            if (fault == "conflicting-copy")
            {
                var different = (byte[])fragments[0].Clone();
                different[different.Length - 1] ^= 1;
                Send(different);
            }
            if (fault == "expired")
                server.Tick(Time.realtimeSinceStartupAsDouble + 11);
            else
            {
                foreach (var fragment in fragments.Skip(fault == "missing" ? 2 : 1))
                    Send(fragment);
                fixture.Listener.Poll();
                server.Tick(Time.realtimeSinceStartupAsDouble);
            }
            var queuedBeforeDrain = fixture.Client.PendingBytes;
            fixture.Client.Poll();
            if (failure == null)
            {
                Assert.That(applied, Is.EqualTo(new[] { command }));
                Assert.That(results, Is.EqualTo(new[] { RuntimeCommandRejectCode.None }));
                Assert.That(terminal, Is.Empty);
            }
            else
            {
                Assert.That(applied, Is.Empty);
                Assert.That(results, Is.Empty);
                Assert.That(terminal, Has.Count.EqualTo(1));
                StringAssert.Contains(failure, terminal[0]);
                Assert.That(server.GetReadyConnections(), Is.Empty);
            }
            Assert.That(fixture.Listener.PendingBytes + fixture.Client.PendingBytes, Is.Zero);
            TestContext.Out.WriteLine($"fault={fault} commandBytes={command.Length} fragments={fragments.Count} applied={applied.Count} outcomes={results.Count} terminal={terminal.FirstOrDefault()} peerQueuedBeforeDrain={queuedBeforeDrain} pendingAfterDrain=0");

            void Send(byte[] packet) => Assert.That(fixture.Client.Send(fixture.Connection, RuntimeTransportDelivery.ReliableOrdered, new ArraySegment<byte>(packet)),
                Is.EqualTo(RuntimeTransportSendResult.Accepted));
        }

        private static RuntimeProtocolContext Context(RuntimeSessionContext session, NetStoreRef store, RuntimeStateStreamProfileRegistry profiles, RuntimeCommandRegistry commands = null)
        {
            var content = session.Content;
            var assets = RuntimeSessionAssetCatalog.FromLock(content.LibraryLock);
            var manifest = new RuntimeSessionManifestTemplate(new RuntimeSessionDescriptor
            {
                ProtocolVersion = RuntimeProtocol.VERSION,
                BuildId = INSTANCE,
                ContentTypeCatalogHash = content.ContentTypeCatalogHash,
                RuntimeSchemaHash = content.RuntimeSchemaHash,
                AssetCatalogHash = RuntimeSessionCatalogHasher.CalculateAssets(assets.ManifestEntries),
                StateStreamCatalogHash = profiles.CatalogHash
            }, assets.ManifestEntries, new[] { new RuntimeStoreCatalogEntry { StoreId = store.StoreId, StoreGeneration = store.StoreGeneration } });
            var policies = new RuntimeReplicationPolicyRegistry();
            policies.Seal(Array.Empty<uint>());
            return new RuntimeProtocolContext(manifest, assets, content.LibraryLock, content.Templates, content.PatchCodecs, policies,
                session.World, profiles, commandRegistry: commands, life: session.CurrentLife);
        }

        private static void Start(RuntimeStoreNetServer server, RuntimeStoreNetClient client, IRuntimeTransport listener, IRuntimeTransport dialer, RuntimeTransportAddress address)
        {
            server.AttachTransport(listener);
            client.AttachTransport(dialer);
            Assert.That(listener.TryListen(address, out var listenError), Is.True, listenError);
            Assert.That(dialer.TryConnect(address, out var connectError), Is.True, connectError);
        }

        private static (IRuntimeTransport Listener, IRuntimeTransport Dialer, RuntimeTransportAddress Address, Action PumpPlatform) CreatePair(string profile)
        {
            if (profile == "udp")
            {
                using var port = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                port.Bind(new IPEndPoint(IPAddress.Loopback, 0));
                return (new UnityTransportAdapter(), new UnityTransportAdapter(),
                    new RuntimeTransportAddress("127.0.0.1", (ushort)((IPEndPoint)port.LocalEndPoint).Port), null);
            }
            if (profile == "steam")
            {
                var host = new LocalSteamTransportPlatform(1);
                var visitor = new LocalSteamTransportPlatform(2);
                host.Other = visitor;
                visitor.Other = host;
                return (new SteamTransportAdapter(host, peer => peer is 1 or 2), new SteamTransportAdapter(visitor, peer => peer is 1 or 2),
                    new RuntimeTransportAddress("1", SteamTransportAdapter.DEFAULT_VIRTUAL_PORT), host.PumpIncoming);
            }
            var network = new RuntimeInMemoryTransportNetwork();
            return (new RuntimeInMemoryTransport(network, 512, 256), new RuntimeInMemoryTransport(network, 512, 256),
                new RuntimeTransportAddress("budget", 17), null);
        }

        private static void PumpUntil(Action pump, Func<bool> ready)
        {
            for (var step = 0; step < 500 && !ready(); step++)
                pump();
            Assert.That(ready(), Is.True);
        }

        private static void ObserveApplicationLengths(IRuntimeTransport endpoint, List<int> lengths)
        {
            endpoint.EventReceived += inbound =>
            {
                if (inbound.Kind != RuntimeTransportEventKind.Payload)
                    return;
                var reader = new RuntimeWireReader(inbound.Payload);
                if (RuntimeWireCodec.TryReadHeader(reader, out var header) && header.Kind == RuntimeWireKind.Application)
                {
                    Assert.That(inbound.Delivery, Is.EqualTo(RuntimeTransportDelivery.ReliableOrdered));
                    lengths.Add(inbound.Payload.Count);
                }
            };
        }

        private static List<byte[]> CaptureFragments(int limit, Guid authority, ulong session, uint generation, byte[] payload)
        {
            using var capture = new CaptureTransport(limit);
            var link = new RuntimeWireLink(capture, new RuntimeTransportConnection(capture, 1, 1));
            var command = new RtCommandEnvelope
            {
                SessionId = session,
                Value = new RuntimeCommandEnvelope { ClientSequence = 1, CommandTypeId = 1, ExpectedStoreGeneration = generation, Payload = payload }
            };
            Assert.That(link.Send(command, authority, session, RuntimeTransportDelivery.ReliableOrdered, allowFragment: true), Is.EqualTo(RuntimeTransportSendResult.Accepted));
            return capture.Packets;
        }

        private static byte[] Bytes(int length, int seed) => Enumerable.Range(0, length).Select(index => (byte)((index + seed) % 251)).ToArray();

        private sealed class CapacityStream : RuntimeStateStreamProfile
        {
            public CapacityStream() : base(STREAM_ID, "A04", "test/a04-capacity", 1, new string('a', 64), RuntimeStateStreamMembership.Independent,
                RuntimeStateStreamLifetime.EphemeralStreamEntity) { }
            public override void ValidatePackedSample(in RuntimePackedStateStreamSample sample) { }
        }

        private sealed class BytesCommandCodec : IRuntimeCommandCodec<byte[]>
        {
            public bool TryRead(byte[] payload, out byte[] command)
            {
                command = payload;
                return true;
            }
            public byte[] Write(in byte[] command) => command;
        }

        private sealed class CaptureTransport : IRuntimeTransport
        {
            private readonly int _limit;
            public readonly List<byte[]> Packets = new();
            public CaptureTransport(int limit) => _limit = limit;
            public event Action<RuntimeTransportEvent> EventReceived { add { } remove { } }
            public int GetMaxPayloadBytes(RuntimeTransportDelivery delivery) => _limit;
            public bool TryListen(RuntimeTransportAddress address, out string error) => throw new NotSupportedException();
            public bool TryConnect(RuntimeTransportAddress address, out string error) => throw new NotSupportedException();
            public void Poll() => throw new NotSupportedException();
            public void Disconnect(RuntimeTransportConnection connection) => throw new NotSupportedException();
            public void Stop() => throw new NotSupportedException();
            public void Dispose() { }
            public RuntimeTransportSendResult Send(RuntimeTransportConnection connection, RuntimeTransportDelivery delivery, ArraySegment<byte> payload)
            {
                Assert.That(payload.Count, Is.LessThanOrEqualTo(_limit));
                var reader = new RuntimeWireReader(payload);
                Assert.That(RuntimeWireCodec.TryReadHeader(reader, out var header), Is.True);
                Assert.That(header.Kind, Is.EqualTo(RuntimeWireKind.ReliableFragment));
                Packets.Add(payload.ToArray());
                return RuntimeTransportSendResult.Accepted;
            }
        }
    }
}
