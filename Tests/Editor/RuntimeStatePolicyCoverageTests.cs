using System;
using System.Collections.Generic;
using System.Linq;
using DingoGameObjectsCMS.Editor;
using DingoGameObjectsCMS.Protocol;
using DingoGameObjectsCMS.RuntimeObjects;
using DingoGameObjectsCMS.RuntimeObjects.Objects;
using DingoGameObjectsCMS.RuntimeObjects.StateSchema;
using DingoGameObjectsCMS.RuntimeObjects.Stores;
using NUnit.Framework;
using Unity.Entities;

namespace DingoGameObjectsCMS.Tests.Editor
{
    public class RuntimeStatePolicyCoverageTests
    {
        [TestCase(typeof(StatePolicyMissingComponent), "DCS0403")]
        [TestCase(typeof(StatePolicyMissingField), "DCS0406")]
        [TestCase(typeof(StatePolicyUnknownStorage), "DCS0407")]
        [TestCase(typeof(StatePolicyMissingHandler), "DCS0408")]
        [TestCase(typeof(StatePolicyUnresolvedLink), "DCS0409")]
        [TestCase(typeof(StatePolicyProcessEntity), "DCS0409")]
        [TestCase(typeof(StatePolicyMissingDependency), "DCS0410")]
        public void RequiredPolicyDefectsStopValidation(Type component, string code)
        {
            var error = Assert.Throws<InvalidOperationException>(() => Collect(new[] { component }));
            TestContext.WriteLine(error.Message);
            Assert.That(error.Message, Does.Contain(code).And.Contain(component.FullName));
        }

        [Test]
        public void ProfileRoleHasAByteWireIdentityAndGeneratesCompilableCodecSyntax()
        {
            var component = typeof(StatePolicyMissingComponent);
            var fields = new Dictionary<string, RuntimeStateFieldAttribute> { [nameof(StatePolicyMissingComponent.Number)] = new("number", RuntimeStateStorage.Fact, RuntimeStateInitialization.Default) };
            var imported = new Dictionary<Type, RuntimeStatePolicyOverride>();
            imported[component] = new RuntimeStatePolicyOverride(new RuntimeStateComponentAttribute("fixture.custom", component, (RuntimeStateAddress)77), fields);
            var rows = Collect(new[] { component }, imported: imported);
            Assert.That(RuntimeStateCodecEmitter.Generate(rows, "Custom.State", "CustomCodecs"), Does.Contain("(RuntimeStateAddress)77,"));

            imported[component] = new RuntimeStatePolicyOverride(new RuntimeStateComponentAttribute("fixture.custom", component, (RuntimeStateAddress)256), fields);
            var invalid = Assert.Throws<InvalidOperationException>(() => Collect(new[] { component }, imported: imported));
            Assert.That(invalid.Message, Does.Contain("DCS0404"));
        }

        [Test]
        public void DuplicateSchemaKeysAndMultipleOwnersAreRejected()
        {
            var first = typeof(StatePolicyValid);
            var duplicate = typeof(StatePolicyDuplicateKey);
            var duplicateError = Assert.Throws<InvalidOperationException>(() => Collect(new[] { first, duplicate }));
            TestContext.WriteLine(duplicateError.Message);
            Assert.That(duplicateError.Message, Does.Contain("DCS0405").And.Contain("fixture.valid"));

            var overrides = new Dictionary<Type, RuntimeStatePolicyOverride>
            {
                [first] = new RuntimeStatePolicyOverride(
                    new RuntimeStateComponentAttribute("fixture.other", typeof(StatePolicyDuplicateKey), RuntimeStateAddress.World),
                    new Dictionary<string, RuntimeStateFieldAttribute>()),
            };
            var ownerError = Assert.Throws<InvalidOperationException>(() => Collect(new[] { first }, imported: overrides));
            TestContext.WriteLine(ownerError.Message);
            Assert.That(ownerError.Message, Does.Contain("DCS0404").And.Contain(first.FullName));
        }

        [Test]
        public void AllFieldsAreNamedAndExplicitExclusionDiffersFromDerivedState()
        {
            var retained = typeof(StatePolicyValid);
            var excluded = typeof(StatePolicyMissingComponent);
            var rows = Collect(new[] { retained, excluded }, new Dictionary<Type, string> { [excluded] = "A04 scoped fixture." });
            Assert.That(rows.Count, Is.EqualTo(4));
            Assert.That(rows.Single(row => row.Component == excluded).Exclusion, Is.EqualTo("A04 scoped fixture."));
            var derived = rows.Single(row => row.Policy?.Storage == RuntimeStateStorage.Derived);
            Assert.That(derived.Field.Name, Is.EqualTo(nameof(StatePolicyValid.Derived)));
            Assert.That(derived.Policy.Dependencies, Is.EqualTo(new[] { "fact" }));
            var link = rows.Single(row => row.Policy?.ReferenceScope == RuntimeStateReferenceScope.SameOwner);
            Assert.That(link.Policy.ReferenceTarget, Is.EqualTo(retained));
            Assert.That(link.Policy.AllowEmptyReference, Is.True);
        }

        private static IReadOnlyList<RuntimeStatePolicyRow> Collect(Type[] components, IReadOnlyDictionary<Type, string> exclusions = null, IReadOnlyDictionary<Type, RuntimeStatePolicyOverride> imported = null)
        {
            var manifest = new Manifest { Types = components.Select((type, index) => new Entry { RuntimeType = type, Id = index + 1 }).ToList() };
            var delivery = components.Select(type => new RuntimeReplicationPolicyEntry(type, RuntimeReplicationPolicy.Never)).ToArray();
            return RuntimeStatePolicyCoverage.Collect(components, manifest, delivery, new Dictionary<Type, string>(), exclusions ?? new Dictionary<Type, string>(), imported ?? new Dictionary<Type, RuntimeStatePolicyOverride>());
        }
    }

    public class StatePolicyMissingComponent : GameRuntimeComponent
    {
        public int Number;
    }

    [RuntimeStateComponent("fixture.missing-field", typeof(RuntimeStatePolicyCoverageTests), RuntimeStateAddress.StoreObject)]
    public class StatePolicyMissingField : GameRuntimeComponent
    {
        public int Number;
    }

    [RuntimeStateComponent("fixture.unknown-storage", typeof(RuntimeStatePolicyCoverageTests), RuntimeStateAddress.StoreObject)]
    public class StatePolicyUnknownStorage : GameRuntimeComponent
    {
        [RuntimeStateField("number", (RuntimeStateStorage)42, RuntimeStateInitialization.Default)]
        public int Number;
    }

    [RuntimeStateComponent("fixture.invalid-handler", typeof(RuntimeStatePolicyCoverageTests), RuntimeStateAddress.StoreObject)]
    public class StatePolicyMissingHandler : GameRuntimeComponent
    {
        [RuntimeStateField("number", RuntimeStateStorage.Derived, RuntimeStateInitialization.Owner, Dependencies = new[] { "number" }, RestoreHandler = "MissingRestore")]
        public int Number;
    }

    [RuntimeStateComponent("fixture.invalid-link", typeof(RuntimeStatePolicyCoverageTests), RuntimeStateAddress.StoreObject)]
    public class StatePolicyUnresolvedLink : GameRuntimeComponent
    {
        [RuntimeStateField("link", RuntimeStateStorage.Fact, RuntimeStateInitialization.Default)]
        public RuntimeInstance Link;
    }

    [RuntimeStateComponent("fixture.process-link", typeof(RuntimeStatePolicyCoverageTests), RuntimeStateAddress.StoreObject)]
    public class StatePolicyProcessEntity : GameRuntimeComponent
    {
        [RuntimeStateField("entity", RuntimeStateStorage.Fact, RuntimeStateInitialization.Default)]
        public Entity Entity;
    }

    [RuntimeStateComponent("fixture.invalid-dependency", typeof(RuntimeStatePolicyCoverageTests), RuntimeStateAddress.StoreObject)]
    public class StatePolicyMissingDependency : GameRuntimeComponent
    {
        [RuntimeStateField("number", RuntimeStateStorage.Fact, RuntimeStateInitialization.Owner, Dependencies = new[] { "unknown" })]
        public int Number;
    }

    [RuntimeStateComponent("fixture.valid", typeof(StatePolicyValid), RuntimeStateAddress.StoreObject)]
    public class StatePolicyValid : GameRuntimeComponent
    {
        [RuntimeStateField("fact", RuntimeStateStorage.Fact, RuntimeStateInitialization.Default)]
        public int Fact;

        [RuntimeStateField("derived", RuntimeStateStorage.Derived, RuntimeStateInitialization.Owner, RestoreHandler = nameof(Recompute), Dependencies = new[] { "fact" })]
        public int Derived;

        [RuntimeStateField("link", RuntimeStateStorage.Fact, RuntimeStateInitialization.Default, ReferenceTarget = typeof(StatePolicyValid), ReferenceScope = RuntimeStateReferenceScope.SameOwner, AllowEmptyReference = true)]
        public RuntimeInstance Link;

        public void Recompute() => Derived = Fact * 2;
    }

    [RuntimeStateComponent("fixture.valid", typeof(RuntimeStatePolicyCoverageTests), RuntimeStateAddress.StoreObject)]
    public class StatePolicyDuplicateKey : GameRuntimeComponent { }
}
