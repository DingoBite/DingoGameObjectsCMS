using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using DingoGameObjectsCMS.Editor;
using DingoGameObjectsCMS.RuntimeObjects.Commands;
using DingoGameObjectsCMS.RuntimeObjects.Objects;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;
using DingoGameObjectsCMS.Tests.Editor.Generated;
using NUnit.Framework;
using UnityEngine.TestTools;

namespace DingoGameObjectsCMS.Tests.Editor
{
    // All reflection below belongs to Editor fixture setup, never to the runtime validator.
    public static class RuntimeFieldSchemaTestMetadata
    {
        public static RuntimeComponentFieldSchema Create(Type type)
        {
            if (type == typeof(RuntimeInputConsumptionTestCommand))
                return new RuntimeInputConsumptionFixtureGenerated_CommandCodec_1().FieldSchema;
            if (type == typeof(RuntimeInputConsumptionAtomTestCommand))
                return new RuntimeInputConsumptionAtomFixtureGenerated_CommandCodec_1().FieldSchema;
            if (type == typeof(RuntimeInputConsumptionSignalTestCommand))
                return new RuntimeInputConsumptionSignalFixtureGenerated_CommandCodec_1().FieldSchema;
            var component = RuntimePatchSchemaDiscovery.DescribeComponent(type, 0, allowReadonlyValueFields: true);
            return new RuntimeComponentFieldSchema(type, RuntimePatchNumericFieldPaths.Collect(component).ToArray());
        }
    }

    public class RuntimeFieldSchemaProbeCodec : RuntimeCommandSchemaOtherTestCodec
    {
        public RuntimeComponentFieldSchema Metadata;
        public uint DeclaredFieldCount;
        public readonly HashSet<uint> KnownFields = new();
        public override RuntimeComponentFieldSchema FieldSchema => Metadata;
        public override uint FieldCount => DeclaredFieldCount;
        public override bool HasField(uint fieldId) => KnownFields.Contains(fieldId);
        public override bool TryGetFieldInfo(uint fieldId, out FieldInfo field) => throw new AssertionException("The runtime binary and input lanes must not request FieldInfo.");

        public RuntimeFieldSchemaProbeCodec(RuntimeComponentFieldSchema metadata, uint fieldCount, params uint[] fields) : base(7)
        {
            Metadata = metadata;
            DeclaredFieldCount = fieldCount;
            KnownFields.UnionWith(fields);
        }
    }

    public class RuntimeComponentFieldSchemaTests
    {
        private const uint COMPONENT_ID = 7;
        private static readonly string LAYOUT_HASH = new('a', 64);

        [Test]
        public void MetadataOwnsOuterAndInnerArraysAndPublishesSortedReadOnlyPaths()
        {
            var first = new uint[] { 2, 1 };
            var second = new uint[] { 0 };
            var third = new uint[] { 2, 0 };
            var paths = new[] { first, second, third };
            var schema = new RuntimeComponentFieldSchema(typeof(RuntimeCommandSchemaOtherTestCommand), paths);
            first[0] = 99;
            second[0] = 98;
            third[1] = 97;
            paths[0] = new uint[] { 96 };
            Assert.That(schema.ComponentRuntimeType, Is.EqualTo(typeof(RuntimeCommandSchemaOtherTestCommand)));
            Assert.That(schema.RootFieldIds, Is.EqualTo(new uint[] { 0, 2 }));
            Assert.That(schema.LeafPaths.Select(path => string.Join("/", path)), Is.EqualTo(new[] { "0", "2/0", "2/1" }));
            Assert.Throws<NotSupportedException>(() => ((IList<uint>)schema.RootFieldIds)[0] = 42);
            Assert.Throws<NotSupportedException>(() => ((IList<uint>)schema.LeafPaths[0])[0] = 42);
            Assert.Throws<NotSupportedException>(() => ((IList<IReadOnlyList<uint>>)schema.LeafPaths)[0] = Array.Empty<uint>());
        }

        [Test]
        public void MetadataAcceptsAnEmptySchemaAndSparseRootsWithoutInferringDenseIdentity()
        {
            var empty = new RuntimeComponentFieldSchema(typeof(RuntimeInputConsumptionSignalTestCommand));
            Assert.That(empty.RootFieldIds, Is.Empty);
            Assert.That(empty.LeafPaths, Is.Empty);
            var sparse = new RuntimeComponentFieldSchema(typeof(RuntimeCommandSchemaOtherTestCommand), new uint[] { uint.MaxValue }, new uint[] { 3 });
            Assert.That(sparse.RootFieldIds, Is.EqualTo(new uint[] { 3, uint.MaxValue }));
        }

        [TestCase("type")]
        [TestCase("outer")]
        [TestCase("null-path")]
        [TestCase("empty-path")]
        [TestCase("duplicate")]
        [TestCase("ancestor-first")]
        [TestCase("ancestor-last")]
        public void MetadataRejectsMalformedOrOverlappingPaths(string malformed)
        {
            var type = malformed == "type" ? null : typeof(RuntimeCommandSchemaOtherTestCommand);
            var paths = malformed switch
            {
                "outer" => null,
                "null-path" => new uint[][] { null },
                "empty-path" => new[] { Array.Empty<uint>() },
                "duplicate" => new[] { new uint[] { 1, 2 }, new uint[] { 1, 2 } },
                "ancestor-first" => new[] { new uint[] { 1 }, new uint[] { 1, 2 } },
                "ancestor-last" => new[] { new uint[] { 1, 2 }, new uint[] { 1 } },
                _ => new[] { new uint[] { 0 } },
            };
            Assert.Catch<ArgumentException>(() => new RuntimeComponentFieldSchema(type, paths));
        }

        [Test]
        public void BaseCodecDoesNotAdvertiseUnimplementedBinaryMembershipOrInputMetadata()
        {
            var codec = new RuntimeCommandSchemaOtherTestCodec(COMPONENT_ID);
            Assert.That(codec.FieldSchema, Is.Null);
            Assert.That(codec.HasField(0), Is.False);
            Assert.That(codec.HasField(uint.MaxValue), Is.False);
            var registry = Registry(codec);
            Assert.Catch<ArgumentException>(() => registry.RegisterConsumption(Consumption(0)));
            Assert.That(registry.ConsumptionCount, Is.Zero);
        }

        [TestCase("missing")]
        [TestCase("type")]
        [TestCase("count")]
        [TestCase("non-dense")]
        [TestCase("membership")]
        public void InputAdmissionRejectsInconsistentMetadataBeforeInstallingConsumption(string invalid)
        {
            var metadata = invalid switch
            {
                "missing" => null,
                "type" => new RuntimeComponentFieldSchema(typeof(RuntimeCommandSchemaTestCommand), new uint[] { 0 }),
                "non-dense" => new RuntimeComponentFieldSchema(typeof(RuntimeCommandSchemaOtherTestCommand), new uint[] { 1 }),
                _ => new RuntimeComponentFieldSchema(typeof(RuntimeCommandSchemaOtherTestCommand), new uint[] { 0 }),
            };
            var codec = new RuntimeFieldSchemaProbeCodec(metadata, invalid == "count" ? 2u : 1u, invalid is "membership" or "non-dense" ? 1u : 0u);
            var registry = Registry(codec);
            Assert.Catch<ArgumentException>(() => registry.RegisterConsumption(Consumption(0)));
            Assert.That(registry.ConsumptionCount, Is.Zero);
            codec.Metadata = new RuntimeComponentFieldSchema(typeof(RuntimeCommandSchemaOtherTestCommand), new uint[] { 0 });
            codec.DeclaredFieldCount = 1;
            codec.KnownFields.Clear();
            codec.KnownFields.Add(0);
            registry.RegisterConsumption(Consumption(0));
            Assert.That(registry.ConsumptionCount, Is.EqualTo(1));
            Assert.That(registry.GetConsumption(typeof(RuntimeCommandSchemaOtherTestCommand)).Units.Single().Fields.Single().Segments, Is.EqualTo(new uint[] { 0 }));
        }

        [Test]
        public void ValidInputRegistrationUsesMetadataWithoutRequestingAnyFieldInfo()
        {
            var codec = new RuntimeFieldSchemaProbeCodec(new RuntimeComponentFieldSchema(typeof(RuntimeCommandSchemaOtherTestCommand), new uint[] { 0 }), 1, 0);
            var registry = Registry(codec);
            var schema = Consumption(0);
            registry.RegisterConsumption(schema);
            registry.Seal();
            Assert.That(registry.GetConsumption(typeof(RuntimeCommandSchemaOtherTestCommand)), Is.SameAs(schema));
            Assert.That(registry.ConsumptionCatalogHash, Is.EqualTo(RuntimeInputConsumptionCatalog.CalculateHash(new[] { schema })));
        }

        [Test]
        public void BinaryNetworkAcceptsSparseExactMembershipWithoutRequestingFieldInfo()
        {
            var codec = new RuntimeFieldSchemaProbeCodec(null, 2, 2, 9);
            var registry = new RuntimePatchCodecRegistry("metadata-membership-tests");
            registry.Register(codec);
            var network = new RuntimeObjectPatchNetworkCodec(registry);
            var patch = new RuntimeObjectPatch(registry.SchemaHash);
            var component = new ComponentPatch(COMPONENT_ID, ComponentPatchKind.Fields);
            component.Fields.Add(new FieldPatch(9, FieldPatchKind.Remove));
            component.Fields.Add(new FieldPatch(2, FieldPatchKind.Set, new byte[] { 11, 13 }));
            patch.Components.Add(component);
            var bytes = network.Encode(patch);
            var decoded = network.Decode(bytes);
            Assert.That(decoded.Components.Single().Fields.Select(field => field.FieldId), Is.EqualTo(new uint[] { 2, 9 }));
            Assert.That(decoded.Components.Single().Fields[0].Payload, Is.EqualTo(new byte[] { 11, 13 }));
            Assert.That(network.Encode(decoded), Is.EqualTo(bytes));
        }

        [TestCase(0u)]
        [TestCase(1u)]
        [TestCase(3u)]
        [TestCase(8u)]
        [TestCase(10u)]
        [TestCase(uint.MaxValue)]
        public void BinaryNetworkRejectsUnknownSparseIdsOnBothWriteAndRead(uint unknown)
        {
            var codec = new RuntimeFieldSchemaProbeCodec(null, 2, 2, 9);
            var registry = new RuntimePatchCodecRegistry("metadata-membership-tests");
            registry.Register(codec);
            var network = new RuntimeObjectPatchNetworkCodec(registry);
            var patch = new RuntimeObjectPatch(registry.SchemaHash);
            var component = new ComponentPatch(COMPONENT_ID, ComponentPatchKind.Fields);
            component.Fields.Add(new FieldPatch(unknown, FieldPatchKind.Remove));
            patch.Components.Add(component);
            Assert.Throws<InvalidOperationException>(() => network.Encode(patch));
            using var writer = new CanonicalPatchBinaryWriter();
            writer.WriteUInt32(RuntimeObjectPatchNetworkCodec.FORMAT_MAGIC);
            writer.WriteUInt32(RuntimeObjectPatchNetworkCodec.FORMAT_VERSION);
            writer.WriteInt32(1);
            writer.WriteUInt32(COMPONENT_ID);
            writer.WriteByte((byte)ComponentPatchKind.Fields);
            writer.WriteInt32(1);
            writer.WriteUInt32(unknown);
            writer.WriteByte((byte)FieldPatchKind.Remove);
            Assert.Throws<FormatException>(() => network.Decode(writer.ToArray()));
        }

        private static RuntimeCommandSchemaRegistry Registry(RuntimeComponentPatchCodec codec)
        {
            var registry = new RuntimeCommandSchemaRegistry();
            registry.Register(codec, 1, LAYOUT_HASH);
            return registry;
        }

        private static RuntimeInputConsumptionSchema Consumption(params uint[] path) => new(COMPONENT_ID, 1, LAYOUT_HASH, Array.Empty<RuntimeInputFieldPath>(), new RuntimeInputUnitSchema(1, RuntimeInputConsumptionKind.Continuous, new RuntimeInputFieldPath(path)));
    }

    public class RuntimeGeneratedFieldSchemaTests
    {
        private readonly RuntimeGeneratedCodecCompilation _compilation = new();
        private RuntimeComponentPatchCodec[] _codecs;
        private RuntimeComponentPatchCodec _sparseCodec;

        [UnityOneTimeSetUp]
        public IEnumerator CompileGeneratedMetadata()
        {
            if (_codecs != null)
                yield break;
            var profile = new RuntimeCommandSchemaGenerationProfile(Path.Combine(Path.GetTempPath(), "MetadataCommands.Generated.cs"), "DingoGameObjectsCMS.Tests.Editor.GeneratedMetadata", "MetadataCommands", new RuntimeCommandSchemaDeclaration(7, typeof(RuntimeInputConsumptionTestCommand)), new RuntimeCommandSchemaDeclaration(8, typeof(RuntimeInputConsumptionAtomTestCommand)), new RuntimeCommandSchemaDeclaration(9, typeof(RuntimeInputConsumptionArrayTestCommand)), new RuntimeCommandSchemaDeclaration(10, typeof(RuntimeInputConsumptionSignalTestCommand)));
            var source = RuntimeCommandSchemaGenerator.Generate(profile);
            var sparse = RuntimePatchSchemaDiscovery.DescribeComponent(typeof(RuntimeCommandSchemaOtherTestCommand), 77, allowReadonlyValueFields: true);
            sparse.Fields.Single().Schema.FieldId = 9;
            var sparseSource = new RuntimePatchSourceBuilder();
            sparseSource.Open("namespace DingoGameObjectsCMS.Tests.Editor.GeneratedMetadata");
            RuntimePatchCodeEmitter.EmitComponentCodec(sparseSource, sparse, new RuntimePatchCodeEmissionProfile("DingoGameObjectsCMS.Tests.Editor.GeneratedMetadata", "MetadataCommands"), "SparseMetadataCodec", 77);
            sparseSource.Close();
            source += sparseSource.ToString();
            Assert.That(source, Does.Not.Contain("RuntimePatchSerializableFieldDiscovery"));
            Assert.That(source, Does.Not.Contain("GetFields("));
            yield return _compilation.Compile(source, typeof(RuntimeComponentFieldSchemaTests), "DingoGameObjectsCMS.Tests.Editor.GeneratedMetadata.MetadataCommands", nameof(RuntimeGeneratedFieldSchemaTests));
            _codecs = Enumerable.Range(7, 4).Select(id => (RuntimeComponentPatchCodec)Activator.CreateInstance(_compilation.RegistryType.Assembly.GetType("DingoGameObjectsCMS.Tests.Editor.GeneratedMetadata.MetadataCommands_CommandCodec_" + id, throwOnError: true))).ToArray();
            _sparseCodec = (RuntimeComponentPatchCodec)Activator.CreateInstance(_compilation.RegistryType.Assembly.GetType("DingoGameObjectsCMS.Tests.Editor.GeneratedMetadata.SparseMetadataCodec", throwOnError: true));
        }

        [OneTimeTearDown]
        public void ReleaseCompilerFiles() => _compilation.ReleaseCompilerFiles();

        [Test]
        public void CompiledMetadataExpandsOnlyStructsAndKeepsAtomsCollectionsAndFieldlessCommandsExact()
        {
            AssertPaths(_codecs[0], typeof(RuntimeInputConsumptionTestCommand), new[] { "0", "1/0", "1/1", "2" });
            AssertPaths(_codecs[1], typeof(RuntimeInputConsumptionAtomTestCommand), new[] { "0", "1", "2", "3", "4" });
            AssertPaths(_codecs[2], typeof(RuntimeInputConsumptionArrayTestCommand), new[] { "0" });
            AssertPaths(_codecs[3], typeof(RuntimeInputConsumptionSignalTestCommand), Array.Empty<string>());
            Assert.That(_codecs[0].FieldSchema.LeafPaths.Select(path => string.Join("/", path)), Does.Not.Contain("1/2"), "NonSerialized members must not enter the leaf metadata.");
        }

        [Test]
        public void CompiledMetadataIsStableSharedOwnedAndReadOnlyAcrossCodecInstances()
        {
            foreach (var codec in _codecs)
            {
                var second = (RuntimeComponentPatchCodec)Activator.CreateInstance(codec.GetType());
                Assert.That(codec.FieldSchema, Is.SameAs(codec.FieldSchema));
                Assert.That(second.FieldSchema, Is.SameAs(codec.FieldSchema));
                if (codec.FieldSchema.LeafPaths.Count == 0)
                    continue;
                Assert.Throws<NotSupportedException>(() => ((IList<uint>)codec.FieldSchema.LeafPaths[0])[0] = uint.MaxValue);
                Assert.Throws<NotSupportedException>(() => ((IList<IReadOnlyList<uint>>)codec.FieldSchema.LeafPaths)[0] = Array.Empty<uint>());
            }
        }

        [Test]
        public void CompiledMetadataHolderHasAnExplicitInitializationBoundary()
        {
            foreach (var codec in _codecs.Concat(new[] { _sparseCodec }))
            {
                var holder = codec.GetType().GetNestedType("NumericFieldSchemaHolder", BindingFlags.Public | BindingFlags.NonPublic);
                Assert.That(holder, Is.Not.Null);
                Assert.That(holder.TypeInitializer, Is.Not.Null);
                Assert.That((holder.Attributes & TypeAttributes.BeforeFieldInit) == 0, Is.True, "HasField and ordinary codec construction must not permit eager numeric path initialization.");
            }
        }

        [Test]
        public void CompiledMembershipUsesActualSparseSchemaIdsRatherThanFieldCount()
        {
            Assert.That(_sparseCodec.FieldCount, Is.EqualTo(1));
            Assert.That(_sparseCodec.HasField(9), Is.True);
            Assert.That(_sparseCodec.HasField(0), Is.False);
            Assert.That(_sparseCodec.HasField(1), Is.False);
            Assert.That(_sparseCodec.HasField(8), Is.False);
            Assert.That(_sparseCodec.HasField(10), Is.False);
            Assert.That(_sparseCodec.HasField(uint.MaxValue), Is.False);
            Assert.That(_sparseCodec.FieldSchema.RootFieldIds, Is.EqualTo(new uint[] { 9 }));
            Assert.That(_sparseCodec.FieldSchema.LeafPaths.Select(path => string.Join("/", path)), Is.EqualTo(new[] { "9" }));
        }

        [Test]
        public void CompiledMetadataRegistersNestedParentSelectionsAndExplicitFieldlessOccurrences()
        {
            var registry = (RuntimeCommandSchemaRegistry)_compilation.RegistryType.GetMethod("CreateRegistry").Invoke(null, null);
            foreach (var codec in _codecs)
            {
                var schema = new RuntimeInputConsumptionSchema(codec.ComponentTypeId, 1, registry.Entries.Single(entry => entry.Descriptor.TypeId == codec.ComponentTypeId).Descriptor.LayoutHash, codec.FieldSchema.RootFieldIds.Select(root => new RuntimeInputFieldPath(root)).ToArray(), new RuntimeInputUnitSchema(1, RuntimeInputConsumptionKind.OrderedTransition, Array.Empty<RuntimeInputFieldPath>()));
                RuntimeInputConsumptionValidation.Validate(codec, schema);
                Assert.That(schema.Units.Single().Fields, Is.Empty);
            }
        }

        private static void AssertPaths(RuntimeComponentPatchCodec codec, Type componentType, string[] paths)
        {
            Assert.That(codec.FieldSchema.ComponentRuntimeType, Is.EqualTo(componentType));
            Assert.That(codec.FieldSchema.LeafPaths.Select(path => string.Join("/", path)), Is.EqualTo(paths));
            Assert.That(codec.FieldSchema.RootFieldIds, Is.EqualTo(Enumerable.Range(0, (int)codec.FieldCount).Select(index => (uint)index)));
            for (var field = 0u; field < codec.FieldCount; field++)
            {
                Assert.That(codec.HasField(field), Is.True);
            }
            Assert.That(codec.HasField(codec.FieldCount), Is.False);
            Assert.That(codec.HasField(uint.MaxValue), Is.False);
        }
    }
}
