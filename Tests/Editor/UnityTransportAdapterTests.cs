using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using DingoGameObjectsCMS.Transport;
using DingoGameObjectsCMS.Transport.UnityTransport;
using NUnit.Framework;

namespace DingoGameObjectsCMS.Tests
{
    public class UnityTransportAdapterTests
    {
        private const string LOOPBACK = "127.0.0.1";

        [TestCase(RuntimeTransportDelivery.ReliableOrdered)]
        [TestCase(RuntimeTransportDelivery.Unreliable)]
        public void LoopbackDeliversTheAdvertisedPayloadBoundary(RuntimeTransportDelivery delivery)
        {
            using var server = new UnityTransportAdapter();
            using var client = new UnityTransportAdapter();
            var serverEvents = new List<RuntimeTransportEvent>();
            var clientEvents = new List<RuntimeTransportEvent>();
            server.EventReceived += serverEvents.Add;
            client.EventReceived += clientEvents.Add;
            StartPair(server, client, serverEvents, clientEvents);

            var connection = clientEvents.Single(entry => entry.Kind == RuntimeTransportEventKind.Connected).Connection;
            var expectedServerEvent = serverEvents.Single(entry => entry.Kind == RuntimeTransportEventKind.Connected);
            Assert.That(expectedServerEvent.RemoteAddress, Is.EqualTo(LOOPBACK));
            Assert.That(expectedServerEvent.Source, Is.SameAs(server));
            var foreignHandle = expectedServerEvent.Connection;
            Assert.That(foreignHandle.Id, Is.EqualTo(connection.Id));
            Assert.That(foreignHandle.Generation, Is.EqualTo(connection.Generation));
            Assert.That(foreignHandle, Is.Not.EqualTo(connection));
            Assert.That(client.Send(foreignHandle, delivery, new ArraySegment<byte>(new byte[] { 1 })), Is.EqualTo(RuntimeTransportSendResult.Closed));
            client.Disconnect(foreignHandle);

            var limit = client.GetMaxPayloadBytes(delivery);
            var buffer = Enumerable.Repeat((byte)79, limit + 9).ToArray();
            Assert.That(client.Send(connection, delivery, new ArraySegment<byte>(buffer, 3, limit - 1)), Is.EqualTo(RuntimeTransportSendResult.Accepted));
            Assert.That(client.Send(connection, delivery, new ArraySegment<byte>(buffer, 4, limit)), Is.EqualTo(RuntimeTransportSendResult.Accepted));
            Assert.That(client.Send(connection, delivery, new ArraySegment<byte>(buffer, 4, limit + 1)), Is.EqualTo(RuntimeTransportSendResult.TooLarge));
            Array.Clear(buffer, 0, buffer.Length);

            PumpUntil(server, client, () => serverEvents.Count(entry => entry.Kind == RuntimeTransportEventKind.Payload) == 2);
            Assert.That(serverEvents.Concat(clientEvents).Any(entry => entry.Kind == RuntimeTransportEventKind.Disconnected), Is.False);
            var received = serverEvents.Where(entry => entry.Kind == RuntimeTransportEventKind.Payload).ToArray();
            Assert.That(received.Select(entry => entry.Payload.Count), Is.EquivalentTo(new[] { limit - 1, limit }));
            if (delivery == RuntimeTransportDelivery.ReliableOrdered)
                Assert.That(received.Select(entry => entry.Payload.Count), Is.EqualTo(new[] { limit - 1, limit }));
            foreach (var entry in received)
            {
                Assert.That(entry.Delivery, Is.EqualTo(delivery));
                Assert.That(entry.Source, Is.SameAs(server));
                Assert.That(entry.Connection, Is.EqualTo(expectedServerEvent.Connection));
                Assert.That(entry.Payload, Is.All.EqualTo((byte)79));
            }

            Assert.That(client.SentMessages, Is.EqualTo(2));
            Assert.That(server.ReceivedMessages, Is.EqualTo(2));
            Assert.That(server.ReceivedBytes, Is.EqualTo(client.SentBytes));
        }

        [Test]
        public void ReliableBackpressureReportsAFullNativeWindow()
        {
            using var server = new UnityTransportAdapter();
            using var client = new UnityTransportAdapter();
            var serverEvents = new List<RuntimeTransportEvent>();
            var clientEvents = new List<RuntimeTransportEvent>();
            server.EventReceived += serverEvents.Add;
            client.EventReceived += clientEvents.Add;
            StartPair(server, client, serverEvents, clientEvents);
            var connection = clientEvents.Single().Connection;
            var payload = new ArraySegment<byte>(new byte[128]);
            var result = RuntimeTransportSendResult.Accepted;
            for (var index = 0; index < 4096 && result == RuntimeTransportSendResult.Accepted; index++)
            {
                result = client.Send(connection, RuntimeTransportDelivery.ReliableOrdered, payload);
            }

            Assert.That(result, Is.EqualTo(RuntimeTransportSendResult.Backpressure));
            Assert.That(client.BackpressureCount, Is.EqualTo(1));
            Assert.That(client.SentMessages, Is.Positive);
        }

        [Test]
        public void StopAndReconnectRetiresOnlyTheMatchingConnectionLife()
        {
            using var server = new UnityTransportAdapter();
            using var client = new UnityTransportAdapter();
            var serverEvents = new List<RuntimeTransportEvent>();
            var clientEvents = new List<RuntimeTransportEvent>();
            server.EventReceived += serverEvents.Add;
            client.EventReceived += clientEvents.Add;
            StartPair(server, client, serverEvents, clientEvents);
            var oldConnection = clientEvents.Single().Connection;
            client.Stop();
            PumpUntil(server, client, () => serverEvents.Any(entry => entry.Kind == RuntimeTransportEventKind.Disconnected));
            Assert.That(clientEvents.Count(entry => entry.Kind == RuntimeTransportEventKind.Disconnected), Is.EqualTo(1));

            Assert.That(client.TryConnect(new RuntimeTransportAddress(LOOPBACK, server.BoundPort), out var error), Is.True, error);
            PumpUntil(server, client, () => clientEvents.Count(entry => entry.Kind == RuntimeTransportEventKind.Connected) == 2);
            var newConnection = clientEvents.Last(entry => entry.Kind == RuntimeTransportEventKind.Connected).Connection;
            Assert.That(newConnection.Generation, Is.Not.EqualTo(oldConnection.Generation));
            client.Disconnect(oldConnection);
            Assert.That(client.Send(oldConnection, RuntimeTransportDelivery.ReliableOrdered, new ArraySegment<byte>(new byte[] { 1 })), Is.EqualTo(RuntimeTransportSendResult.Closed));
            Assert.That(client.Send(newConnection, RuntimeTransportDelivery.ReliableOrdered, new ArraySegment<byte>(new byte[] { 2 })), Is.EqualTo(RuntimeTransportSendResult.Accepted));
            PumpUntil(server, client, () => serverEvents.Any(entry => entry.Kind == RuntimeTransportEventKind.Payload));
            Assert.That(serverEvents.Single(entry => entry.Kind == RuntimeTransportEventKind.Payload).Payload, Is.EqualTo(new byte[] { 2 }));
        }

        [Test]
        public void UnavailableEndpointHasOneTerminalOutcomeAndAllowsCleanRestart()
        {
            using var server = new UnityTransportAdapter();
            using var client = new UnityTransportAdapter();
            var serverEvents = new List<RuntimeTransportEvent>();
            var clientEvents = new List<RuntimeTransportEvent>();
            server.EventReceived += serverEvents.Add;
            client.EventReceived += clientEvents.Add;

            Assert.That(server.TryListen(new RuntimeTransportAddress(LOOPBACK, 0), out var started), Is.True, started);
            var address = new RuntimeTransportAddress(LOOPBACK, server.BoundPort);
            server.Stop();

            Assert.That(client.TryConnect(address, out var error), Is.True, error);
            PumpUntil(server, client, () => clientEvents.Count != 0, 10000);
            Assert.That(clientEvents.Single().Kind, Is.EqualTo(RuntimeTransportEventKind.ConnectFailed));
            Assert.That(clientEvents.Single().Reason, Is.Not.Empty);
            client.Stop();
            Assert.That(clientEvents.Count, Is.EqualTo(1));

            clientEvents.Clear();
            StartPair(server, client, serverEvents, clientEvents);
        }

        private static void StartPair(UnityTransportAdapter server, UnityTransportAdapter client, List<RuntimeTransportEvent> serverEvents, List<RuntimeTransportEvent> clientEvents)
        {
            Assert.That(server.TryListen(new RuntimeTransportAddress(LOOPBACK, 0), out var listenError), Is.True, listenError);
            Assert.That(server.BoundPort, Is.Positive);
            Assert.That(client.TryConnect(new RuntimeTransportAddress(LOOPBACK, server.BoundPort), out var connectError), Is.True, connectError);
            PumpUntil(server, client, () => serverEvents.Any(entry => entry.Kind == RuntimeTransportEventKind.Connected) && clientEvents.Any(entry => entry.Kind == RuntimeTransportEventKind.Connected));
        }

        private static void PumpUntil(UnityTransportAdapter server, UnityTransportAdapter client, Func<bool> done, int timeoutMilliseconds = 3000)
        {
            var timer = Stopwatch.StartNew();
            while (!done() && timer.ElapsedMilliseconds < timeoutMilliseconds)
            {
                server.Poll();
                client.Poll();
                Thread.Sleep(1);
            }

            Assert.That(done(), Is.True, $"UDP condition was unmet after {timer.ElapsedMilliseconds} ms.");
        }
    }
}
