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
