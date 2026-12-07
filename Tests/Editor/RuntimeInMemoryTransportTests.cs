using System;
using System.Collections.Generic;
using DingoGameObjectsCMS.Protocol;
using DingoGameObjectsCMS.Transport;
using NUnit.Framework;

namespace DingoGameObjectsCMS.Tests.Editor
{
    public class RuntimeInMemoryTransportTests
    {
        private static readonly RuntimeTransportAddress ADDRESS = new("A", 5);

        [Test]
        public void AdapterIssuerAndConnectionGenerationFenceForeignAndRetiredHandles()
        {
            RuntimeInMemoryTransport.CreatePair(out var first, out var oldClient);
            RuntimeInMemoryTransport.CreatePair(out var second, out var newClient);
            using (first)
            using (second)
            using (oldClient)
            using (newClient)
            {
                var oldHandle = Connect(first, oldClient);
                var newHandle = Connect(second, newClient);
                Assert.That(newHandle.Id, Is.EqualTo(oldHandle.Id));
                Assert.That(newHandle.Generation, Is.EqualTo(oldHandle.Generation));
                Assert.That(newHandle, Is.Not.EqualTo(oldHandle));
                Assert.That(second.Send(oldHandle, RuntimeTransportDelivery.ReliableOrdered, default), Is.EqualTo(RuntimeTransportSendResult.Closed));
                second.Disconnect(oldHandle);
                Assert.That(second.Send(newHandle, RuntimeTransportDelivery.ReliableOrdered, new ArraySegment<byte>(new byte[] { 1 })), Is.EqualTo(RuntimeTransportSendResult.Accepted));

                first.Stop();
                oldClient.Poll();
                var next = Connect(first, oldClient);
                Assert.That(next.Id, Is.EqualTo(oldHandle.Id));
                Assert.That(next.Generation, Is.GreaterThan(oldHandle.Generation));
                Assert.That(first.Send(oldHandle, RuntimeTransportDelivery.ReliableOrdered, default), Is.EqualTo(RuntimeTransportSendResult.Closed));
            }
        }

        [Test]
        public void ScheduledDeliveriesAreDeterministicAndReliableKeepsFifo()
        {
            var a = RunSchedule();
            var b = RunSchedule();
            Assert.That(a, Is.EqualTo(b));
            Assert.That(a, Is.EqualTo(new byte[] { 3, 3, 1, 2 }));
        }

        [Test]
        public void EffectiveLimitsAndQueueBackpressureAreDistinctAndReleaseOnStop()
        {
            var network = new RuntimeInMemoryTransportNetwork();
            using var server = new RuntimeInMemoryTransport(network, 12, 8);
            using var client = new RuntimeInMemoryTransport(network, 12, 8, queueLimit: 2);
            var link = Connect(server, client);
            Assert.That(server.Send(link, RuntimeTransportDelivery.ReliableOrdered, Frame(11)), Is.EqualTo(RuntimeTransportSendResult.Accepted));
            Assert.That(server.Send(link, RuntimeTransportDelivery.ReliableOrdered, Frame(12)), Is.EqualTo(RuntimeTransportSendResult.Accepted));
            Assert.That(server.Send(link, RuntimeTransportDelivery.ReliableOrdered, Frame(13)), Is.EqualTo(RuntimeTransportSendResult.TooLarge));
            Assert.That(server.Send(link, RuntimeTransportDelivery.ReliableOrdered, Frame(12)), Is.EqualTo(RuntimeTransportSendResult.Backpressure));
            Assert.That(client.PendingBytes, Is.EqualTo(23));
            server.Stop();
            Assert.That(client.PendingBytes, Is.Zero);
            Assert.That(client.PendingPayloads, Is.Zero);
        }

        [Test]
        public void AsymmetricPayloadLimitsFailBeforeAnyConnectionCanClaimTheWrongBudget()
        {
            var network = new RuntimeInMemoryTransportNetwork();
            using var server = new RuntimeInMemoryTransport(network, 12, 8);
            using var client = new RuntimeInMemoryTransport(network, 13, 8);
            var events = new List<RuntimeTransportEvent>();
            client.EventReceived += events.Add;
            server.EventReceived += events.Add;
            Assert.That(server.TryListen(ADDRESS, out var error), Is.True, error);
            Assert.That(client.TryConnect(ADDRESS, out error), Is.True, error);

            client.Poll();
            server.Poll();

            Assert.That(events, Has.Count.EqualTo(1));
            Assert.That(events[0].Kind, Is.EqualTo(RuntimeTransportEventKind.ConnectFailed));
            Assert.That(events[0].Connection.Source, Is.SameAs(client));
        }

        [TestCase(RuntimeTransportDelivery.ReliableOrdered)]
        [TestCase(RuntimeTransportDelivery.Unreliable)]
        public void EmptyQueueCanCarryItsAdvertisedMaximum(RuntimeTransportDelivery delivery)
        {
            var network = new RuntimeInMemoryTransportNetwork();
            using var server = new RuntimeInMemoryTransport(network, 8, 8, queueBytesLimit: 4, schedule: (_, _) => new RuntimeInMemoryDelivery(duplicates: 1));
            using var client = new RuntimeInMemoryTransport(network, 4, 4, queueBytesLimit: 4);
            var link = Connect(server, client);
            var received = 0;
            client.EventReceived += value => { if (value.Kind == RuntimeTransportEventKind.Payload) received += value.Payload.Count; };
            Assert.That(server.GetMaxPayloadBytes(delivery), Is.EqualTo(4));
            Assert.That(server.Send(link, delivery, Frame(5)), Is.EqualTo(RuntimeTransportSendResult.TooLarge));
            Assert.That(server.Send(link, delivery, Frame(4)), Is.EqualTo(RuntimeTransportSendResult.Accepted));
            Assert.That(server.Send(link, delivery, Frame(1)), Is.EqualTo(RuntimeTransportSendResult.Backpressure));
            client.Poll();
            Assert.That(received, Is.EqualTo(4));
            Assert.That(server.Send(link, delivery, Frame(4)), Is.EqualTo(RuntimeTransportSendResult.Accepted));
            client.Poll();
            Assert.That(received, Is.EqualTo(8));
        }

        [Test]
        public void ReliableBackpressureCanRecoverAndSustainedCongestionTerminatesExplicitly()
        {
            var network = new RuntimeInMemoryTransportNetwork();
            using var server = new RuntimeInMemoryTransport(network, 100, 100);
            using var client = new RuntimeInMemoryTransport(network, 100, 100, queueLimit: 1);
            var received = new List<ulong>();
            client.EventReceived += value =>
            {
                if (value.Kind != RuntimeTransportEventKind.Payload)
                    return;
                var reader = new RuntimeWireReader(value.Payload);
                Assert.That(RuntimeWireCodec.TryReadHeader(reader, out _), Is.True);
                received.Add(reader.Read<RtSessionReady>().SessionId);
            };
            var attachment = new RuntimeWireLink(server, Connect(server, client));
            var authority = Guid.NewGuid();
            Assert.That(attachment.Send(new RtSessionReady { SessionId = 1 }, authority, 1, RuntimeTransportDelivery.ReliableOrdered, false), Is.EqualTo(RuntimeTransportSendResult.Accepted));
            Assert.That(attachment.Send(new RtSessionReady { SessionId = 2 }, authority, 1, RuntimeTransportDelivery.ReliableOrdered, false), Is.EqualTo(RuntimeTransportSendResult.Accepted));
            attachment.Maintain(0);
            client.Poll();
            attachment.Maintain(1);
            client.Poll();
            Assert.That(received, Is.EqualTo(new ulong[] { 1, 2 }));

            Assert.That(attachment.Send(new RtSessionReady { SessionId = 3 }, authority, 1, RuntimeTransportDelivery.ReliableOrdered, false), Is.EqualTo(RuntimeTransportSendResult.Accepted));
            Assert.That(attachment.Send(new RtSessionReady { SessionId = 4 }, authority, 1, RuntimeTransportDelivery.ReliableOrdered, false), Is.EqualTo(RuntimeTransportSendResult.Accepted));
            attachment.Maintain(2);
            attachment.Maintain(17);
            Assert.That(attachment.Failure, Is.EqualTo("CMS reliable queue backpressure timed out."));
            attachment.Clear();
        }

        [Test]
        public void LastFragmentAtDeadlineCannotPublishBeforeMaintenance()
        {
            using var transport = new RuntimeInMemoryTransport(new RuntimeInMemoryTransportNetwork());
            var attachment = new RuntimeWireLink(transport, new RuntimeTransportConnection(transport, 1, 1));
            var header = new RuntimeWireHeader(RuntimeWireCodec.VERSION, RuntimeWireKind.ReliableFragment, Guid.NewGuid(), 7);
            var first = Fragment(0, 40);
            var last = Fragment(40, 40);

            Assert.That(attachment.AcceptFragment(new RuntimeWireReader(first), header, 0, out _), Is.False);
            var error = Assert.Throws<FormatException>(() => attachment.AcceptFragment(new RuntimeWireReader(last), header, 10, out _));
            StringAssert.Contains("timed out", error.Message);
            Assert.That(attachment.AcceptFragment(new RuntimeWireReader(first), header, 11, out _), Is.False);
            Assert.That(attachment.AcceptFragment(new RuntimeWireReader(first), header, 11.5, out _), Is.False);
            Assert.That(attachment.AcceptFragment(new RuntimeWireReader(last), header, 12, out var complete), Is.True);
            Assert.That(complete.Count, Is.EqualTo(80));
            Assert.That(attachment.AcceptFragment(new RuntimeWireReader(last), header, 12, out _), Is.False);
        }

        [Test]
        public void ClosingBeforeFirstPollProducesOneFailedAttempt()
        {
            RuntimeInMemoryTransport.CreatePair(out var server, out var client);
            using (server)
            using (client)
            {
                var events = new List<RuntimeTransportEvent>();
                client.EventReceived += events.Add;
                Assert.That(server.TryListen(ADDRESS, out var error), Is.True, error);
                Assert.That(client.TryConnect(ADDRESS, out error), Is.True, error);

                server.Stop();
                client.Poll();
                client.Poll();

                Assert.That(events, Has.Count.EqualTo(1));
                Assert.That(events[0].Kind, Is.EqualTo(RuntimeTransportEventKind.ConnectFailed));
            }
        }

        private static byte[] Fragment(int offset, int count)
        {
            using var writer = new RuntimeWireWriter();
            writer.WriteULong(1);
            writer.WriteInt(80);
            writer.WriteInt(offset);
            writer.WriteBytes(new byte[count]);
            return writer.ToArray();
        }

        private static RuntimeTransportConnection Connect(RuntimeInMemoryTransport server, RuntimeInMemoryTransport client)
        {
            var connection = default(RuntimeTransportConnection);
            void Connected(RuntimeTransportEvent value)
            {
                if (value.Kind == RuntimeTransportEventKind.Connected)
                    connection = value.Connection;
            }
            server.EventReceived += Connected;
            Assert.That(server.TryListen(ADDRESS, out var error), Is.True, error);
            Assert.That(client.TryConnect(ADDRESS, out error), Is.True, error);
            server.Poll();
            client.Poll();
            server.EventReceived -= Connected;
            Assert.That(connection.IsValid, Is.True);
            return connection;
        }

        private static List<byte> RunSchedule()
        {
            var network = new RuntimeInMemoryTransportNetwork();
            using var server = new RuntimeInMemoryTransport(network, schedule: (sequence, delivery) => sequence switch
            {
                1 => new RuntimeInMemoryDelivery(delay: 3, drop: true, duplicates: 1),
                3 => new RuntimeInMemoryDelivery(duplicates: 1),
                4 => new RuntimeInMemoryDelivery(drop: true),
                _ => default,
            });
            using var client = new RuntimeInMemoryTransport(network);
            var received = new List<byte>();
            client.EventReceived += value => { if (value.Kind == RuntimeTransportEventKind.Payload) received.Add(value.Payload.Array[value.Payload.Offset]); };
            var link = Connect(server, client);
            for (byte i = 1; i <= 4; i++)
            {
                var value = new byte[] { i };
                var delivery = i <= 2 ? RuntimeTransportDelivery.ReliableOrdered : RuntimeTransportDelivery.Unreliable;
                Assert.That(server.Send(link, delivery, new ArraySegment<byte>(value)), Is.EqualTo(RuntimeTransportSendResult.Accepted));
                value[0] = 125;
            }
            for (var i = 0; i < 6; i++)
            {
                client.Poll();
            }
            return received;
        }

        private static ArraySegment<byte> Frame(int count) => new(new byte[count]);
    }
}
