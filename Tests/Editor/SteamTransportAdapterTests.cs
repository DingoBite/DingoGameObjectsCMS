using System;
using System.Collections.Generic;
using System.Linq;
using DingoGameObjectsCMS.Transport;
using DingoGameObjectsCMS.Transport.Steam;
using NUnit.Framework;

namespace DingoGameObjectsCMS.Tests
{
    public class SteamTransportAdapterTests
    {
        private const ulong HOST_IDENTITY = 76561197960265729;
        private const ulong CLIENT_IDENTITY = 76561197960265730;
        private static readonly RuntimeTransportAddress HostAddress = new(HOST_IDENTITY.ToString(), SteamTransportAdapter.DEFAULT_VIRTUAL_PORT);

        [Test]
        public void SteamPeersUseOwnedMessagesAndRejectThePreviousGenerationOfAReusedNativeHandle()
        {
            var hostPlatform = new LocalSteamTransportPlatform(HOST_IDENTITY);
            var clientPlatform = new LocalSteamTransportPlatform(CLIENT_IDENTITY);
            hostPlatform.Other = clientPlatform;
            clientPlatform.Other = hostPlatform;
            var members = new HashSet<ulong> { HOST_IDENTITY, CLIENT_IDENTITY };
            using var host = new SteamTransportAdapter(hostPlatform, members.Contains, relayOnly: true);
            using var client = new SteamTransportAdapter(clientPlatform, members.Contains, relayOnly: true);
            var hostEvents = new List<RuntimeTransportEvent>();
            var clientEvents = new List<RuntimeTransportEvent>();
            host.EventReceived += hostEvents.Add;
            client.EventReceived += clientEvents.Add;

            Assert.That(host.TryListen(HostAddress, out var listenError), Is.True, listenError);
            Establish(host, client, hostPlatform);
            var hostConnected = hostEvents.Single();
            var clientConnected = clientEvents.Single();
            Assert.That(hostConnected.NativeIdentity, Is.EqualTo(CLIENT_IDENTITY));
            Assert.That(clientConnected.NativeIdentity, Is.EqualTo(HOST_IDENTITY));
            Assert.That(clientConnected.Connection.Id, Is.EqualTo(hostConnected.Connection.Id));
            Assert.That(clientConnected.Connection.Generation, Is.EqualTo(hostConnected.Connection.Generation));
            Assert.That(clientConnected.Connection, Is.Not.EqualTo(hostConnected.Connection));
            Assert.That(client.Send(hostConnected.Connection, RuntimeTransportDelivery.ReliableOrdered, new ArraySegment<byte>(new byte[] { 1 })), Is.EqualTo(RuntimeTransportSendResult.Closed));
            client.Disconnect(hostConnected.Connection);
            Assert.That(hostPlatform.RelayOnly && clientPlatform.RelayOnly, Is.True);

            var buffer = new byte[] { 70, 5, 6, 90 };
            Assert.That(client.Send(clientConnected.Connection, RuntimeTransportDelivery.ReliableOrdered, new ArraySegment<byte>(buffer, 1, 2)), Is.EqualTo(RuntimeTransportSendResult.Accepted));
            Array.Clear(buffer, 0, buffer.Length);
            host.Poll();
            Assert.That(hostEvents.Concat(clientEvents).Any(entry => entry.Kind == RuntimeTransportEventKind.Disconnected), Is.False);
            Assert.That(hostEvents.Count(entry => entry.Kind == RuntimeTransportEventKind.Payload), Is.EqualTo(1));
            Assert.That(hostEvents.Last().NativeIdentity, Is.EqualTo(CLIENT_IDENTITY));
            Assert.That(hostEvents.Last().Delivery, Is.EqualTo(RuntimeTransportDelivery.ReliableOrdered));
            Assert.That(hostEvents.Last().Payload, Is.EqualTo(new byte[] { 5, 6 }));
            Assert.That(hostEvents.Last().Source, Is.SameAs(host));

            clientPlatform.Backpressured = true;
            Assert.That(client.Send(clientConnected.Connection, RuntimeTransportDelivery.Unreliable, new ArraySegment<byte>(new byte[] { 7 })), Is.EqualTo(RuntimeTransportSendResult.Backpressure));
            clientPlatform.Backpressured = false;
            Assert.That(client.BackpressureCount, Is.EqualTo(1));
            Assert.That(client.Send(clientConnected.Connection, RuntimeTransportDelivery.ReliableOrdered, new ArraySegment<byte>(new byte[client.GetMaxPayloadBytes(RuntimeTransportDelivery.ReliableOrdered) + 1])), Is.EqualTo(RuntimeTransportSendResult.TooLarge));

            members.Remove(CLIENT_IDENTITY);
            Pump(host, client, hostPlatform);
            Assert.That(hostEvents.Count(entry => entry.Kind == RuntimeTransportEventKind.Disconnected), Is.EqualTo(1));
            Assert.That(clientEvents.Count(entry => entry.Kind == RuntimeTransportEventKind.Disconnected), Is.EqualTo(1));
            client.Stop();
            members.Add(CLIENT_IDENTITY);
            Establish(host, client, hostPlatform);

            var currentHostConnection = hostEvents.Last(entry => entry.Kind == RuntimeTransportEventKind.Connected).Connection;
            var currentClientConnection = clientEvents.Last(entry => entry.Kind == RuntimeTransportEventKind.Connected).Connection;
            Assert.That(currentHostConnection.Id, Is.EqualTo(hostConnected.Connection.Id));
            Assert.That(currentHostConnection.Generation, Is.Not.EqualTo(hostConnected.Connection.Generation));
            hostPlatform.Inject(hostConnected.Connection.Generation, RuntimeTransportDelivery.ReliableOrdered, new byte[] { 11 });
            client.Disconnect(clientConnected.Connection);
            Assert.That(client.Send(currentClientConnection, RuntimeTransportDelivery.Unreliable, new ArraySegment<byte>(new byte[] { 12 })), Is.EqualTo(RuntimeTransportSendResult.Accepted));
            Pump(host, client, hostPlatform);

            Assert.That(hostEvents.Count(entry => entry.Kind == RuntimeTransportEventKind.Payload), Is.EqualTo(2));
            Assert.That(hostEvents.Last().Connection, Is.EqualTo(currentHostConnection));
            Assert.That(hostEvents.Last().Delivery, Is.EqualTo(RuntimeTransportDelivery.Unreliable));
            Assert.That(hostEvents.Last().Payload, Is.EqualTo(new byte[] { 12 }));
        }

        [Test]
        public void APlatformPeerOutsideHostLobbyHasOneTerminalOutcomeAndCannotEnter()
        {
            var hostPlatform = new LocalSteamTransportPlatform(HOST_IDENTITY);
            var clientPlatform = new LocalSteamTransportPlatform(CLIENT_IDENTITY);
            hostPlatform.Other = clientPlatform;
            clientPlatform.Other = hostPlatform;
            var members = new HashSet<ulong> { HOST_IDENTITY };
            using var host = new SteamTransportAdapter(hostPlatform, members.Contains);
            using var client = new SteamTransportAdapter(clientPlatform, peer => peer == HOST_IDENTITY);
            var hostEvents = new List<RuntimeTransportEvent>();
            var clientEvents = new List<RuntimeTransportEvent>();
            host.EventReceived += hostEvents.Add;
            client.EventReceived += clientEvents.Add;

            Assert.That(host.TryListen(HostAddress, out var listenError), Is.True, listenError);
            Establish(host, client, hostPlatform);
            Pump(host, client, hostPlatform);
            Assert.That(hostEvents, Is.Empty);
            Assert.That(clientEvents.Single().Kind, Is.EqualTo(RuntimeTransportEventKind.ConnectFailed));
            Assert.That(clientEvents.Single().Reason, Does.Contain("closed by peer"));
            client.Stop();
            Assert.That(clientEvents.Count, Is.EqualTo(1));
            members.Add(CLIENT_IDENTITY);
            Establish(host, client, hostPlatform);
            Assert.That(hostEvents.Single().Kind, Is.EqualTo(RuntimeTransportEventKind.Connected));
            Assert.That(clientEvents.Last().Kind, Is.EqualTo(RuntimeTransportEventKind.Connected));
        }

        private static void Establish(SteamTransportAdapter host, SteamTransportAdapter client, LocalSteamTransportPlatform hostPlatform)
        {
            Assert.That(client.TryConnect(HostAddress, out var error), Is.True, error);
            Pump(host, client, hostPlatform);
        }

        private static void Pump(SteamTransportAdapter host, SteamTransportAdapter client, LocalSteamTransportPlatform hostPlatform)
        {
            hostPlatform.PumpIncoming();
            host.Poll();
            client.Poll();
        }
    }

    public class LocalSteamTransportPlatform : ISteamTransportPlatform
    {
        private const uint NATIVE_CONNECTION = 7;
        private const uint NATIVE_LISTENER = 17;
        private const uint NATIVE_POLL_GROUP = 27;
        private readonly Queue<Action> _callbacks = new();
        private readonly List<SteamTransportNativeMessage> _messages = new();
        private LocalSteamTransportLink _link;
        private Action<uint, uint> _onConnecting;
        private ushort _virtualPort;

        public ulong LocalIdentity { get; }
        public LocalSteamTransportPlatform Other;
        public bool RelayOnly { get; private set; }
        public bool Backpressured;

        public LocalSteamTransportPlatform(ulong identity)
        {
            LocalIdentity = identity;
        }

        public uint CreatePollGroup() => NATIVE_POLL_GROUP;

        public void DestroyPollGroup(uint group)
        {
            _messages.Clear();
        }

        public uint Listen(ushort port, bool relayOnly, Action<uint, uint> onConnecting)
        {
            _virtualPort = port;
            RelayOnly = relayOnly;
            _onConnecting = onConnecting;
            return NATIVE_LISTENER;
        }

        public void CloseListener(uint listener)
        {
            _onConnecting = null;
        }

        public uint Connect(ulong identity, ushort port, bool relayOnly)
        {
            if (Other.LocalIdentity != identity || Other._virtualPort != port || Other._onConnecting == null)
                return 0;

            RelayOnly = relayOnly;
            _link = new LocalSteamTransportLink(identity, 0);
            Other._link = new LocalSteamTransportLink(LocalIdentity, NATIVE_LISTENER);
            var onConnecting = Other._onConnecting;
            Other._callbacks.Enqueue(() => onConnecting(NATIVE_LISTENER, NATIVE_CONNECTION));
            return NATIVE_CONNECTION;
        }

        public bool Accept(uint connection)
        {
            _link.State = SteamTransportNativeState.Connected;
            Other._link.State = SteamTransportNativeState.Connected;
            return true;
        }

        public bool Assign(uint connection, uint group, ulong generation)
        {
            _link.Generation = generation;
            return true;
        }

        public bool TryGetConnection(uint connection, out SteamTransportNativeConnection state)
        {
            state = default;
            if (_link == null || connection != NATIVE_CONNECTION)
                return false;

            state = new SteamTransportNativeConnection(_link.Listener, _link.Identity, _link.Generation, _link.State, "closed by peer");
            return true;
        }

        public bool TryGetRouteStatus(uint connection, out string status)
        {
            status = "substituted local platform route";
            return _link?.State == SteamTransportNativeState.Connected;
        }

        public void Close(uint connection)
        {
            if (_link == null)
                return;

            _link = null;
            if (Other._link != null)
                Other._link.State = SteamTransportNativeState.Closed;
        }

        public RuntimeTransportSendResult Send(uint connection, RuntimeTransportDelivery delivery, ArraySegment<byte> payload)
        {
            if (_link?.State != SteamTransportNativeState.Connected || Other._link?.State != SteamTransportNativeState.Connected)
                return RuntimeTransportSendResult.Closed;
            if (Backpressured)
                return RuntimeTransportSendResult.Backpressure;

            Other.Inject(Other._link.Generation, delivery, payload.ToArray());
            return RuntimeTransportSendResult.Accepted;
        }

        public void Receive(uint group, List<SteamTransportNativeMessage> messages, int maxReliable, int maxUnreliable)
        {
            messages.AddRange(_messages);
            _messages.Clear();
        }

        public void PumpIncoming()
        {
            while (_callbacks.TryDequeue(out var callback))
            {
                callback();
            }
        }

        public void Inject(ulong generation, RuntimeTransportDelivery delivery, byte[] payload)
        {
            _messages.Add(new SteamTransportNativeMessage(NATIVE_CONNECTION, generation, delivery, payload.Length, new ArraySegment<byte>(payload)));
        }
    }

    public class LocalSteamTransportLink
    {
        public readonly ulong Identity;
        public readonly uint Listener;
        public ulong Generation;
        public SteamTransportNativeState State;

        public LocalSteamTransportLink(ulong identity, uint listener)
        {
            Identity = identity;
            Listener = listener;
        }
    }
}
