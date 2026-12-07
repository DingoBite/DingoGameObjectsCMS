using System;
using System.Linq;
using DingoGameObjectsCMS.Editor;
using DingoGameObjectsCMS.Protocol;
using DingoGameObjectsCMS.RuntimeObjects.Objects;
using DingoGameObjectsCMS.RuntimeObjects.StateSchema;
using NUnit.Framework;

namespace DingoGameObjectsCMS.Tests.Editor
{
    public class StateCodecEmitterFirstFixture : GameRuntimeComponent
    {
        public int Alpha;
        public int Zulu;
        public int DerivedFirst;
        public int DerivedSecond;
        public int Lifetime = -1;
    }

    public class StateCodecEmitterSecondFixture : GameRuntimeComponent
    {
        public int Fact;
        public int Derived;
    }

    public static class StateCodecEmitterFixtureOwner
    {
        public static void ComputeFirst(StateCodecEmitterFirstFixture value) => value.DerivedFirst = value.Alpha;
        public static void ComputeSecond(StateCodecEmitterFirstFixture value) => value.DerivedSecond = value.DerivedFirst;
        public static void ComputeOther(StateCodecEmitterSecondFixture value) => value.Derived = value.Fact;
    }

    public class RuntimeStateCodecEmitterTests
    {
        private const string FIRST_SCHEMA = "codec.first";
        private const string SECOND_SCHEMA = "codec.second";

        [Test]
        public void FactsUseStableKeysAndLifetimeUsesFreshDefaults()
        {
            var rows = new[]
            {
                Fact<StateCodecEmitterFirstFixture>(FIRST_SCHEMA, nameof(StateCodecEmitterFirstFixture.Alpha), "z-key"),
                Fact<StateCodecEmitterFirstFixture>(FIRST_SCHEMA, nameof(StateCodecEmitterFirstFixture.Zulu), "a-key"),
                Row<StateCodecEmitterFirstFixture>(FIRST_SCHEMA, nameof(StateCodecEmitterFirstFixture.Lifetime), new RuntimeStateFieldAttribute("lifetime", RuntimeStateStorage.Lifetime, RuntimeStateInitialization.Owner)),
            };

            var source = Generate(rows);
            Assert.That(Generate(rows.Reverse().ToArray()), Is.EqualTo(source));
            var zulu = source.IndexOf("writer.WriteInt32(value.@Zulu);", StringComparison.Ordinal);
            Assert.That(zulu, Is.GreaterThanOrEqualTo(0));
            Assert.That(zulu, Is.LessThan(source.IndexOf("writer.WriteInt32(value.@Alpha);", StringComparison.Ordinal)));
            Assert.That(source, Does.Not.Contain("writer.WriteInt32(value.@Lifetime);"));
            Assert.That(source, Does.Contain("value.@Lifetime = defaults.@Lifetime;"));
        }

        [Test]
        public void CompletionOrdersCrossComponentAndLocalDependencies()
        {
            var source = Generate(
                Fact<StateCodecEmitterFirstFixture>(FIRST_SCHEMA, nameof(StateCodecEmitterFirstFixture.Alpha), "fact"),
                Derived<StateCodecEmitterFirstFixture>(FIRST_SCHEMA, nameof(StateCodecEmitterFirstFixture.DerivedFirst), "z-handler", nameof(StateCodecEmitterFixtureOwner.ComputeFirst), $"{SECOND_SCHEMA}/derived"),
                Derived<StateCodecEmitterFirstFixture>(FIRST_SCHEMA, nameof(StateCodecEmitterFirstFixture.DerivedSecond), "a-handler", nameof(StateCodecEmitterFixtureOwner.ComputeSecond), "z-handler"),
                Fact<StateCodecEmitterSecondFixture>(SECOND_SCHEMA, nameof(StateCodecEmitterSecondFixture.Fact), "fact"),
                Derived<StateCodecEmitterSecondFixture>(SECOND_SCHEMA, nameof(StateCodecEmitterSecondFixture.Derived), "derived", nameof(StateCodecEmitterFixtureOwner.ComputeOther), "fact"));

            var crossComponentPrerequisite = source.IndexOf($"(\"{SECOND_SCHEMA}\",", StringComparison.Ordinal);
            Assert.That(crossComponentPrerequisite, Is.GreaterThanOrEqualTo(0));
            Assert.That(crossComponentPrerequisite, Is.LessThan(source.IndexOf($"(\"{FIRST_SCHEMA}\",", StringComparison.Ordinal)));
            var first = source.IndexOf(".@ComputeFirst(value);", StringComparison.Ordinal);
            var second = source.IndexOf(".@ComputeSecond(value);", StringComparison.Ordinal);
            Assert.That(first, Is.GreaterThanOrEqualTo(0));
            Assert.That(first, Is.LessThan(second));
        }

        [Test]
        public void InterleavedCompletionIsDiagnosedBeforeGeneration()
        {
            var exception = Assert.Throws<InvalidOperationException>(() => Generate(
                Fact<StateCodecEmitterFirstFixture>(FIRST_SCHEMA, nameof(StateCodecEmitterFirstFixture.Alpha), "fact"),
                Derived<StateCodecEmitterFirstFixture>(FIRST_SCHEMA, nameof(StateCodecEmitterFirstFixture.DerivedFirst), "first", nameof(StateCodecEmitterFixtureOwner.ComputeFirst), "fact"),
                Derived<StateCodecEmitterFirstFixture>(FIRST_SCHEMA, nameof(StateCodecEmitterFirstFixture.DerivedSecond), "second", nameof(StateCodecEmitterFixtureOwner.ComputeSecond), $"{SECOND_SCHEMA}/derived"),
                Derived<StateCodecEmitterSecondFixture>(SECOND_SCHEMA, nameof(StateCodecEmitterSecondFixture.Derived), "derived", nameof(StateCodecEmitterFixtureOwner.ComputeOther), $"{FIRST_SCHEMA}/first")));
            Assert.That(exception.Message, Does.Contain("DCS0702").And.Contain("interleaved component completion dependencies"));
        }

        private static RuntimeStatePolicyRow Fact<T>(string schema, string field, string key) => Row<T>(schema, field, new RuntimeStateFieldAttribute(key, RuntimeStateStorage.Fact, RuntimeStateInitialization.Default));

        private static RuntimeStatePolicyRow Derived<T>(string schema, string field, string key, string handler, string dependency) =>
            Row<T>(schema, field, new RuntimeStateFieldAttribute(key, RuntimeStateStorage.Derived, RuntimeStateInitialization.Owner)
            {
                RestoreHandler = handler,
                Dependencies = new[] { dependency },
            });

        private static RuntimeStatePolicyRow Row<T>(string schema, string field, RuntimeStateFieldAttribute policy) =>
            new(typeof(T), 0, RuntimeReplicationPolicy.Never, null,
                new RuntimeStateComponentAttribute(schema, typeof(StateCodecEmitterFixtureOwner), RuntimeStateAddress.StoreObject),
                typeof(T).GetField(field), policy, null);

        private static string Generate(params RuntimeStatePolicyRow[] rows) => RuntimeStateCodecEmitter.Generate(rows, "State.Codec.Generated", "GeneratedCodecs");
    }
}
