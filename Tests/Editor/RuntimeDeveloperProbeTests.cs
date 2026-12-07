using DingoGameObjectsCMS.Protocol;
using DingoGameObjectsCMS.Sessions;
using DingoGameObjectsCMS.Tests.Fixtures;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace DingoGameObjectsCMS.Tests.Editor
{
    public class RuntimeDeveloperProbeTests
    {
        [Test]
        public void TrustedParticipantControlsPermissionAndTheRegisteredRouteRejectsARepeat()
        {
            using var world = new RuntimeSessionTestScope();
            var store = world.Session.Stores.GetOrAddRuntimeStore("technical-probe");
            var target = store.Create();
            store.FlushToQuiescence();
            var revision = store.DirtyPublishVersion;
            var evidence = RuntimeDeveloperProbeFixture.Exercise(world.Life, store, target.InstanceId);
            TestContext.Out.WriteLine(evidence.ToString());
            Assert.That((bool)evidence["compiledHandler"], Is.True);
            Assert.That((bool)evidence["registered"], Is.True);
            Assert.That((string)evidence["unauthorized"]["reason"], Is.EqualTo("ValidationFailed"));
            Assert.That((ulong)evidence["unauthorized"]["applications"], Is.Zero);
            Assert.That((bool)evidence["authorized"]["ok"], Is.True);
            Assert.That((ulong)evidence["authorized"]["applications"], Is.EqualTo(1));
            Assert.That((string)evidence["duplicate"]["reason"], Is.EqualTo("InvalidSequence"));
            Assert.That((ulong)evidence["duplicate"]["applications"], Is.EqualTo(1));
            Assert.That((string)evidence["afterDispose"]["reason"], Is.EqualTo("action-unavailable"));
            Assert.That(store.DirtyPublishVersion, Is.EqualTo(revision));
            var request = (JObject)evidence["address"];
            world.Session.BeginLife();
            var stale = RuntimeInspector.Execute(RuntimeDeveloperProbeFixture.OPERATION, request);
            Assert.That((string)stale["reason"], Is.EqualTo("life-unavailable"));
        }
    }
}
