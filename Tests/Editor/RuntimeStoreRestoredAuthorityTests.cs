using DingoGameObjectsCMS.RuntimeObjects.Stores;
using DingoGameObjectsCMS.Sessions;
using DingoGameObjectsCMS.Tests.Fixtures;
using NUnit.Framework;

namespace DingoGameObjectsCMS.Tests.Editor
{
    public class RuntimeStoreRestoredAuthorityTests
    {
        [Test]
        public void FinalizedPublishedStoreIsAdoptedWithoutSeedingAndUsesTheNewLife()
        {
            using var scope = new RuntimeSessionTestScope();
            var session = scope.Session;
            var firstLife = scope.Life;
            var live = session.Stores.GetOrAddRuntimeStore("restored-authority");
            using var channel = new RuntimeStoreChannel(live.Id);
            var seeded = 0;
            channel.AuthoritativeStoreCreated += _ => seeded++;

            Assert.That(channel.TryAdoptRestoredAuthority(firstLife), Is.False);
            var restored = session.Stores.PrepareRestoreStore(live.Id, StoreRealm.Server);
            session.Stores.FinalizeRestoredSnapshot(restored, 17UL);
            Assert.That(channel.TryAdoptRestoredAuthority(firstLife), Is.False);

            session.Stores.PublishPreparedRestoreStores(new[] { restored }, null, replaceRealm: false, beginNewLife: true);
            Assert.That(channel.TryAdoptRestoredAuthority(firstLife), Is.False);
            Assert.That(channel.TryAdoptRestoredAuthority(session.CurrentLife), Is.True);
            Assert.That(channel.IsAuthoritativeReady, Is.True);
            Assert.That(channel.AuthoritativeStore, Is.SameAs(restored));
            Assert.That(channel.TryGetStoreHandle(out var handle), Is.True);
            Assert.That(handle.TryResolve(session, out var rebound), Is.True);
            Assert.That(rebound, Is.SameAs(restored));
            Assert.That(channel.TryAdoptRestoredAuthority(session.CurrentLife), Is.False);
            channel.SeedAuthoritativeStore();
            Assert.That(seeded, Is.Zero);
            Assert.That(restored.StoreRevision, Is.EqualTo(17UL));
        }
    }
}
