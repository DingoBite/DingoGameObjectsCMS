using System;
using System.Collections.Generic;
using System.Reflection;
using DingoGameObjectsCMS.RuntimeObjects.Stores;
using DingoGameObjectsCMS.Sessions;
using DingoGameObjectsCMS.Stores;
using DingoGameObjectsCMS.Tests.Fixtures;
using NUnit.Framework;
using Unity.Collections;
using Unity.Entities;

namespace DingoGameObjectsCMS.Tests.Editor
{
    public class RuntimeSessionExecutionTests
    {
        [TestCase(RuntimeExecutionRole.OfflineAuthoritative, RuntimeExecutionPhase.OfflineAuthoritative, RuntimeExecutionPhase.OfflineAuthoritative, StoreRealm.Server, true)]
        [TestCase(RuntimeExecutionRole.ServerAuthoritative, RuntimeExecutionPhase.ServerAuthoritative, RuntimeExecutionPhase.ServerAuthoritative, StoreRealm.Server, true)]
        [TestCase(RuntimeExecutionRole.HostAuthoritative, RuntimeExecutionPhase.HostAuthoritative, RuntimeExecutionPhase.HostAuthoritative, StoreRealm.Server, true)]
        [TestCase(RuntimeExecutionRole.ClientReplica, RuntimeExecutionPhase.ClientConnectingReplica, RuntimeExecutionPhase.ClientReplicaReady, StoreRealm.Client, false)]
        public void ReadinessPreservesRoleAndSelectsExpectedPhase(RuntimeExecutionRole role, RuntimeExecutionPhase initialPhase, RuntimeExecutionPhase readyPhase, StoreRealm realm, bool canMutate)
        {
            using var scope = new RuntimeSessionTestScope(role);
            var stores = scope.Session.Stores;
            var execution = scope.Session.Execution;

            AssertState(stores, execution, role, initialPhase, realm, canMutate);
            execution.SetReplicaReady(true);
            AssertState(stores, execution, role, readyPhase, realm, canMutate);
            execution.SetReplicaReady(false);
            AssertState(stores, execution, role, initialPhase, realm, canMutate);

            const BindingFlags instanceMethods = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
            Assert.That(typeof(RuntimeSessionExecution).GetMethod("SetRole", instanceMethods), Is.Null);
            Assert.That(typeof(RuntimeSessionExecution).GetMethod("ResetState", instanceMethods), Is.Null);
            Assert.That(typeof(RuntimeStoreRegistry).GetMethod("SetRole", instanceMethods), Is.Null);
            scope.Dispose();
            Assert.Throws<ObjectDisposedException>(() => execution.SetReplicaReady(true));
        }

        [Test]
        public void ReplacingReplicaKeepsWireGenerationAndChangesLocalEpoch()
        {
            using var content = new RuntimeSessionTestContent();
            using var world = new World("Session execution replica replacement");
            using var context = content.CreateContext(world, RuntimeExecutionRole.ClientReplica);
            context.BeginLife();
            var stores = context.Stores;
            var id = new FixedString32Bytes("same-generation-replica");
            var first = stores.CreateDetachedStore(id, StoreRealm.Client);
            var replacement = stores.CreateDetachedStore(id, StoreRealm.Client);
            stores.PrepareReplicaStore(first, 7);
            stores.PrepareReplicaStore(replacement, 7);
            Assert.Throws<InvalidOperationException>(() => stores.PublishPreparedReplicaStore(first));
            stores.PublishPreparedReplicaStore(replacement);
            Assert.That(replacement.StoreGeneration, Is.EqualTo(first.StoreGeneration));
            Assert.That(replacement.Epoch, Is.GreaterThan(first.Epoch));

            var next = stores.CreateDetachedStore(id, StoreRealm.Client);
            stores.PrepareReplicaStore(next, 7);
            stores.PublishPreparedReplicaStore(next);
            Assert.That(next.Epoch, Is.GreaterThan(replacement.Epoch));
            Assert.That(replacement.Retired, Is.True);
        }

        [Test]
        public void ClosingLifeClearsActiveBindAndExpiresItsSuspension()
        {
            using var content = new RuntimeSessionTestContent();
            using var world = new World("Session execution bind lifetime");
            using var context = content.CreateContext(world);
            context.BeginLife();
            var stores = context.Stores;
            var id = new FixedString32Bytes("bound-store");
            var bind = stores.ActiveBind(id);
            var first = stores.GetOrAddRuntimeStore(id);
            Assert.That(bind.V, Is.SameAs(first));
            var otherId = new FixedString32Bytes("other-bound-store");
            var otherBind = stores.ActiveBind(otherId);
            stores.GetOrAddRuntimeStore(otherId);

            void OnClosing(RuntimeStore store)
            {
                if (store != null)
                    return;
                Assert.That(otherBind.V, Is.Null);
                Assert.Throws<InvalidOperationException>(() => stores.SuspendActiveStoreBindingNotifications());
            }

            using var suspension = stores.SuspendActiveStoreBindingNotifications();
            bind.AddListener(OnClosing);
            try
            {
                context.BeginLife();
            }
            finally
            {
                bind.RemoveListener(OnClosing);
            }
            Assert.That(bind.V, Is.Null);
            Assert.That(first.Retired, Is.True);
            Assert.That(stores.ActiveStoreBindingNotificationsSuspended, Is.False);

            var replacement = stores.GetOrAddRuntimeStore(id);
            suspension.Dispose();
            Assert.That(bind.V, Is.SameAs(replacement));
        }

        [Test]
        public void BindingFailureCompletesRegistrationAndPairedPublication()
        {
            using var content = new RuntimeSessionTestContent();
            using var world = new World("Session execution publication");
            using var context = content.CreateContext(world);
            var life = context.BeginLife();
            var stores = context.Stores;
            var id = new FixedString32Bytes("publication-guard");
            var registrations = 0;
            void RejectTransition(IReadOnlyDictionary<FixedString32Bytes, RuntimeStore> _)
            {
                Assert.That(stores.IsPublishing, Is.True);
                context.BeginLife();
            }

            stores.ServerStores.AddListener(RejectTransition);
            stores.StoreLifecycleChanged += _ => registrations++;
            try
            {
                var error = Assert.Throws<InvalidOperationException>(() => stores.GetOrAddRuntimeStore(id, ensurePair: true));
                Assert.That(error.Message, Does.Contain("during Store publication"));
                Assert.That(context.CurrentLife, Is.SameAs(life));
                Assert.That(stores.TryGetRuntimeStore(id, StoreRealm.Server, out _), Is.True);
                Assert.That(stores.TryGetRuntimeStore(id, StoreRealm.Client, out _), Is.True);
                Assert.That(registrations, Is.EqualTo(2));
            }
            finally
            {
                stores.ServerStores.RemoveListener(RejectTransition);
            }
        }

        private static void AssertState(RuntimeStoreRegistry stores, RuntimeSessionExecution execution, RuntimeExecutionRole role, RuntimeExecutionPhase phase, StoreRealm realm, bool canMutate)
        {
            var expectedStores = realm == StoreRealm.Server ? stores.ServerStores.V : stores.ClientStores.V;
            var replicaReady = phase == RuntimeExecutionPhase.ClientReplicaReady;
            var state = execution.State.V;
            Assert.That(state.StableRole, Is.EqualTo(role));
            Assert.That(stores.Current, Is.EqualTo(role));
            Assert.That(state.Phase, Is.EqualTo(phase));
            Assert.That(execution.Phase.V, Is.EqualTo(phase));
            Assert.That(execution.ReadRealm, Is.EqualTo(realm));
            Assert.That(execution.WriteRealm, Is.EqualTo(realm));
            Assert.That(execution.CanMutateStores, Is.EqualTo(canMutate));
            Assert.That(execution.IsReplicaReady, Is.EqualTo(replicaReady));
            Assert.That(execution.ActiveStores.V, Is.SameAs(expectedStores));
        }
    }
}
