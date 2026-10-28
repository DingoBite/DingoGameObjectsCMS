using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using DingoGameObjectsCMS.Editor;
using DingoGameObjectsCMS.RuntimeObjects;
using DingoGameObjectsCMS.RuntimeObjects.Commands;
using DingoGameObjectsCMS.RuntimeObjects.Objects;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;
using DingoGameObjectsCMS.RuntimeObjects.Stores;
using NUnit.Framework;
using Unity.Collections;
using UnityEngine.Scripting;

namespace DingoGameObjectsCMS.Tests.Editor
{
    [Serializable, Preserve]
    public class RuntimeCommandSchemaTestCommand : GameRuntimeComponent, ICommandLogic
    {
        public RuntimeInstance Target;
        public int Value;
        [NonSerialized] public Action Executor;

        public void Execute(GameRuntimeCommand command) => Executor?.Invoke();
    }

    [Serializable, Preserve]
    public class RuntimeCommandSchemaDerivedTestCommand : RuntimeCommandSchemaTestCommand { }

    [Serializable, Preserve]
    public class RuntimeCommandSchemaOtherTestCommand : GameRuntimeComponent, ICommandLogic
    {
        public int Value;

        public void Execute(GameRuntimeCommand command) { }
    }

    [Serializable, Preserve]
    public class RuntimeCommandSchemaFloatTestCommand : GameRuntimeComponent, ICommandLogic
    {
        public float Value;

        public void Execute(GameRuntimeCommand command) { }
    }

    [Serializable, Preserve]
    public class RuntimeCommandSchemaUnsupportedTestCommand : GameRuntimeComponent, ICommandLogic
    {
        public Action Unsupported;

        public void Execute(GameRuntimeCommand command) { }
    }

    [Serializable, Preserve]
    public class RuntimeCommandSchemaVariableTestCommand : GameRuntimeComponent, ICommandLogic
    {
        public string Text;
        public int[] Values;
        [NonSerialized] public Action Executor;
        public void Execute(GameRuntimeCommand command) => Executor?.Invoke();
    }

    [Serializable, Preserve]
    public readonly struct RuntimeCommandSchemaReadonlyLeaf
    {
        public readonly int Count;
        public readonly ulong Sequence;
        public readonly bool Enabled;
        public RuntimeCommandSchemaReadonlyLeaf(int count, ulong sequence, bool enabled) { Count = count; Sequence = sequence; Enabled = enabled; }
    }

    [Serializable, Preserve]
    public readonly struct RuntimeCommandSchemaReadonlyResult
    {
        public readonly RuntimeCommandSchemaReadonlyLeaf Leaf;
        public readonly ushort Tag;
        public RuntimeCommandSchemaReadonlyResult(RuntimeCommandSchemaReadonlyLeaf leaf, ushort tag) { Leaf = leaf; Tag = tag; }
    }

    [Serializable, Preserve]
    public readonly struct RuntimeCommandSchemaReadonlyRows
    {
        public readonly RuntimeCommandSchemaReadonlyResult[] Rows;
        public readonly string Label;
        public RuntimeCommandSchemaReadonlyRows(RuntimeCommandSchemaReadonlyResult[] rows, string label) { Rows = rows; Label = label; }
    }

    [Serializable, Preserve]
    public class RuntimeCommandSchemaReadonlyResultCommand : GameRuntimeComponent, ICommandLogic
    {
        public RuntimeCommandSchemaReadonlyResult Result;
        public void Execute(GameRuntimeCommand command) { }
    }

    [Serializable, Preserve]
    public class RuntimeCommandSchemaReadonlyRowsCommand : GameRuntimeComponent, ICommandLogic
    {
        public RuntimeCommandSchemaReadonlyRows Result;
        public void Execute(GameRuntimeCommand command) { }
    }

    [Serializable, Preserve]
    public class RuntimeCommandSchemaReadonlyComponentCommand : GameRuntimeComponent, ICommandLogic
    {
        public readonly int Value;
        public void Execute(GameRuntimeCommand command) { }
    }

    public class RuntimeCommandSchemaFloatTestCodec : RuntimeComponentPatchCodec<RuntimeCommandSchemaFloatTestCommand>
    {
        public override uint FieldCount => 1;
        public RuntimeCommandSchemaFloatTestCodec(uint id) : base(id) { }
        protected override RuntimeCommandSchemaFloatTestCommand CloneTyped(RuntimeCommandSchemaFloatTestCommand value) => new() { Value = value.Value };
        protected override void WriteCanonicalTyped(CanonicalPatchBinaryWriter writer, RuntimeCommandSchemaFloatTestCommand value, RuntimePatchCodecContext context) => writer.WriteSingle(value.Value);
        protected override RuntimeCommandSchemaFloatTestCommand ReadCanonicalTyped(CanonicalPatchBinaryReader reader, RuntimePatchCodecContext context) => new() { Value = reader.ReadSingle() };
        protected override void CollectFieldPatchesTyped(RuntimeCommandSchemaFloatTestCommand baseline, RuntimeCommandSchemaFloatTestCommand current, List<FieldPatch> fields, RuntimePatchCodecContext context) => throw new NotSupportedException();
        protected override void ApplyFieldPatchTyped(RuntimeCommandSchemaFloatTestCommand target, FieldPatch patch, RuntimePatchCodecContext context) => throw new NotSupportedException();
    }

    public class RuntimeCommandSchemaOtherTestCodec : RuntimeComponentPatchCodec<RuntimeCommandSchemaOtherTestCommand>
    {
        public override uint FieldCount => 1;
        public RuntimeCommandSchemaOtherTestCodec(uint id) : base(id) { }
        protected override RuntimeCommandSchemaOtherTestCommand CloneTyped(RuntimeCommandSchemaOtherTestCommand value) => new() { Value = value.Value };
        protected override void WriteCanonicalTyped(CanonicalPatchBinaryWriter writer, RuntimeCommandSchemaOtherTestCommand value, RuntimePatchCodecContext context) => writer.WriteInt32(value.Value);
        protected override RuntimeCommandSchemaOtherTestCommand ReadCanonicalTyped(CanonicalPatchBinaryReader reader, RuntimePatchCodecContext context) => new() { Value = reader.ReadInt32() };
        protected override void CollectFieldPatchesTyped(RuntimeCommandSchemaOtherTestCommand baseline, RuntimeCommandSchemaOtherTestCommand current, List<FieldPatch> fields, RuntimePatchCodecContext context) => throw new NotSupportedException();
        protected override void ApplyFieldPatchTyped(RuntimeCommandSchemaOtherTestCommand target, FieldPatch patch, RuntimePatchCodecContext context) => throw new NotSupportedException();
    }

    public class RuntimeCommandSchemaTestContext : RuntimePatchCodecContext
    {
        public int Writes, Reads;

        public override void WriteRuntimeInstance(CanonicalPatchBinaryWriter writer, in RuntimeInstance value)
        {
            Writes++;
            writer.WriteString(value.StoreId.ToString());
            writer.WriteInt64(value.Id);
            writer.WriteUInt32(value.Epoch);
        }

        public override RuntimeInstance ReadRuntimeInstance(CanonicalPatchBinaryReader reader)
        {
            Reads++;
            return new RuntimeInstance { StoreId = new FixedString32Bytes(reader.ReadString()), Id = reader.ReadInt64(), Epoch = reader.ReadUInt32() };
        }

        public override bool RuntimeInstancesEqual(in RuntimeInstance first, in RuntimeInstance second) => first.Equals(second);
    }

    public class RuntimeCommandSchemaTestCodec : RuntimeComponentPatchCodec<RuntimeCommandSchemaTestCommand>
    {
        public override uint FieldCount => 2;

        public RuntimeCommandSchemaTestCodec(uint commandTypeId) : base(commandTypeId) { }

        protected override RuntimeCommandSchemaTestCommand CloneTyped(RuntimeCommandSchemaTestCommand value) => new() { Target = value.Target, Value = value.Value };

        protected override void WriteCanonicalTyped(CanonicalPatchBinaryWriter writer, RuntimeCommandSchemaTestCommand value, RuntimePatchCodecContext context)
        {
            context.WriteRuntimeInstance(writer, value.Target);
            writer.WriteInt32(value.Value);
        }

        protected override RuntimeCommandSchemaTestCommand ReadCanonicalTyped(CanonicalPatchBinaryReader reader, RuntimePatchCodecContext context) => new() { Target = context.ReadRuntimeInstance(reader), Value = reader.ReadInt32() };
        protected override void CollectFieldPatchesTyped(RuntimeCommandSchemaTestCommand baseline, RuntimeCommandSchemaTestCommand current, List<FieldPatch> fields, RuntimePatchCodecContext context) => throw new NotSupportedException();
        protected override void ApplyFieldPatchTyped(RuntimeCommandSchemaTestCommand target, FieldPatch fieldPatch, RuntimePatchCodecContext context) => throw new NotSupportedException();
    }

    public class RuntimeCommandSchemaNonLogicTestCodec : RuntimeCommandSchemaTestCodec
    {
        public override Type ComponentRuntimeType => typeof(GameRuntimeComponent);

        public RuntimeCommandSchemaNonLogicTestCodec() : base(2) { }
    }

    public class RuntimeCommandSchemaTests
    {
        private const uint COMMAND_ID = uint.MaxValue;
        private readonly string _layoutHash = new('a', 64);
        private string _tempRoot;
        private string _output;

        [SetUp]
        public void SetUp()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), nameof(RuntimeCommandSchemaTests), Guid.NewGuid().ToString("N"));
            _output = Path.Combine(_tempRoot, "Commands.Generated.cs");
        }

        [TearDown]
        public void TearDown()
        {
            if (Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, recursive: true);
        }

        [Test]
        public void RegisteredCommandRoundTripsThroughCanonicalContextWithoutExecutingOrSerializingItsBinding()
        {
            var registry = CreateRegistry();
            var context = new RuntimeCommandSchemaTestContext();
            var executions = 0;
            var original = new RuntimeCommandSchemaTestCommand { Target = new RuntimeInstance { StoreId = "map", Id = 41, Epoch = 7 }, Value = 73, Executor = () => executions++ };
            var command = new GameRuntimeCommand();
            command.AddOrReplace(original);

            var payload = registry.Encode(command, context, out var typeId);
            var decoded = registry.Decode(typeId, payload, context);

            Assert.That(typeId, Is.EqualTo(COMMAND_ID));
            Assert.That(decoded.Components.Count, Is.EqualTo(1));
            Assert.That(decoded.TryGet<RuntimeCommandSchemaTestCommand>(out var result), Is.True);
            Assert.That(result, Is.Not.SameAs(original));
            Assert.That(result.Target, Is.EqualTo(original.Target));
            Assert.That(result.Value, Is.EqualTo(73));
            Assert.That(result.Executor, Is.Null);
            Assert.That(executions, Is.Zero);
            Assert.That(context.Writes, Is.EqualTo(1));
            Assert.That(context.Reads, Is.EqualTo(1));
        }

        [Test]
        public void RegistryRequiresSealingAndRejectsUnknownEmptyOrCompositeCommands()
        {
            var registry = new RuntimeCommandSchemaRegistry();
            registry.Register(new RuntimeCommandSchemaTestCodec(COMMAND_ID), 1, _layoutHash);
            var command = new GameRuntimeCommand();
            command.AddOrReplace(new RuntimeCommandSchemaTestCommand());
            var context = new RuntimeCommandSchemaTestContext();
            Assert.Throws<InvalidOperationException>(() => registry.Encode(command, context, out _));
            Assert.Throws<InvalidOperationException>(() => registry.Decode(COMMAND_ID, Array.Empty<byte>(), context));
            registry.Seal();
            Assert.Throws<NotSupportedException>(() => registry.Encode(new GameRuntimeCommand(), context, out _));
            command.AddOrReplace(new RuntimeCommandSchemaOtherTestCommand());
            Assert.Throws<NotSupportedException>(() => registry.Encode(command, context, out _));
            var unknown = new GameRuntimeCommand();
            unknown.AddOrReplace(new RuntimeCommandSchemaOtherTestCommand());
            Assert.Throws<NotSupportedException>(() => registry.Encode(unknown, context, out _));
            Assert.Throws<NotSupportedException>(() => registry.Decode(17, Array.Empty<byte>(), context));
        }

        [Test]
        public void RegistryUsesExactTypesAndRejectsDuplicateOrInvalidRegistrationsBeforeMutation()
        {
            var registry = new RuntimeCommandSchemaRegistry();
            Assert.Throws<ArgumentException>(() => registry.Register(new RuntimeCommandSchemaNonLogicTestCodec(), 1, _layoutHash));
            Assert.Throws<ArgumentOutOfRangeException>(() => registry.Register(new RuntimeCommandSchemaTestCodec(0), 1, _layoutHash));
            Assert.Throws<ArgumentOutOfRangeException>(() => registry.Register(new RuntimeCommandSchemaTestCodec(COMMAND_ID), 0, _layoutHash));
            Assert.Throws<ArgumentException>(() => registry.Register(new RuntimeCommandSchemaTestCodec(COMMAND_ID), 1, "invalid"));
            Assert.That(registry.Count, Is.Zero);
            registry.Register(new RuntimeCommandSchemaTestCodec(COMMAND_ID), 1, _layoutHash);
            Assert.Throws<InvalidOperationException>(() => registry.Register(new RuntimeCommandSchemaTestCodec(COMMAND_ID), 1, _layoutHash));
            Assert.Throws<InvalidOperationException>(() => registry.Register(new RuntimeCommandSchemaTestCodec(2), 1, _layoutHash));
            Assert.That(registry.Count, Is.EqualTo(1));
            Assert.That(registry.Contains(typeof(RuntimeCommandSchemaTestCommand)), Is.True);
            Assert.That(registry.Contains(typeof(RuntimeCommandSchemaDerivedTestCommand)), Is.False);
            Assert.That(registry.GetTypeId(typeof(RuntimeCommandSchemaTestCommand)), Is.EqualTo(COMMAND_ID));
            registry.Seal();
            var derived = new GameRuntimeCommand();
            derived.AddOrReplace(new RuntimeCommandSchemaDerivedTestCommand());
            Assert.Throws<NotSupportedException>(() => registry.Encode(derived, new RuntimeCommandSchemaTestContext(), out _));
            Assert.Throws<InvalidOperationException>(() => registry.Register(new RuntimeCommandSchemaTestCodec(2), 1, _layoutHash));
        }

        [Test]
        public void DecoderRejectsTrailingAndTruncatedCanonicalBytes()
        {
            var registry = CreateRegistry();
            var context = new RuntimeCommandSchemaTestContext();
            var command = new GameRuntimeCommand();
            command.AddOrReplace(new RuntimeCommandSchemaTestCommand { Value = 17 });
            var payload = registry.Encode(command, context, out var typeId);
            Assert.Catch(() => registry.Decode(typeId, payload.Take(payload.Length - 1).ToArray(), context));
            Assert.Throws<FormatException>(() => registry.Decode(typeId, payload.Concat(new byte[] { 1 }).ToArray(), context));
        }

        [Test]
        public void CatalogIsOrderIndependentAndChangesWithWireIdentityVersionOrLayout()
        {
            var first = new RuntimeCommandSchemaDescriptor(7, 1, _layoutHash);
            var second = new RuntimeCommandSchemaDescriptor(COMMAND_ID, 2, new string('b', 64));
            var expected = RuntimeCommandSchemaCatalog.CalculateHash(new[] { first, second });
            Assert.That(RuntimeCommandSchemaCatalog.CalculateHash(new[] { second, first }), Is.EqualTo(expected));
            Assert.That(RuntimeCommandSchemaCatalog.CalculateHash(new[] { new RuntimeCommandSchemaDescriptor(8, 1, _layoutHash), second }), Is.Not.EqualTo(expected));
            Assert.That(RuntimeCommandSchemaCatalog.CalculateHash(new[] { new RuntimeCommandSchemaDescriptor(7, 2, _layoutHash), second }), Is.Not.EqualTo(expected));
            Assert.That(RuntimeCommandSchemaCatalog.CalculateHash(new[] { new RuntimeCommandSchemaDescriptor(7, 1, new string('c', 64)), second }), Is.Not.EqualTo(expected));
            Assert.Throws<InvalidOperationException>(() => RuntimeCommandSchemaCatalog.CalculateHash(new[] { first, first }));
            var empty = RuntimeCommandSchemaRegistry.CreateEmptySealed();
            Assert.That(empty.IsSealed, Is.True);
            Assert.That(empty.Count, Is.Zero);
            Assert.That(empty.Seal(), Is.EqualTo(RuntimeCommandSchemaRegistry.CreateEmptySealed().CatalogHash));
        }

        [Test]
        public void ExplicitCommandGenerationUsesSharedTypedCodecsAndDoesNotMutateTheStoreLedger()
        {
            var registryHash = RuntimeComponentTypeRegistry.RegistryHash;
            var registryVersion = RuntimeComponentTypeRegistry.InitializationVersion;
            var profile = Profile(new RuntimeCommandSchemaDeclaration(COMMAND_ID, typeof(RuntimeCommandSchemaTestCommand), 3));

            var source = RuntimeCommandSchemaGenerator.Generate(profile);

            Assert.That(source, Does.Contain("public static RuntimeCommandSchemaRegistry CreateRegistry()"));
            Assert.That(source, Does.Contain("COMMAND_4294967295_VERSION = 3"));
            Assert.That(source, Does.Contain("public GeneratedCommands_CommandCodec_4294967295() : base(4294967295u)"));
            Assert.That(source, Does.Contain("RuntimeComponentPatchCodec<global::DingoGameObjectsCMS.Tests.Editor.RuntimeCommandSchemaTestCommand>"));
            Assert.That(source, Does.Contain("context.WriteRuntimeInstance"));
            Assert.That(source, Does.Not.Contain("Executor"));
            Assert.That(source, Does.Not.Contain("RuntimeComponentTypeRegistry"));
            Assert.That(RuntimeComponentTypeRegistry.RegistryHash, Is.EqualTo(registryHash));
            Assert.That(RuntimeComponentTypeRegistry.InitializationVersion, Is.EqualTo(registryVersion));
        }

        [Test]
        public void GeneratedCatalogAndSourceAreDeterministicAcrossDeclarationOrder()
        {
            var first = new RuntimeCommandSchemaDeclaration(COMMAND_ID, typeof(RuntimeCommandSchemaTestCommand));
            var second = new RuntimeCommandSchemaDeclaration(7, typeof(RuntimeCommandSchemaOtherTestCommand));
            Assert.That(RuntimeCommandSchemaGenerator.Generate(Profile(first, second)), Is.EqualTo(RuntimeCommandSchemaGenerator.Generate(Profile(second, first))));
        }

        [Test]
        public void GeneratedCatalogDetectsMemberLayoutAndCommandVersionChanges()
        {
            var original = CatalogHash(RuntimeCommandSchemaGenerator.Generate(Profile(new RuntimeCommandSchemaDeclaration(7, typeof(RuntimeCommandSchemaOtherTestCommand)))));
            var changedLayout = CatalogHash(RuntimeCommandSchemaGenerator.Generate(Profile(new RuntimeCommandSchemaDeclaration(7, typeof(RuntimeCommandSchemaFloatTestCommand)))));
            var changedVersion = CatalogHash(RuntimeCommandSchemaGenerator.Generate(Profile(new RuntimeCommandSchemaDeclaration(7, typeof(RuntimeCommandSchemaOtherTestCommand), 2))));
            Assert.That(changedLayout, Is.Not.EqualTo(original));
            Assert.That(changedVersion, Is.Not.EqualTo(original));
        }

        [Test]
        public void GenerationRejectsDuplicateIdsTypesAndUnsupportedBindingsBeforeWritingAnyProfile()
        {
            var valid = Profile(new RuntimeCommandSchemaDeclaration(7, typeof(RuntimeCommandSchemaOtherTestCommand)));
            RuntimeCommandSchemaGenerator.GenerateAndWrite(valid);
            var original = File.ReadAllText(_output);
            var changed = Profile(new RuntimeCommandSchemaDeclaration(7, typeof(RuntimeCommandSchemaOtherTestCommand), 2));
            var invalid = new RuntimeCommandSchemaGenerationProfile(Path.Combine(_tempRoot, "Invalid.Generated.cs"), "CommandSchemaFixtures", "InvalidCommands", new RuntimeCommandSchemaDeclaration(17, typeof(RuntimeCommandSchemaUnsupportedTestCommand)));
            Assert.Catch(() => RuntimeCommandSchemaGenerator.GenerateAndWrite(changed, invalid));
            Assert.That(File.ReadAllText(_output), Is.EqualTo(original));
            Assert.That(File.Exists(invalid.GeneratedCodePath), Is.False);
            Assert.Throws<InvalidOperationException>(() => RuntimeCommandSchemaGenerator.Generate(Profile(new RuntimeCommandSchemaDeclaration(7, typeof(RuntimeCommandSchemaOtherTestCommand)), new RuntimeCommandSchemaDeclaration(7, typeof(RuntimeCommandSchemaTestCommand)))));
            Assert.Throws<InvalidOperationException>(() => RuntimeCommandSchemaGenerator.Generate(Profile(new RuntimeCommandSchemaDeclaration(7, typeof(RuntimeCommandSchemaOtherTestCommand)), new RuntimeCommandSchemaDeclaration(17, typeof(RuntimeCommandSchemaOtherTestCommand)))));
            Assert.That(File.ReadAllText(_output), Is.EqualTo(original));
        }

        [Test]
        public void OutputFreshnessAndIdempotentGenerationPreserveUnchangedBytesAndTimestamp()
        {
            var profile = Profile(new RuntimeCommandSchemaDeclaration(7, typeof(RuntimeCommandSchemaOtherTestCommand)));
            Assert.That(RuntimeCommandSchemaGenerator.AreOutputsCurrent(profile), Is.False);
            Assert.That(RuntimeCommandSchemaGenerator.GenerateAndWrite(profile), Is.True);
            Assert.That(RuntimeCommandSchemaGenerator.AreOutputsCurrent(profile), Is.True);
            var timestamp = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(_output, timestamp);
            Assert.That(RuntimeCommandSchemaGenerator.GenerateAndWrite(profile), Is.False);
            Assert.That(File.GetLastWriteTimeUtc(_output), Is.EqualTo(timestamp));
            File.AppendAllText(_output, "// stale");
            Assert.That(RuntimeCommandSchemaGenerator.AreOutputsCurrent(profile), Is.False);
            Assert.That(RuntimeCommandSchemaGenerator.GenerateAndWrite(profile), Is.True);
            Assert.That(RuntimeCommandSchemaGenerator.AreOutputsCurrent(profile), Is.True);
        }

        [Test]
        public void AutomaticGenerationPreservesExistingIdentitiesAcrossOrderingAndAppendsAfterTheLedger()
        {
            var previous = new RuntimeCommandSchemaRegistry();
            previous.Register(new RuntimeCommandSchemaFloatTestCodec(7), 1, _layoutHash);
            previous.Reserve(9);
            previous.Seal();
            var first = new RuntimeCommandSchemaDeclaration(typeof(RuntimeCommandSchemaFloatTestCommand));
            var second = new RuntimeCommandSchemaDeclaration(typeof(RuntimeCommandSchemaOtherTestCommand));
            var source = RuntimeCommandSchemaGenerator.Generate(AutoProfile(previous, first, second));
            Assert.That(source, Is.EqualTo(RuntimeCommandSchemaGenerator.Generate(AutoProfile(previous, second, first))));
            Assert.That(source, Does.Contain("GeneratedCommands_CommandCodec_7() : base(7u)"));
            Assert.That(source, Does.Contain("GeneratedCommands_CommandCodec_10() : base(10u)"));
            Assert.That(source, Does.Contain("registry.Reserve(9u);"));
            var updated = new RuntimeCommandSchemaRegistry();
            updated.Register(new RuntimeCommandSchemaFloatTestCodec(7), 1, _layoutHash, 4);
            updated.Register(new RuntimeCommandSchemaOtherTestCodec(10), 1, _layoutHash, 4);
            updated.Reserve(9);
            updated.Seal();
            var appended = RuntimeCommandSchemaGenerator.Generate(AutoProfile(updated, second, new RuntimeCommandSchemaDeclaration(typeof(RuntimeCommandSchemaVariableTestCommand)), first));
            Assert.That(appended, Does.Contain("GeneratedCommands_CommandCodec_7() : base(7u)"));
            Assert.That(appended, Does.Contain("GeneratedCommands_CommandCodec_10() : base(10u)"));
            Assert.That(appended, Does.Contain("GeneratedCommands_CommandCodec_11() : base(11u)"));
        }

        [Test]
        public void AutomaticGenerationReservesRemovedIdentitiesAndNeverReusesAReservation()
        {
            var previous = new RuntimeCommandSchemaRegistry();
            previous.Register(new RuntimeCommandSchemaFloatTestCodec(7), 1, _layoutHash);
            previous.Reserve(9);
            previous.Seal();
            var source = RuntimeCommandSchemaGenerator.Generate(AutoProfile(previous, new RuntimeCommandSchemaDeclaration(typeof(RuntimeCommandSchemaOtherTestCommand))));
            Assert.That(source, Does.Contain("registry.Reserve(7u);"));
            Assert.That(source, Does.Contain("registry.Reserve(9u);"));
            Assert.That(source, Does.Not.Contain("GeneratedCommands_CommandCodec_7"));
            Assert.That(source, Does.Contain("GeneratedCommands_CommandCodec_10() : base(10u)"));
            var removed = new RuntimeCommandSchemaRegistry();
            removed.Reserve(7);
            removed.Reserve(9);
            removed.Seal();
            var reintroduced = RuntimeCommandSchemaGenerator.Generate(AutoProfile(removed, new RuntimeCommandSchemaDeclaration(typeof(RuntimeCommandSchemaFloatTestCommand))));
            Assert.That(reintroduced, Does.Contain("GeneratedCommands_CommandCodec_10() : base(10u)"));
            Assert.That(reintroduced, Does.Not.Contain("GeneratedCommands_CommandCodec_7"));
        }

        [Test]
        public void EmptyAutomaticLedgerAllocatesDeterministicallyAndRejectsMixedOrExhaustedIdentities()
        {
            var empty = RuntimeCommandSchemaRegistry.CreateEmptySealed();
            var first = new RuntimeCommandSchemaDeclaration(typeof(RuntimeCommandSchemaFloatTestCommand));
            var second = new RuntimeCommandSchemaDeclaration(typeof(RuntimeCommandSchemaOtherTestCommand));
            var source = RuntimeCommandSchemaGenerator.Generate(AutoProfile(empty, second, first));
            Assert.That(source, Is.EqualTo(RuntimeCommandSchemaGenerator.Generate(AutoProfile(empty, first, second))));
            Assert.That(source, Does.Contain("GeneratedCommands_CommandCodec_1() : base(1u)"));
            Assert.That(source, Does.Contain("GeneratedCommands_CommandCodec_2() : base(2u)"));
            Assert.Throws<InvalidOperationException>(() => RuntimeCommandSchemaGenerator.Generate(AutoProfile(empty, new RuntimeCommandSchemaDeclaration(1, typeof(RuntimeCommandSchemaFloatTestCommand)))));
            Assert.Throws<InvalidOperationException>(() => RuntimeCommandSchemaGenerator.Generate(Profile(first)));
            var exhausted = new RuntimeCommandSchemaRegistry();
            exhausted.Register(new RuntimeCommandSchemaFloatTestCodec(uint.MaxValue), 1, _layoutHash);
            exhausted.Seal();
            Assert.Throws<InvalidOperationException>(() => RuntimeCommandSchemaGenerator.Generate(AutoProfile(exhausted, first, second)));
        }

        [Test]
        public void GeneratedCanonicalBudgetsUseFiniteSizesAndSharedVariableCeilingWithoutChangingWireIdentity()
        {
            var finite = RuntimeCommandSchemaGenerator.Generate(Profile(new RuntimeCommandSchemaDeclaration(7, typeof(RuntimeCommandSchemaFloatTestCommand))));
            var variable = RuntimeCommandSchemaGenerator.Generate(Profile(new RuntimeCommandSchemaDeclaration(8, typeof(RuntimeCommandSchemaVariableTestCommand))));
            Assert.That(finite, Does.Contain("COMMAND_7_LAYOUT_HASH, 4);"));
            Assert.That(variable, Does.Contain("COMMAND_8_LAYOUT_HASH, -1);"));
            var old = new RuntimeCommandSchemaRegistry();
            old.Register(new RuntimeCommandSchemaFloatTestCodec(7), 1, _layoutHash);
            old.Seal();
            var generated = new RuntimeCommandSchemaRegistry();
            generated.Register(new RuntimeCommandSchemaFloatTestCodec(7), 1, _layoutHash, 4);
            generated.Seal();
            Assert.That(generated.GetTypeId(typeof(RuntimeCommandSchemaFloatTestCommand)), Is.EqualTo(7));
            Assert.That(generated.GetMaximumCanonicalBytes(typeof(RuntimeCommandSchemaFloatTestCommand)), Is.EqualTo(4));
            Assert.That(generated.GetPayloadLimit(typeof(RuntimeCommandSchemaFloatTestCommand)), Is.EqualTo(4));
            Assert.That(old.GetMaximumCanonicalBytes(typeof(RuntimeCommandSchemaFloatTestCommand)), Is.EqualTo(-1));
            Assert.That(old.GetPayloadLimit(7), Is.EqualTo(RuntimeCommandSchemaRegistry.MAX_COMMAND_PAYLOAD_BYTES));
            Assert.That(generated.CatalogHash, Is.EqualTo(old.CatalogHash), "Admission metadata must not invalidate the compiled ledger factory used for regeneration.");
            var command = new GameRuntimeCommand();
            command.AddOrReplace(new RuntimeCommandSchemaFloatTestCommand { Value = 2.5f });
            var context = new RuntimeCommandSchemaTestContext();
            Assert.That(generated.Encode(command, context, out _).Length, Is.EqualTo(4));
            Assert.Throws<FormatException>(() => generated.Decode(7, new byte[5], context));
            Assert.Throws<InvalidOperationException>(() => generated.Reserve(8));
        }

        [Test]
        public void CommandGenerationReconstructsReadonlyNestedValuesWithoutChangingStoreDiscoveryPolicy()
        {
            Assert.Throws<InvalidOperationException>(() => RuntimePatchSchemaDiscovery.DescribeComponent(typeof(RuntimeCommandSchemaReadonlyResultCommand), 7));
            var descriptor = RuntimePatchSchemaDiscovery.DescribeComponent(typeof(RuntimeCommandSchemaReadonlyResultCommand), 7, allowReadonlyValueFields: true);
            Assert.That(descriptor.Fields.Count, Is.EqualTo(1));
            var source = RuntimeCommandSchemaGenerator.Generate(Profile(new RuntimeCommandSchemaDeclaration(7, typeof(RuntimeCommandSchemaReadonlyResultCommand))));
            Assert.That(source, Does.Contain("COMMAND_7_LAYOUT_HASH, 17);"));
            Assert.That(source, Does.Contain("private static readonly FieldInfo BOXED_FIELD_"));
            Assert.That(source, Does.Contain(".SetValue(boxed"));
            Assert.That(source, Does.Contain(".GetField(nameof(global::DingoGameObjectsCMS.Tests.Editor.RuntimeCommandSchemaReadonlyLeaf.@Count))"));
            Assert.That(source, Does.Not.Match(@"value\.@Leaf\.@Count\s*=(?!=)"));
            Assert.That(source, Does.Not.Match(@"result\.@Leaf\.@Count\s*=(?!=)"));
            Assert.That(source, Does.Not.Contain("SupportsPreparedSchemaRestore"));
            Assert.That(source, Does.Not.Contain("InstallPreparedSchemaValuesTyped"));
            Assert.Throws<InvalidOperationException>(() => RuntimeCommandSchemaGenerator.Generate(Profile(new RuntimeCommandSchemaDeclaration(8, typeof(RuntimeCommandSchemaReadonlyComponentCommand)))));
        }

        [Test]
        public void CommandGenerationKeepsReadonlyCollectionValuesAndCloneDataWithoutMutableWireDuplicates()
        {
            var source = RuntimeCommandSchemaGenerator.Generate(Profile(new RuntimeCommandSchemaDeclaration(7, typeof(RuntimeCommandSchemaReadonlyRowsCommand))));
            Assert.That(source, Does.Contain("COMMAND_7_LAYOUT_HASH, -1);"));
            Assert.That(source, Does.Contain("new global::DingoGameObjectsCMS.Tests.Editor.RuntimeCommandSchemaReadonlyResult["));
            Assert.That(source, Does.Contain(".GetField(nameof(global::DingoGameObjectsCMS.Tests.Editor.RuntimeCommandSchemaReadonlyRows.@Rows))"));
            Assert.That(source, Does.Contain(".GetField(nameof(global::DingoGameObjectsCMS.Tests.Editor.RuntimeCommandSchemaReadonlyLeaf.@Sequence))"));
            Assert.That(source, Does.Contain(".SetValue(boxed"));
            Assert.That(source, Does.Not.Match(@"value\.@Rows\s*=(?!=)"));
            Assert.That(source, Does.Not.Match(@"result\.@Rows\s*=(?!=)"));
            Assert.That(source, Does.Not.Contain("SupportsPreparedSchemaRestore"));
            Assert.That(source, Does.Not.Contain("InstallPreparedSchemaValuesTyped"));
        }

        private RuntimeCommandSchemaGenerationProfile AutoProfile(RuntimeCommandSchemaRegistry previous, params RuntimeCommandSchemaDeclaration[] declarations) => new(_output, "CommandSchemaFixtures", "GeneratedCommands", () => previous, declarations);

        private RuntimeCommandSchemaRegistry CreateRegistry()
        {
            var registry = new RuntimeCommandSchemaRegistry();
            registry.Register(new RuntimeCommandSchemaTestCodec(COMMAND_ID), 1, _layoutHash);
            registry.Seal();
            return registry;
        }

        private RuntimeCommandSchemaGenerationProfile Profile(params RuntimeCommandSchemaDeclaration[] declarations) => new(_output, "CommandSchemaFixtures", "GeneratedCommands", declarations);

        private string CatalogHash(string source)
        {
            var declaration = source.Split('\n').Single(line => line.Contains("public const string CATALOG_HASH = "));
            return declaration.Substring(declaration.IndexOf('"') + 1, 64);
        }
    }
}
