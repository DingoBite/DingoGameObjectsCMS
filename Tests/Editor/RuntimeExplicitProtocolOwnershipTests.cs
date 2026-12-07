#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using DingoGameObjectsCMS.Protocol;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;
using DingoGameObjectsCMS.RuntimeObjects.Stores;
using DingoGameObjectsCMS.Sessions;
using DingoGameObjectsCMS.Stores;
using NUnit.Framework;
using Unity.Collections;
using Unity.Entities;
using Hash128 = UnityEngine.Hash128;

namespace DingoGameObjectsCMS.Tests.Editor
{
    public class RuntimeExplicitProtocolOwnershipTests
    {
        [Test]
        public void InMemoryBaselineAndDeltaUseSeparateSessionRegistries()
        {
            using var content = new RuntimeSessionTestContent();
            using var authorityWorld = new World("Protocol authority");
            using var replicaWorld = new World("Protocol replica");
            authorityWorld.GetOrCreateSystemManaged<EndSimulationEntityCommandBufferSystem>();
            replicaWorld.GetOrCreateSystemManaged<EndSimulationEntityCommandBufferSystem>();
            using var authority = content.CreateContext(authorityWorld, RuntimeExecutionRole.HostAuthoritative);
            using var replica = content.CreateContext(replicaWorld, RuntimeExecutionRole.ClientReplica);
            var authorityLife = authority.BeginLife();
            var replicaLife = replica.BeginLife();
            var id = new FixedString32Bytes("explicit-protocol-test");
            var source = authority.Stores.GetOrAddRuntimeStore(id, StoreNetDir.S2C);
            var first = Spawn(source, authority, "baseline object");
            source.FlushToQuiescence();

            var assets = RuntimeSessionAssetCatalog.FromLock(authority.Content.LibraryLock);
            var streams = RuntimeStateStreamProfileRegistry.CreateEmptySealed();
            var policies = new RuntimeReplicationPolicyRegistry();
            policies.Seal(Array.Empty<uint>());
            var descriptor = new RuntimeSessionDescriptor { ProtocolVersion = RuntimeProtocol.VERSION, BuildId = "explicit-protocol-test", ContentTypeCatalogHash = authority.Content.ContentTypeCatalogHash, RuntimeSchemaHash = authority.Content.RuntimeSchemaHash, AssetCatalogHash = RuntimeSessionCatalogHasher.CalculateAssets(assets.ManifestEntries), StateStreamCatalogHash = streams.CatalogHash };
            var template = new RuntimeSessionManifestTemplate(descriptor, assets.ManifestEntries, new[] { new RuntimeStoreCatalogEntry { StoreId = id, StoreGeneration = source.StoreGeneration } });
            var serverContext = new RuntimeProtocolContext(template, assets, authority.Content.LibraryLock, authority.Content.Templates, authority.Content.PatchCodecs, policies, authorityWorld, streams, life: authorityLife);
            var clientContext = new RuntimeProtocolContext(RuntimeSessionClientExpectation.FromServerTemplate(template), assets, replica.Content.LibraryLock, replica.Content.Templates, replica.Content.PatchCodecs, policies, replicaWorld, streams, life: replicaLife);

            const int connectionId = 8;
            const ulong nonce = 14;
            var rejections = new List<RuntimeProtocolRejectCode>();
            var baselineChunks = new List<RuntimeBaselineChunk>();
            var deltas = new List<RuntimeClientDeltaEnvelope>();
            var readiness = new List<bool>();
            RuntimeSessionManifestSnapshot offered = null;
            ulong ready = 0;
            using var server = new RuntimeProtocolServerCoordinator(serverContext, new RuntimeProtocolServerOutput((_, manifest) => offered = manifest, (_, code, _) => rejections.Add(code), (_, chunk) => baselineChunks.Add(chunk), (_, delta) => deltas.Add(delta), (_, _) => { }, (in RuntimeReliableDeltaTransportEnvelope _) => true, (in RuntimeBaselineChunk _) => RuntimeProtocol.BASELINE_CHUNK_BYTES));
            using var client = new RuntimeProtocolClientCoordinator(clientContext, new RuntimeProtocolClientOutput((_, _) => { }, session => ready = session, (code, _) => rejections.Add(code), ack => Assert.That(server.ReceiveAck(connectionId, ack).Accepted, Is.True), _ => Assert.Fail("Unexpected resync."), _ => { }), nonce);
            client.ReplicaReadyChanged += readiness.Add;

            Assert.That(replica.Execution.Phase.V, Is.EqualTo(RuntimeExecutionPhase.ClientConnectingReplica));
            server.AddConnection(connectionId);
            client.BeginHandshake();
            Assert.That(server.ReceiveHello(connectionId, descriptor, nonce).Accepted, Is.True);
            Assert.That(offered, Is.Not.Null);
            Assert.That(client.ReceiveManifest(offered.SessionId, offered.Descriptor, offered.Assets, offered.Stores).Accepted, Is.True);
            Assert.That(replica.Execution.Phase.V, Is.EqualTo(RuntimeExecutionPhase.ClientConnectingReplica));
            Assert.That(server.ReceiveReady(connectionId, ready).Accepted, Is.True);
            Assert.That(baselineChunks, Is.Not.Empty);
            foreach (var chunk in baselineChunks)
            {
                client.ReceiveBaselineChunk(chunk, 0);
            }

            var target = replica.Stores.GetRuntimeStore(id, StoreRealm.Client);
            Assert.That(target, Is.Not.Null);
            Assert.That(target.World, Is.SameAs(replicaWorld));
            Assert.That(target.StoreGeneration, Is.EqualTo(source.StoreGeneration));
            Assert.That(target.TryTakeRO(first, out _), Is.True);
            Assert.That(replica.Execution.Phase.V, Is.EqualTo(RuntimeExecutionPhase.ClientReplicaReady));
            Assert.That(readiness, Is.EqualTo(new[] { true }));
            Assert.That(authority.Stores.GetRuntimeStore(id, StoreRealm.Client), Is.Null);
            Assert.That(replica.Stores.GetRuntimeStore(id, StoreRealm.Server), Is.Null);

            var second = Spawn(source, authority, "delta object");
            source.FlushToQuiescence();
            Assert.That(deltas, Is.Not.Empty);
            foreach (var delta in deltas)
            {
                client.ReceiveDelta(delta, 1);
            }
            Assert.That(target.TryTakeRO(second, out _), Is.True);
            Assert.That(target.StoreRevision, Is.EqualTo(source.StoreRevision));
            Assert.That(rejections, Is.Empty);

            authority.Dispose();
            Assert.That(source.Retired, Is.True);
            Assert.That(target.Retired, Is.False);
            Assert.That(target.TryTakeRO(second, out _), Is.True);
            Assert.That(replica.Execution.Phase.V, Is.EqualTo(RuntimeExecutionPhase.ClientReplicaReady));
            replica.BeginLife();
            Assert.That(client.IsReplicaReady, Is.False);
            Assert.Throws<ObjectDisposedException>(() => client.ReceiveDelta(deltas[0], 2));
            Assert.That(target.Retired, Is.True);
            Assert.That(replica.Execution.Phase.V, Is.EqualTo(RuntimeExecutionPhase.ClientConnectingReplica));
            Assert.That(readiness, Is.EqualTo(new[] { true, false }));
        }

        private static long Spawn(RuntimeStore store, RuntimeSessionContext context, string identity)
        {
            var assets = context.Content.LibraryLock;
            var reference = new GameAssetReference(RuntimeSessionTestContent.AssetKey);
            return store.Spawn(new GameAssetInstance(Hash128.Compute(identity), reference, null), assets, context.Content.Templates).InstanceId;
        }

    }
}
#endif
