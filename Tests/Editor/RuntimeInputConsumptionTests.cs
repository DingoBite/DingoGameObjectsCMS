using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using DingoGameObjectsCMS.Editor;
using DingoGameObjectsCMS.RuntimeObjects;
using DingoGameObjectsCMS.RuntimeObjects.Commands;
using DingoGameObjectsCMS.RuntimeObjects.Objects;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;
using NUnit.Framework;
using DingoGameObjectsCMS.Tests.Editor.Generated;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Scripting;

namespace DingoGameObjectsCMS.Tests.Editor
{
    [Serializable, Preserve]
    public struct RuntimeInputConsumptionTestMotion
    {
        public int Axes;
        public int Look;
        [NonSerialized] public int Local;
    }

    public enum RuntimeInputConsumptionTestTransitionKind : byte { Press, Release, Cancel }

    [Serializable, Preserve]
    public readonly struct RuntimeInputConsumptionTestTransition
    {
        public readonly RuntimeInputConsumptionTestTransitionKind Kind;
        public readonly int Aim;
        public readonly ulong OriginalTick;
        public RuntimeInputConsumptionTestTransition(RuntimeInputConsumptionTestTransitionKind kind, int aim, ulong originalTick) { Kind = kind; Aim = aim; OriginalTick = originalTick; }
    }

    [Serializable, Preserve]
    public class RuntimeInputConsumptionTestCommand : GameRuntimeComponent, ICommandLogic
    {
        public int Actor;
        public RuntimeInputConsumptionTestMotion Motion;
        public List<RuntimeInputConsumptionTestTransition> Transitions;
        [NonSerialized] public Action Executor;
        public int Computed => Actor;
        public void Execute(GameRuntimeCommand command) => Executor?.Invoke();
    }

    [Serializable, Preserve]
    public class RuntimeInputConsumptionArrayTestCommand : GameRuntimeComponent, ICommandLogic
    {
        public RuntimeInputConsumptionTestTransition[] Transitions;
        public void Execute(GameRuntimeCommand command) { }
    }

    [Serializable, Preserve]
    public class RuntimeInputConsumptionBoolTestCommand : GameRuntimeComponent, ICommandLogic
    {
        public bool Pressed;
        public void Execute(GameRuntimeCommand command) { }
    }

    [Serializable, Preserve]
    public class RuntimeInputConsumptionSignalTestCommand : GameRuntimeComponent, ICommandLogic
    {
        [NonSerialized] public Action Executor;
        public void Execute(GameRuntimeCommand command) => Executor?.Invoke();
    }

    [Serializable, Preserve]
    public class RuntimeInputConsumptionAtomTestCommand : GameRuntimeComponent, ICommandLogic
    {
        public Vector2Int Cell;
        public int2 Grid;
        public Hash128 Hash;
        public float2 Motion;
        public RuntimeInstance Target;
        public void Execute(GameRuntimeCommand command) { }
    }

    public class RuntimeInputConsumptionRegistryTestCodec : RuntimeCommandSchemaTestCodec
    {
        public RuntimeInputConsumptionRegistryTestCodec(uint id) : base(id) { }
        public override bool TryGetFieldInfo(uint fieldId, out FieldInfo field)
        {
            field = fieldId == 0 ? typeof(RuntimeCommandSchemaTestCommand).GetField(nameof(RuntimeCommandSchemaTestCommand.Target)) : fieldId == 1 ? typeof(RuntimeCommandSchemaTestCommand).GetField(nameof(RuntimeCommandSchemaTestCommand.Value)) : null;
            return field != null;
        }
    }

    public class RuntimeInputConsumptionMetadataTestCodec<T> : RuntimeComponentPatchCodec<T> where T : GameRuntimeComponent, new()
    {
        private readonly IReadOnlyList<FieldInfo> _fields = RuntimePatchSerializableFieldDiscovery.Collect(typeof(T));
        public override uint FieldCount => (uint)_fields.Count;
        public RuntimeInputConsumptionMetadataTestCodec(uint id) : base(id) { }
        public override bool TryGetFieldInfo(uint fieldId, out FieldInfo field) { field = fieldId < _fields.Count ? _fields[(int)fieldId] : null; return field != null; }
        protected override T CloneTyped(T value) => throw new NotSupportedException("This fixture validates registration metadata only.");
        protected override void WriteCanonicalTyped(CanonicalPatchBinaryWriter writer, T value, RuntimePatchCodecContext context) => throw new NotSupportedException("This fixture validates registration metadata only.");
        protected override T ReadCanonicalTyped(CanonicalPatchBinaryReader reader, RuntimePatchCodecContext context) => throw new NotSupportedException("This fixture validates registration metadata only.");
        protected override void CollectFieldPatchesTyped(T baseline, T current, List<FieldPatch> fields, RuntimePatchCodecContext context) => throw new NotSupportedException("This fixture validates registration metadata only.");
        protected override void ApplyFieldPatchTyped(T target, FieldPatch patch, RuntimePatchCodecContext context) => throw new NotSupportedException("This fixture validates registration metadata only.");
    }

    public class RuntimeInputConsumptionTests
    {
        private const uint COMMAND_ID = 7;
        private readonly string _hash = new('a', 64);

        [Test]
        public void CompiledFieldlessOccurrenceRoundTripsZeroBytesWithoutSerializingOrInvokingItsBinding()
        {
            var registry = RuntimeInputConsumptionSignalFixtureGenerated.CreateRegistry();
            var executions = 0;
            var command = new GameRuntimeCommand();
            command.AddOrReplace(new RuntimeInputConsumptionSignalTestCommand { Executor = () => executions++ });
            var context = new RuntimeCommandSchemaTestContext();
            var payload = registry.Encode(command, context, out var typeId);
            Assert.That(payload, Is.Empty);
            Assert.That(registry.GetMaximumCanonicalBytes(typeof(RuntimeInputConsumptionSignalTestCommand)), Is.Zero);
            Assert.That(registry.GetPayloadLimit(typeof(RuntimeInputConsumptionSignalTestCommand)), Is.EqualTo(1));
            Assert.That(registry.CatalogHash, Is.EqualTo(RuntimeInputConsumptionSignalFixtureGenerated.CATALOG_HASH));
            Assert.That(registry.ConsumptionCatalogHash, Is.EqualTo(RuntimeInputConsumptionSignalFixtureGenerated.CONSUMPTION_CATALOG_HASH));
            var schema = registry.GetConsumption(typeof(RuntimeInputConsumptionSignalTestCommand));
            Assert.That(schema.SharedFields, Is.Empty);
            Assert.That(schema.Units.Single().Kind, Is.EqualTo(RuntimeInputConsumptionKind.OrderedTransition));
            Assert.That(schema.Units.Single().Fields, Is.Empty);
            var decodedCommand = registry.Decode(typeId, payload, context);
            var decoded = decodedCommand.Get<RuntimeInputConsumptionSignalTestCommand>();
            Assert.That(decoded.Executor, Is.Null);
            Assert.That(executions, Is.Zero);
            decoded.Executor = () => executions++;
            Assert.That(executions, Is.Zero, "Binding a declared occurrence must not synthesize an event.");
            decoded.Execute(decodedCommand);
            Assert.That(executions, Is.EqualTo(1));
        }

        [Test]
        public void CompiledGeneratedFixtureRoundTripsTwoTapsInOriginalOrderWithOriginalAimAndNoExecutor()
        {
            var registry = RuntimeInputConsumptionFixtureGenerated.CreateRegistry();
            var context = new RuntimeCommandSchemaTestContext();
            var executions = 0;
            var transitions = new List<RuntimeInputConsumptionTestTransition> { new(RuntimeInputConsumptionTestTransitionKind.Press, 31, 100), new(RuntimeInputConsumptionTestTransitionKind.Release, 32, 100), new(RuntimeInputConsumptionTestTransitionKind.Press, 41, 101), new(RuntimeInputConsumptionTestTransitionKind.Release, 42, 101) };
            var source = new RuntimeInputConsumptionTestCommand { Actor = 9, Motion = new RuntimeInputConsumptionTestMotion { Axes = 3, Look = 7, Local = 999 }, Transitions = transitions, Executor = () => executions++ };
            var command = new GameRuntimeCommand();
            command.AddOrReplace(source);
            var payload = registry.Encode(command, context, out var typeId);
            source.Actor = 0;
            source.Motion = default;
            transitions.Clear();
            var decoded = registry.Decode(typeId, payload, context).Get<RuntimeInputConsumptionTestCommand>();
            Assert.That(decoded.Actor, Is.EqualTo(9));
            Assert.That(decoded.Motion.Axes, Is.EqualTo(3));
            Assert.That(decoded.Motion.Look, Is.EqualTo(7));
            Assert.That(decoded.Motion.Local, Is.Zero);
            Assert.That(decoded.Transitions.Select(value => value.Kind), Is.EqualTo(new[] { RuntimeInputConsumptionTestTransitionKind.Press, RuntimeInputConsumptionTestTransitionKind.Release, RuntimeInputConsumptionTestTransitionKind.Press, RuntimeInputConsumptionTestTransitionKind.Release }));
            Assert.That(decoded.Transitions.Select(value => value.Aim), Is.EqualTo(new[] { 31, 32, 41, 42 }));
            Assert.That(decoded.Transitions.Select(value => value.OriginalTick), Is.EqualTo(new ulong[] { 100, 100, 101, 101 }));
            Assert.That(decoded.Transitions, Is.Not.SameAs(transitions));
            Assert.That(decoded.Executor, Is.Null);
            Assert.That(executions, Is.Zero);
            decoded.Transitions[0] = new RuntimeInputConsumptionTestTransition(RuntimeInputConsumptionTestTransitionKind.Cancel, -1, 999);
            Assert.That(registry.Decode(typeId, payload, context).Get<RuntimeInputConsumptionTestCommand>().Transitions[0].Aim, Is.EqualTo(31));
        }

        [Test]
        public void CompiledGeneratedFixtureRegistersExactSchemasAndTheSeparateSemanticCatalog()
        {
            var registry = RuntimeInputConsumptionFixtureGenerated.CreateRegistry();
            Assert.That(registry.CatalogHash, Is.EqualTo(RuntimeInputConsumptionFixtureGenerated.CATALOG_HASH));
            Assert.That(registry.ConsumptionCatalogHash, Is.EqualTo(RuntimeInputConsumptionFixtureGenerated.CONSUMPTION_CATALOG_HASH));
            Assert.That(registry.ConsumptionCount, Is.EqualTo(registry.Count));
            var schema = registry.GetConsumption(typeof(RuntimeInputConsumptionTestCommand));
            Assert.That(schema.TypeId, Is.EqualTo(registry.GetTypeId(typeof(RuntimeInputConsumptionTestCommand))));
            Assert.That(schema.CommandLayoutHash, Is.EqualTo(registry.Entries.Single(value => value.ComponentType == typeof(RuntimeInputConsumptionTestCommand)).Descriptor.LayoutHash));
            Assert.That(schema.Units.Select(value => value.UnitId), Is.EqualTo(new uint[] { 1, 2 }));
            Assert.That(schema.Units[1].Fields.Single().Segments, Is.EqualTo(new uint[] { 2 }));
            Assert.That(RuntimeCommandSchemaGenerator.AreOutputsCurrent(RuntimeInputConsumptionFixtureGenerator.CreateProfile(), RuntimeInputConsumptionFixtureGenerator.CreateAtomProfile(), RuntimeInputConsumptionFixtureGenerator.CreateSignalProfile()), Is.True);
        }

        [Test]
        public void TypedProfileResolvesNestedFieldsSharedContextAndOneAtomicOrderedCollection()
        {
            var schema = Resolve(Declaration());
            Assert.That(schema.TypeId, Is.EqualTo(COMMAND_ID));
            Assert.That(schema.CommandVersion, Is.EqualTo(1));
            Assert.That(schema.SharedFields.Single().Segments, Is.EqualTo(new uint[] { 0 }));
            Assert.That(schema.Units.Select(value => value.UnitId), Is.EqualTo(new uint[] { 1, 2 }));
            Assert.That(schema.Units[0].Kind, Is.EqualTo(RuntimeInputConsumptionKind.Continuous));
            Assert.That(schema.Units[0].Fields.Select(value => string.Join("/", value.Segments)), Is.EqualTo(new[] { "1/0", "1/1" }));
            Assert.That(schema.Units[1].Kind, Is.EqualTo(RuntimeInputConsumptionKind.OrderedTransition));
            Assert.That(schema.Units[1].Fields.Single().Segments, Is.EqualTo(new uint[] { 2 }), "The whole original trace is one atomic unit, not a bool counter or per-element partial receipt.");
        }

        [Test]
        public void GroupAndFieldDeclarationOrderDoNotChangeGeneratedUnitIdsHashOrSource()
        {
            var first = Declaration();
            var second = RuntimeCommandSchemaDeclaration.For(new RuntimeInputConsumptionDeclaration<RuntimeInputConsumptionTestCommand>().OrderedTransition(value => value.Transitions).Continuous(value => value.Motion.Look, value => value.Motion.Axes).Shared(value => value.Actor));
            Assert.That(RuntimeCommandSchemaGenerator.Generate(Profile(first)), Is.EqualTo(RuntimeCommandSchemaGenerator.Generate(Profile(second))));
            Assert.That(RuntimeInputConsumptionCatalog.CalculateHash(new[] { Resolve(first) }), Is.EqualTo(RuntimeInputConsumptionCatalog.CalculateHash(new[] { Resolve(second) })));
        }

        [Test]
        public void AtomicGroupingAndConsumptionKindChangeSemanticHashWithoutChangingCanonicalCommandSchema()
        {
            var original = Declaration();
            var separate = RuntimeCommandSchemaDeclaration.For(new RuntimeInputConsumptionDeclaration<RuntimeInputConsumptionTestCommand>().Shared(value => value.Actor).Continuous(value => value.Motion.Axes).Continuous(value => value.Motion.Look).OrderedTransition(value => value.Transitions));
            var changedKind = RuntimeCommandSchemaDeclaration.For(new RuntimeInputConsumptionDeclaration<RuntimeInputConsumptionTestCommand>().Shared(value => value.Actor).OrderedTransition(value => value.Motion.Axes, value => value.Motion.Look).OrderedTransition(value => value.Transitions));
            var originalSchema = Resolve(original);
            foreach (var declaration in new[] { separate, changedKind })
            {
                var schema = Resolve(declaration);
                Assert.That(schema.CommandLayoutHash, Is.EqualTo(originalSchema.CommandLayoutHash));
                Assert.That(RuntimeInputConsumptionCatalog.CalculateHash(new[] { schema }), Is.Not.EqualTo(RuntimeInputConsumptionCatalog.CalculateHash(new[] { originalSchema })));
                Assert.That(CatalogConstant(RuntimeCommandSchemaGenerator.Generate(Profile(declaration))), Is.EqualTo(CatalogConstant(RuntimeCommandSchemaGenerator.Generate(Profile(original)))));
            }
        }

        [Test]
        public void ParentStructSelectionCoversAllNestedSerializedFieldsAndExcludedFieldsNeedNoSemantics()
        {
            var declaration = RuntimeCommandSchemaDeclaration.For(new RuntimeInputConsumptionDeclaration<RuntimeInputConsumptionTestCommand>().Shared(value => value.Actor).Continuous(value => value.Motion).OrderedTransition(value => value.Transitions));
            var schema = Resolve(declaration);
            Assert.That(schema.Units[0].Fields.Single().Segments, Is.EqualTo(new uint[] { 1 }));
            Assert.That(RuntimeCommandSchemaGenerator.Generate(Profile(declaration)), Does.Not.Contain(".@Local"));
            Assert.That(RuntimeCommandSchemaGenerator.Generate(Profile(declaration)), Does.Not.Contain("Executor"));
        }

        [Test]
        public void MissingCoverageOverlappingAncestorsDuplicatesAndSharedExecutableOverlapReject()
        {
            var incomplete = RuntimeCommandSchemaDeclaration.For(new RuntimeInputConsumptionDeclaration<RuntimeInputConsumptionTestCommand>().Shared(value => value.Actor).Continuous(value => value.Motion.Axes).OrderedTransition(value => value.Transitions));
            Assert.Throws<InvalidOperationException>(() => Resolve(incomplete));
            var overlapping = RuntimeCommandSchemaDeclaration.For(new RuntimeInputConsumptionDeclaration<RuntimeInputConsumptionTestCommand>().Shared(value => value.Actor).Continuous(value => value.Motion).OrderedTransition(value => value.Motion.Axes, value => value.Transitions));
            Assert.Throws<ArgumentException>(() => Resolve(overlapping));
            var duplicate = RuntimeCommandSchemaDeclaration.For(new RuntimeInputConsumptionDeclaration<RuntimeInputConsumptionTestCommand>().Shared(value => value.Actor).Continuous(value => value.Motion, value => value.Motion).OrderedTransition(value => value.Transitions));
            Assert.Throws<ArgumentException>(() => Resolve(duplicate));
            var shared = RuntimeCommandSchemaDeclaration.For(new RuntimeInputConsumptionDeclaration<RuntimeInputConsumptionTestCommand>().Shared(value => value.Actor, value => value.Motion).Continuous(value => value.Motion).OrderedTransition(value => value.Transitions));
            Assert.Throws<ArgumentException>(() => Resolve(shared));
        }

        [Test]
        public void TypedSelectorsRejectPropertiesMethodsIndexingAndNonSerializedFields()
        {
            Assert.Throws<ArgumentException>(() => new RuntimeInputConsumptionDeclaration<RuntimeInputConsumptionTestCommand>().Continuous(value => value.Computed));
            Assert.Throws<ArgumentException>(() => new RuntimeInputConsumptionDeclaration<RuntimeInputConsumptionTestCommand>().Continuous(value => value.Actor.ToString()));
            Assert.Throws<ArgumentException>(() => new RuntimeInputConsumptionDeclaration<RuntimeInputConsumptionTestCommand>().OrderedTransition(value => value.Transitions[0]));
            Assert.Throws<ArgumentException>(() => new RuntimeInputConsumptionDeclaration<RuntimeInputConsumptionTestCommand>().Continuous(value => value.Actor + 1));
            var excluded = RuntimeCommandSchemaDeclaration.For(new RuntimeInputConsumptionDeclaration<RuntimeInputConsumptionTestCommand>().Shared(value => value.Actor).Continuous(value => value.Motion, value => value.Executor).OrderedTransition(value => value.Transitions));
            Assert.Throws<InvalidOperationException>(() => Resolve(excluded));
        }

        [Test]
        public void TypedDeclarationFreezesSelectionsBeforeLaterBuilderMutation()
        {
            var builder = new RuntimeInputConsumptionDeclaration<RuntimeInputConsumptionTestCommand>().Shared(value => value.Actor).Continuous(value => value.Motion).OrderedTransition(value => value.Transitions);
            var declaration = RuntimeCommandSchemaDeclaration.For(builder);
            var before = RuntimeCommandSchemaGenerator.Generate(Profile(declaration));
            builder.Continuous(value => value.Actor);
            Assert.That(RuntimeCommandSchemaGenerator.Generate(Profile(declaration)), Is.EqualTo(before));
            Assert.Throws<ArgumentException>(() => Resolve(RuntimeCommandSchemaDeclaration.For(builder)));
        }

        [Test]
        public void OrderedArraysAndReadonlyElementPayloadUseTheExistingCanonicalCodecWithoutAnotherDto()
        {
            var declaration = RuntimeCommandSchemaDeclaration.For(new RuntimeInputConsumptionDeclaration<RuntimeInputConsumptionArrayTestCommand>().OrderedTransition(value => value.Transitions));
            var source = RuntimeCommandSchemaGenerator.Generate(Profile(declaration));
            Assert.That(source, Does.Contain("RuntimeInputConsumptionKind.OrderedTransition"));
            Assert.That(source, Does.Contain("new global::DingoGameObjectsCMS.Tests.Editor.RuntimeInputConsumptionTestTransition["));
            Assert.That(source, Does.Contain("RuntimeComponentPatchCodec<global::DingoGameObjectsCMS.Tests.Editor.RuntimeInputConsumptionArrayTestCommand>"));
            Assert.That(source, Does.Not.Contain("Intent"));
            Assert.That(Resolve(declaration).Units.Single().Fields.Single().Segments, Is.EqualTo(new uint[] { 0 }));
        }

        [Test]
        public void ExplicitOrderedBoolIsNotGuessedFromItsTypeOrConvertedToAnEventCounter()
        {
            var declaration = RuntimeCommandSchemaDeclaration.For(new RuntimeInputConsumptionDeclaration<RuntimeInputConsumptionBoolTestCommand>().OrderedTransition(value => value.Pressed));
            var schema = Resolve(declaration);
            Assert.That(schema.Units.Single().Kind, Is.EqualTo(RuntimeInputConsumptionKind.OrderedTransition));
            Assert.That(RuntimeCommandSchemaGenerator.Generate(Profile(declaration)), Does.Contain("writer.WriteBoolean(value)"));
        }

        [Test]
        public void SemanticGenerationPreservesTheOriginalCodecCatalogBudgetAndAutomaticLedger()
        {
            var semantic = RuntimeCommandSchemaGenerator.Generate(Profile(Declaration()));
            var plain = RuntimeCommandSchemaGenerator.Generate(Profile(new RuntimeCommandSchemaDeclaration(typeof(RuntimeInputConsumptionTestCommand))));
            Assert.That(CatalogConstant(semantic), Is.EqualTo(CatalogConstant(plain)));
            Assert.That(CodecSource(semantic), Is.EqualTo(CodecSource(plain)));
            Assert.That(plain, Does.Not.Contain("CONSUMPTION_CATALOG_HASH"));
            Assert.That(semantic, Does.Contain("registry.RegisterConsumption(new RuntimeInputConsumptionSchema(1u"));
            Assert.That(semantic, Does.Contain("COMMAND_1_LAYOUT_HASH, -1);"));
            var previous = new RuntimeCommandSchemaRegistry();
            previous.Register(new RuntimeCommandSchemaTestCodec(COMMAND_ID), 1, _hash);
            previous.Reserve(9);
            previous.Seal();
            var declaration = RuntimeCommandSchemaDeclaration.For(new RuntimeInputConsumptionDeclaration<RuntimeCommandSchemaTestCommand>().Shared(value => value.Target).Continuous(value => value.Value));
            var ledgerSource = RuntimeCommandSchemaGenerator.Generate(Profile(previous, declaration));
            Assert.That(ledgerSource, Does.Contain("registry.Reserve(9u);"));
            Assert.That(ledgerSource, Does.Contain("registry.RegisterConsumption(new RuntimeInputConsumptionSchema(7u"));
            Assert.That(ledgerSource, Does.Contain("GeneratedConsumptionCommands_CommandCodec_7() : base(7u)"));
        }

        [Test]
        public void InvalidConsumptionInLaterProfileDoesNotRewriteEarlierValidOutput()
        {
            var directory = Path.Combine(Path.GetTempPath(), nameof(RuntimeInputConsumptionTests), Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                var valid = ProfileAt(Path.Combine(directory, "Valid.cs"), RuntimeCommandSchemaRegistry.CreateEmptySealed(), Declaration());
                RuntimeCommandSchemaGenerator.GenerateAndWrite(valid);
                var original = File.ReadAllText(valid.GeneratedCodePath);
                var changed = RuntimeCommandSchemaDeclaration.For(new RuntimeInputConsumptionDeclaration<RuntimeInputConsumptionTestCommand>().Shared(value => value.Actor).Continuous(value => value.Motion).OrderedTransition(value => value.Transitions), version: 2);
                var updated = ProfileAt(valid.GeneratedCodePath, RuntimeCommandSchemaRegistry.CreateEmptySealed(), changed);
                var invalid = RuntimeCommandSchemaDeclaration.For(new RuntimeInputConsumptionDeclaration<RuntimeInputConsumptionTestCommand>().Continuous(value => value.Motion));
                var invalidProfile = new RuntimeCommandSchemaGenerationProfile(Path.Combine(directory, "Invalid.cs"), "InputConsumptionFixtures", "OtherConsumptionCommands", RuntimeCommandSchemaRegistry.CreateEmptySealed, invalid);
                Assert.Throws<InvalidOperationException>(() => RuntimeCommandSchemaGenerator.GenerateAndWrite(updated, invalidProfile));
                Assert.That(File.ReadAllText(valid.GeneratedCodePath), Is.EqualTo(original));
                Assert.That(File.Exists(invalidProfile.GeneratedCodePath), Is.False);
            }
            finally { Directory.Delete(directory, recursive: true); }
        }

        [Test]
        public void RuntimeMetadataOwnsAllCallerArraysAndExposesReadOnlyPathsGroupsAndUnits()
        {
            var path = new uint[] { 1, 0 };
            var field = new RuntimeInputFieldPath(path);
            var fields = new[] { field };
            var unit = new RuntimeInputUnitSchema(1, RuntimeInputConsumptionKind.Continuous, fields);
            var units = new[] { unit };
            var shared = new[] { new RuntimeInputFieldPath(0) };
            var schema = new RuntimeInputConsumptionSchema(COMMAND_ID, 1, _hash, shared, units);
            var hash = RuntimeInputConsumptionCatalog.CalculateHash(new[] { schema });
            path[0] = 99;
            fields[0] = new RuntimeInputFieldPath(99);
            units[0] = new RuntimeInputUnitSchema(2, RuntimeInputConsumptionKind.OrderedTransition, new RuntimeInputFieldPath(99));
            shared[0] = new RuntimeInputFieldPath(98);
            Assert.That(RuntimeInputConsumptionCatalog.CalculateHash(new[] { schema }), Is.EqualTo(hash));
            Assert.Throws<NotSupportedException>(() => ((IList<uint>)schema.Units[0].Fields[0].Segments)[0] = 99);
            Assert.Throws<NotSupportedException>(() => ((IList<RuntimeInputUnitSchema>)schema.Units)[0] = units[0]);
            Assert.Throws<NotSupportedException>(() => ((IList<RuntimeInputFieldPath>)schema.SharedFields)[0] = shared[0]);
        }

        [Test]
        public void RuntimeRegistrationRequiresExactCommandSchemaAndDoesNotMutateOnFailure()
        {
            var registry = new RuntimeCommandSchemaRegistry();
            registry.Register(new RuntimeInputConsumptionRegistryTestCodec(COMMAND_ID), 1, _hash);
            RuntimeInputConsumptionSchema Schema(uint id, int version, string hash, uint field = 1) => new(id, version, hash, new[] { new RuntimeInputFieldPath(0) }, new RuntimeInputUnitSchema(1, RuntimeInputConsumptionKind.Continuous, new RuntimeInputFieldPath(field)));
            Assert.Throws<ArgumentException>(() => registry.RegisterConsumption(Schema(8, 1, _hash)));
            Assert.Throws<ArgumentException>(() => registry.RegisterConsumption(Schema(COMMAND_ID, 2, _hash)));
            Assert.Throws<ArgumentException>(() => registry.RegisterConsumption(Schema(COMMAND_ID, 1, new string('b', 64))));
            Assert.Throws<ArgumentException>(() => registry.RegisterConsumption(Schema(COMMAND_ID, 1, _hash, 2)));
            Assert.That(registry.ConsumptionCount, Is.Zero);
            var schema = Schema(COMMAND_ID, 1, _hash);
            registry.RegisterConsumption(schema);
            Assert.Throws<InvalidOperationException>(() => registry.RegisterConsumption(schema));
            Assert.That(registry.GetConsumption(typeof(RuntimeCommandSchemaTestCommand)), Is.SameAs(schema));
            Assert.That(registry.TryGetConsumption(COMMAND_ID, out var found), Is.True);
            Assert.That(found, Is.SameAs(schema));
            registry.Seal();
            Assert.That(registry.ConsumptionCatalogHash, Is.EqualTo(RuntimeInputConsumptionCatalog.CalculateHash(new[] { schema })));
            Assert.Throws<InvalidOperationException>(() => registry.RegisterConsumption(schema));
        }

        [Test]
        public void RuntimeMetadataRejectsDuplicateUnitsInvalidKindsAndOverlapsAndHashesExactSchema()
        {
            var unit = new RuntimeInputUnitSchema(1, RuntimeInputConsumptionKind.Continuous, new RuntimeInputFieldPath(1));
            Assert.Throws<ArgumentOutOfRangeException>(() => new RuntimeInputUnitSchema(0, RuntimeInputConsumptionKind.Continuous, new RuntimeInputFieldPath(1)));
            Assert.Throws<ArgumentOutOfRangeException>(() => new RuntimeInputUnitSchema(1, (RuntimeInputConsumptionKind)99, new RuntimeInputFieldPath(1)));
            Assert.Throws<ArgumentException>(() => new RuntimeInputConsumptionSchema(COMMAND_ID, 1, _hash, Array.Empty<RuntimeInputFieldPath>(), unit, unit));
            Assert.Throws<ArgumentException>(() => new RuntimeInputConsumptionSchema(COMMAND_ID, 1, _hash, new[] { new RuntimeInputFieldPath(1, 0) }, unit));
            var original = new RuntimeInputConsumptionSchema(COMMAND_ID, 1, _hash, Array.Empty<RuntimeInputFieldPath>(), unit);
            var changed = new RuntimeInputConsumptionSchema(COMMAND_ID, 2, _hash, Array.Empty<RuntimeInputFieldPath>(), unit);
            Assert.That(RuntimeInputConsumptionCatalog.CalculateHash(new[] { changed }), Is.Not.EqualTo(RuntimeInputConsumptionCatalog.CalculateHash(new[] { original })));
            Assert.That(RuntimeCommandSchemaRegistry.CreateEmptySealed().ConsumptionCatalogHash, Is.EqualTo(RuntimeInputConsumptionCatalog.CalculateHash(Array.Empty<RuntimeInputConsumptionSchema>())));
            Assert.Throws<ArgumentException>(() => RuntimeInputConsumptionCatalog.CalculateHash(new[] { original, original }));
        }

        [Test]
        public void RuntimeRegistrationRejectsScalarTailUnknownNestedOrdinalCollectionDescentAndUncoveredLeaves()
        {
            var generated = RuntimeInputConsumptionFixtureGenerated.CreateRegistry();
            var entry = generated.Entries.Single(value => value.ComponentType == typeof(RuntimeInputConsumptionTestCommand));
            var registry = new RuntimeCommandSchemaRegistry();
            registry.Register(new RuntimeInputConsumptionMetadataTestCodec<RuntimeInputConsumptionTestCommand>(entry.Descriptor.TypeId), entry.Descriptor.Version, entry.Descriptor.LayoutHash);
            RuntimeInputConsumptionSchema Schema(params RuntimeInputFieldPath[] fields) => new(entry.Descriptor.TypeId, entry.Descriptor.Version, entry.Descriptor.LayoutHash, Array.Empty<RuntimeInputFieldPath>(), new RuntimeInputUnitSchema(1, RuntimeInputConsumptionKind.Continuous, fields));
            var invalid = new[] { Schema(new RuntimeInputFieldPath(0, 999), new RuntimeInputFieldPath(1), new RuntimeInputFieldPath(2)), Schema(new RuntimeInputFieldPath(0), new RuntimeInputFieldPath(1, 999), new RuntimeInputFieldPath(2)), Schema(new RuntimeInputFieldPath(0), new RuntimeInputFieldPath(1), new RuntimeInputFieldPath(2, 0)), Schema(new RuntimeInputFieldPath(0), new RuntimeInputFieldPath(1, 0), new RuntimeInputFieldPath(2)) };
            foreach (var schema in invalid)
            {
                Assert.Throws<ArgumentException>(() => registry.RegisterConsumption(schema));
                Assert.That(registry.ConsumptionCount, Is.Zero);
            }
            registry.RegisterConsumption(generated.GetConsumption(typeof(RuntimeInputConsumptionTestCommand)));
            registry.Seal();
            Assert.That(registry.ConsumptionCount, Is.EqualTo(1));
            Assert.That(registry.Entries.Count, Is.EqualTo(1));
        }

        [Test]
        public void RuntimeCanonicalAtomsRemainAtomicEvenWhenTheirClrStructHasPublicFields()
        {
            for (var root = 0u; root < 5; root++)
            {
                var registry = new RuntimeCommandSchemaRegistry();
                registry.Register(new RuntimeInputConsumptionMetadataTestCodec<RuntimeInputConsumptionAtomTestCommand>(COMMAND_ID), 1, _hash);
                var fields = Enumerable.Range(0, 5).Select(value => value == root ? new RuntimeInputFieldPath((uint)value, 0) : new RuntimeInputFieldPath((uint)value)).ToArray();
                var schema = new RuntimeInputConsumptionSchema(COMMAND_ID, 1, _hash, Array.Empty<RuntimeInputFieldPath>(), new RuntimeInputUnitSchema(1, RuntimeInputConsumptionKind.Continuous, fields));
                Assert.Throws<ArgumentException>(() => registry.RegisterConsumption(schema));
                Assert.That(registry.ConsumptionCount, Is.Zero);
            }
            var validRegistry = RuntimeInputConsumptionAtomFixtureGenerated.CreateRegistry();
            Assert.That(validRegistry.GetConsumption(typeof(RuntimeInputConsumptionAtomTestCommand)).Units.Single().Fields.Count, Is.EqualTo(5));
            Assert.That(validRegistry.ConsumptionCatalogHash, Is.EqualTo(RuntimeInputConsumptionAtomFixtureGenerated.CONSUMPTION_CATALOG_HASH));
            var original = new RuntimeInputConsumptionAtomTestCommand { Cell = new Vector2Int(2, 3), Grid = new int2(4, 5), Hash = Hash128.Compute("input atom fixture"), Motion = new float2(0.25f, -0.5f), Target = new RuntimeInstance { StoreId = "physics", Id = 41, Epoch = 2 } };
            var command = new GameRuntimeCommand();
            command.AddOrReplace(original);
            var context = new RuntimeCommandSchemaTestContext();
            var payload = validRegistry.Encode(command, context, out var typeId);
            var copy = validRegistry.Decode(typeId, payload, context).Get<RuntimeInputConsumptionAtomTestCommand>();
            Assert.That(copy.Cell, Is.EqualTo(original.Cell));
            Assert.That(copy.Grid, Is.EqualTo(original.Grid));
            Assert.That(copy.Hash, Is.EqualTo(original.Hash));
            Assert.That(copy.Motion, Is.EqualTo(original.Motion));
            Assert.That(copy.Target, Is.EqualTo(original.Target));
            Assert.That(context.Writes, Is.EqualTo(1));
            Assert.That(context.Reads, Is.EqualTo(1));
        }

        [Test]
        public void AllSharedFieldsCanAccompanyAnExplicitOrderedOccurrenceWithoutChangingTheOrdinaryCodecOrBudget()
        {
            var declaration = RuntimeCommandSchemaDeclaration.For(new RuntimeInputConsumptionDeclaration<RuntimeCommandSchemaOtherTestCommand>().Shared(value => value.Value).OrderedTransition());
            var semantic = RuntimeCommandSchemaGenerator.Generate(Profile(declaration));
            var ordinary = RuntimeCommandSchemaGenerator.Generate(Profile(new RuntimeCommandSchemaDeclaration(typeof(RuntimeCommandSchemaOtherTestCommand))));
            Assert.That(CatalogConstant(semantic), Is.EqualTo(CatalogConstant(ordinary)));
            Assert.That(CodecSource(semantic), Is.EqualTo(CodecSource(ordinary)));
            Assert.That(semantic, Does.Contain("COMMAND_1_LAYOUT_HASH, 4);"));
            var schema = Resolve(declaration);
            Assert.That(schema.SharedFields.Single().Segments, Is.EqualTo(new uint[] { 0 }));
            Assert.That(schema.Units.Single().Kind, Is.EqualTo(RuntimeInputConsumptionKind.OrderedTransition));
            Assert.That(schema.Units.Single().Fields, Is.Empty);
            var registry = new RuntimeCommandSchemaRegistry();
            registry.Register(new RuntimeInputConsumptionMetadataTestCodec<RuntimeCommandSchemaOtherTestCommand>(COMMAND_ID), schema.CommandVersion, schema.CommandLayoutHash, 4);
            registry.RegisterConsumption(schema);
            registry.Seal();
            Assert.That(registry.ConsumptionCount, Is.EqualTo(1));
            Assert.That(registry.GetPayloadLimit(typeof(RuntimeCommandSchemaOtherTestCommand)), Is.EqualTo(4));
        }

        [Test]
        public void EmptyOrderedOccurrenceHasDeterministicIdentityAlongsideAtomicDataGroups()
        {
            var first = RuntimeCommandSchemaDeclaration.For(new RuntimeInputConsumptionDeclaration<RuntimeInputConsumptionTestCommand>().Shared(value => value.Actor).Continuous(value => value.Motion).OrderedTransition(value => value.Transitions).OrderedTransition());
            var second = RuntimeCommandSchemaDeclaration.For(new RuntimeInputConsumptionDeclaration<RuntimeInputConsumptionTestCommand>().OrderedTransition().OrderedTransition(value => value.Transitions).Continuous(value => value.Motion).Shared(value => value.Actor));
            Assert.That(RuntimeCommandSchemaGenerator.Generate(Profile(first)), Is.EqualTo(RuntimeCommandSchemaGenerator.Generate(Profile(second))));
            var schema = Resolve(first);
            Assert.That(schema.Units.Select(value => value.UnitId), Is.EqualTo(new uint[] { 1, 2, 3 }));
            Assert.That(schema.Units.Single(value => value.Fields.Count == 0).Kind, Is.EqualTo(RuntimeInputConsumptionKind.OrderedTransition));
            Assert.That(RuntimeInputConsumptionCatalog.CalculateHash(new[] { schema }), Is.EqualTo(RuntimeInputConsumptionCatalog.CalculateHash(new[] { Resolve(second) })));
        }

        [Test]
        public void EmptyDeclarationsCannotCreateContinuousStateDuplicateOccurrencesOrBypassCoverage()
        {
            Assert.Throws<ArgumentException>(() => new RuntimeInputConsumptionDeclaration<RuntimeInputConsumptionSignalTestCommand>().Continuous());
            Assert.Throws<ArgumentException>(() => new RuntimeInputUnitSchema(1, RuntimeInputConsumptionKind.Continuous, Array.Empty<RuntimeInputFieldPath>()));
            Assert.Throws<ArgumentException>(() => new RuntimeInputConsumptionDeclaration<RuntimeInputConsumptionSignalTestCommand>().OrderedTransition(null));
            var duplicate = RuntimeCommandSchemaDeclaration.For(new RuntimeInputConsumptionDeclaration<RuntimeInputConsumptionSignalTestCommand>().OrderedTransition().OrderedTransition());
            Assert.Throws<ArgumentException>(() => Resolve(duplicate));
            var unit = new RuntimeInputUnitSchema(1, RuntimeInputConsumptionKind.OrderedTransition, Array.Empty<RuntimeInputFieldPath>());
            var other = new RuntimeInputUnitSchema(2, RuntimeInputConsumptionKind.OrderedTransition, Array.Empty<RuntimeInputFieldPath>());
            Assert.Throws<ArgumentException>(() => new RuntimeInputConsumptionSchema(COMMAND_ID, 1, _hash, Array.Empty<RuntimeInputFieldPath>(), unit, other));
            var uncovered = RuntimeCommandSchemaDeclaration.For(new RuntimeInputConsumptionDeclaration<RuntimeCommandSchemaOtherTestCommand>().OrderedTransition());
            Assert.Throws<InvalidOperationException>(() => Resolve(uncovered));
            var registry = new RuntimeCommandSchemaRegistry();
            registry.Register(new RuntimeInputConsumptionMetadataTestCodec<RuntimeCommandSchemaOtherTestCommand>(COMMAND_ID), 1, _hash);
            Assert.Throws<ArgumentException>(() => registry.RegisterConsumption(new RuntimeInputConsumptionSchema(COMMAND_ID, 1, _hash, Array.Empty<RuntimeInputFieldPath>(), unit)));
            Assert.That(registry.ConsumptionCount, Is.Zero);
        }

        private RuntimeCommandSchemaDeclaration Declaration() => RuntimeCommandSchemaDeclaration.For(new RuntimeInputConsumptionDeclaration<RuntimeInputConsumptionTestCommand>().Shared(value => value.Actor).Continuous(value => value.Motion.Axes, value => value.Motion.Look).OrderedTransition(value => value.Transitions));
        private RuntimeCommandSchemaGenerationProfile Profile(params RuntimeCommandSchemaDeclaration[] declarations) => Profile(RuntimeCommandSchemaRegistry.CreateEmptySealed(), declarations);
        private RuntimeCommandSchemaGenerationProfile Profile(RuntimeCommandSchemaRegistry previous, params RuntimeCommandSchemaDeclaration[] declarations) => ProfileAt(Path.Combine(Path.GetTempPath(), "Consumption.Generated.cs"), previous, declarations);
        private RuntimeCommandSchemaGenerationProfile ProfileAt(string path, RuntimeCommandSchemaRegistry previous, params RuntimeCommandSchemaDeclaration[] declarations) => new(path, "InputConsumptionFixtures", "GeneratedConsumptionCommands", () => previous, declarations);

        private RuntimeInputConsumptionSchema Resolve(RuntimeCommandSchemaDeclaration declaration)
        {
            var component = RuntimePatchSchemaDiscovery.DescribeComponent(declaration.ComponentType, 0, allowReadonlyValueFields: true);
            var layout = RuntimePatchSchemaReconciler.Reconcile(new[] { component.Schema }, "command-component-layout", 1, allowReadonlyValueFields: true);
            return declaration.Consumption.Resolve(component, COMMAND_ID, declaration.Version, layout.SchemaHash);
        }

        private string CatalogConstant(string source) => source.Split('\n').Single(value => value.Contains("public const string CATALOG_HASH = "));
        private string CodecSource(string source) => source.Substring(source.IndexOf("public class GeneratedConsumptionCommands_CommandCodec_", StringComparison.Ordinal));
    }
}
