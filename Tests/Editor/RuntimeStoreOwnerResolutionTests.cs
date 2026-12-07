using System;
using DingoGameObjectsCMS.Sessions;
using DingoGameObjectsCMS.Stores;
using DingoGameObjectsCMS.Tests.Fixtures;
using NUnit.Framework;

namespace DingoGameObjectsCMS.Tests.Editor
{
    public class RuntimeStoreOwnerResolutionTests
    {
        [Test]
        public void ObjectsResolveTheirOwnStoreAndNeverTheReplacement()
        {
            using var scope = new RuntimeSessionTestScope(label: "Owner Resolution First");
            var firstRegistry = scope.Session.Stores;
            var secondRegistry = scope.AddPeer(RuntimeExecutionRole.OfflineAuthoritative, "Owner Resolution Second").Stores;
            var firstStore = firstRegistry.GetOrAddRuntimeStore("shared");
            var secondStore = secondRegistry.GetOrAddRuntimeStore("shared");
            var firstObject = firstStore.Create();
            var secondObject = secondStore.Create();

            Assert.That(firstObject.GetStore(), Is.SameAs(firstStore));
            Assert.That(secondObject.GetStore(), Is.SameAs(secondStore));

            var staged = secondRegistry.CreateDetachedStore("shared", StoreRealm.Server);
            try
            {
                Assert.Throws<InvalidOperationException>(() => firstRegistry.SetRuntimeStore(staged));

                var replacement = secondRegistry.SetRuntimeStore(staged);
                Assert.That(secondObject.GetStore(), Is.Null);
                Assert.That(firstObject.GetStore(), Is.SameAs(firstStore));
                Assert.That(replacement.Create().GetStore(), Is.SameAs(replacement));
            }
            finally
            {
                if (!ReferenceEquals(secondRegistry.GetRuntimeStore("shared", StoreRealm.Server), staged))
                    staged.Retire();
            }
        }
    }
}
