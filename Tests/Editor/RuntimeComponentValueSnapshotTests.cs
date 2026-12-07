using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using DingoGameObjectsCMS.Editor;
using DingoGameObjectsCMS.RuntimeObjects.Objects;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;
using DingoGameObjectsCMS.RuntimeObjects.Stores;
using DingoGameObjectsCMS.Stores;
using DingoGameObjectsCMS.Tests.Fixtures;
using NUnit.Framework;
using Unity.Entities;
using UnityEditor;
using UnityEditor.Compilation;
using UnityEngine;
using UnityEngine.Scripting;
using UnityEngine.Scripting.APIUpdating;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;
using ReflectionAssembly = System.Reflection.Assembly;

namespace DingoGameObjectsCMS.Tests.Editor
{
    [Serializable, Preserve]
    public struct RuntimeSnapshotNestedValue
    {
        public int Value;
        public List<int> Entries;
        [NonSerialized] public int RuntimeCache;
    }

    [Serializable, Preserve]
    [MovedFrom(true, sourceAssembly: "Assembly-CSharp-Editor")]
    public class RuntimeSnapshotFixture_GRC : GameRuntimeComponent
    {
        public int Count;
        public List<int> Numbers;
        public int[] Indices;
        public RuntimeSnapshotNestedValue Nested;
        public RuntimeSnapshotNestedValue[] Rows;
        public RuntimeObjectPatch Patch;
        [NonSerialized] public int RuntimeStamp;
        [NonSerialized] public Action Callback;
        [NonSerialized] public int LifecycleCalls;

        public override void AddForEntity(RuntimeStore store, EntityCommandBuffer ecb, GameRuntimeObject g, Entity e) => LifecycleCalls++;
        public override void RemoveFromEntity(RuntimeStore store, EntityCommandBuffer ecb, GameRuntimeObject g, Entity e) => LifecycleCalls++;
        public override void DestroyForRuntime(RuntimeStore store, EntityCommandBuffer ecb, GameRuntimeObject g, Entity e) => LifecycleCalls++;
    }

    [MovedFrom(true, sourceAssembly: "Assembly-CSharp-Editor")]
    public class RuntimeSnapshotDerivedFixture_GRC : RuntimeSnapshotFixture_GRC { }

    [Serializable, Preserve]
    public struct RuntimeSnapshotReadonlyValue
    {
        public readonly int Number;

        public RuntimeSnapshotReadonlyValue(int number) => Number = number;
    }

    [Serializable, Preserve]
    [MovedFrom(true, sourceAssembly: "Assembly-CSharp-Editor")]
    public class RuntimeSnapshotReadonlyFixture_GRC : GameRuntimeComponent
    {
        public RuntimeSnapshotReadonlyValue Value;
    }

    public class RuntimeComponentValueSnapshotTests
    {
        private const uint COMPONENT_TYPE_ID = 9911;
        private const uint READONLY_COMPONENT_TYPE_ID = 9912;
        private static (string Source, BuildTarget Target, CodeOptimization Optimization, byte[] AssemblyImage) _compiledSnapshotCodecs;
        private Type _registryType;
        private string _emitted;
        private readonly RuntimeGeneratedCodecCompilation _compilation = new();

        [UnityOneTimeSetUp]
        public IEnumerator CompileGeneratedCodecs()
        {
            if (_registryType != null)
                yield break;
            var descriptors = new[]
            {
                RuntimePatchSchemaDiscovery.DescribeComponent(typeof(RuntimeSnapshotFixture_GRC), checked((int)COMPONENT_TYPE_ID)),
                RuntimePatchSchemaDiscovery.DescribeComponent(typeof(RuntimeSnapshotReadonlyFixture_GRC), checked((int)READONLY_COMPONENT_TYPE_ID), allowReadonlyValueFields: true),
                RuntimePatchSchemaDiscovery.DescribeComponent(typeof(RuntimeCanonicalRemapFixture_GRC), 9913),
            };
            var manifest = RuntimePatchSchemaReconciler.Reconcile(descriptors.Select(value => value.Schema).ToArray(), "owned-component-value-tests", 1, allowReadonlyValueFields: true);
            RuntimePatchSchemaGenerationCore.BindReconciledSchema(descriptors, manifest);
            _emitted = RuntimePatchCodeEmitter.Generate(manifest, descriptors, new RuntimePatchCodeEmissionProfile("DingoGameObjectsCMS.Tests.Editor.GeneratedValues", "SnapshotTestCodecs"));
            const string registryTypeName = "DingoGameObjectsCMS.Tests.Editor.GeneratedValues.SnapshotTestCodecs";
            var target = EditorUserBuildSettings.activeBuildTarget;
            var optimization = CompilationPipeline.codeOptimization;
            var cached = _compiledSnapshotCodecs;
            if (cached.AssemblyImage != null && cached.Target == target && cached.Optimization == optimization && string.Equals(cached.Source, _emitted, StringComparison.Ordinal))
            {
                // Each fixture loads its own assembly and creates its own codec registries.
                _registryType = ReflectionAssembly.Load(cached.AssemblyImage).GetType(registryTypeName, throwOnError: true);
                yield break;
            }

            yield return _compilation.Compile(_emitted, typeof(RuntimeSnapshotFixture_GRC), registryTypeName, nameof(RuntimeComponentValueSnapshotTests));
            _registryType = _compilation.RegistryType;
            _compiledSnapshotCodecs = (_emitted, target, optimization, _compilation.AssemblyImage);
        }

        [OneTimeTearDown]
        public void ReleaseCompilerFiles() => _compilation.ReleaseCompilerFiles();

        [Test]
        public void GeneratedInstallUsesDirectAssignmentsAndDoesNotOverwriteExcludedNestedFields()
        {
            Assert.That(_emitted, Does.Contain("target.@Numbers = prepared.@Numbers;"));
            Assert.That(_emitted, Does.Contain("target.@Nested.@Value = prepared.@Nested.@Value;"));
            Assert.That(_emitted, Does.Not.Contain("target.@Nested = prepared.@Nested;"));
            Assert.That(_emitted, Does.Not.Contain("target.@RuntimeStamp"));
            Assert.That(_emitted, Does.Not.Contain("target.@Callback"));
            Assert.That(_emitted, Does.Not.Contain("target.@Nested.@RuntimeCache"));
        }

        [Test]
        public void CaptureOwnsSchemaValuesAndIgnoresLaterSourceMutations()
        {
            var registry = CreateRegistry();
            var source = CreateValue();
            var snapshot = new RuntimeComponentValueSnapshot(registry, source);
            MutateValue(source);

            Assert.That(snapshot.SchemaHash, Is.EqualTo(registry.SchemaHash));
            Assert.That(snapshot.ComponentTypeId, Is.EqualTo(COMPONENT_TYPE_ID));
            Assert.That(snapshot.ComponentRuntimeType, Is.EqualTo(typeof(RuntimeSnapshotFixture_GRC)));
            var copy = snapshot.Copy<RuntimeSnapshotFixture_GRC>();
            AssertOriginalValues(copy);
            Assert.That(copy.RuntimeStamp, Is.Zero);
            Assert.That(copy.Callback, Is.Null);
            Assert.That(copy.Nested.RuntimeCache, Is.Zero);
        }

        [Test]
        public void EachMaterializationOwnsItsListsArraysNestedListsAndPatchPayloads()
        {
            var snapshot = new RuntimeComponentValueSnapshot(CreateRegistry(), CreateValue());
            var first = snapshot.Copy<RuntimeSnapshotFixture_GRC>();
            var second = (RuntimeSnapshotFixture_GRC)snapshot.Copy();
            Assert.That(first, Is.Not.SameAs(second));
            Assert.That(first.Numbers, Is.Not.SameAs(second.Numbers));
            Assert.That(first.Indices, Is.Not.SameAs(second.Indices));
            Assert.That(first.Nested.Entries, Is.Not.SameAs(second.Nested.Entries));
            Assert.That(first.Patch.Components[0].Payload, Is.Not.SameAs(second.Patch.Components[0].Payload));
            Assert.That(first.Patch.Components[1].Fields[0].Payload, Is.Not.SameAs(second.Patch.Components[1].Fields[0].Payload));
            MutateValue(first);

            AssertOriginalValues(second);
            AssertOriginalValues(snapshot.Copy<RuntimeSnapshotFixture_GRC>());
        }

        [Test]
        public void PrepareLeavesTargetUntouchedAndApplyPreservesIdentityRuntimeFieldsAndCallbacks()
        {
            var registry = CreateRegistry();
            var source = CreateValue();
            var snapshot = new RuntimeComponentValueSnapshot(registry, source);
            var target = CreateValue();
            MutateValue(target);
            var callbackCalls = 0;
            Action callback = () => callbackCalls++;
            target.Callback = callback;
            target.RuntimeStamp = 101;
            target.Nested.RuntimeCache = 103;
            target.LifecycleCalls = 107;
            var reference = target;
            using var prepared = snapshot.PrepareRestore(registry, target);
            Assert.That(prepared.State, Is.EqualTo(RuntimePreparedComponentValueState.Ready));
            Assert.That(target.Count, Is.EqualTo(-1));
            MutateValue(source);
            MutateValue(snapshot.Copy<RuntimeSnapshotFixture_GRC>());
            prepared.Apply();

            Assert.That(target, Is.SameAs(reference));
            AssertOriginalValues(target);
            Assert.That(target.RuntimeStamp, Is.EqualTo(101));
            Assert.That(target.Nested.RuntimeCache, Is.EqualTo(103));
            Assert.That(target.LifecycleCalls, Is.EqualTo(107));
            Assert.That(target.Callback, Is.SameAs(callback));
            Assert.That(callbackCalls, Is.Zero);
            Assert.That(prepared.State, Is.EqualTo(RuntimePreparedComponentValueState.Applied));
            MutateValue(target);
            AssertOriginalValues(snapshot.Copy<RuntimeSnapshotFixture_GRC>());
        }

        [TestCase(false)]
        [TestCase(true)]
        public void InstallPreservesCanonicalValuesIncludingNullAndEmptyCollections(bool useNull)
        {
            var registry = CreateRegistry();
            var source = CreateValue();
            source.Numbers = useNull ? null : new List<int>();
            source.Indices = useNull ? null : Array.Empty<int>();
            source.Nested.Entries = useNull ? null : new List<int>();
            source.Patch = useNull ? null : new RuntimeObjectPatch("empty");
            var codec = registry.Get(typeof(RuntimeSnapshotFixture_GRC));
            var before = codec.EncodeCanonical(source, RuntimeTemplatePatchCodecContext.Instance);
            var target = CreateValue();
            var snapshot = new RuntimeComponentValueSnapshot(registry, source);
            using var prepared = snapshot.PrepareRestore(registry, target);
            prepared.Apply();

            Assert.That(codec.EncodeCanonical(target, RuntimeTemplatePatchCodecContext.Instance), Is.EqualTo(before));
            Assert.That(target.Numbers == null, Is.EqualTo(useNull));
            Assert.That(target.Indices == null, Is.EqualTo(useNull));
            Assert.That(target.Nested.Entries == null, Is.EqualTo(useNull));
            Assert.That(target.Patch == null, Is.EqualTo(useNull));
        }

        [Test]
        public void PreparedInstallsAreIndependentAndRemainBoundToTheirOriginalTargets()
        {
            var registry = CreateRegistry();
            var snapshot = new RuntimeComponentValueSnapshot(registry, CreateValue());
            var first = new RuntimeSnapshotFixture_GRC();
            var second = new RuntimeSnapshotFixture_GRC();
            using var firstPrepared = snapshot.PrepareRestore(registry, first);
            using var secondPrepared = snapshot.PrepareRestore(registry, second);
            firstPrepared.Apply();
            MutateValue(first);
            Assert.That(second.Count, Is.Zero);
            secondPrepared.Apply();

            AssertOriginalValues(second);
            AssertOriginalValues(snapshot.Copy<RuntimeSnapshotFixture_GRC>());
        }

        [Test]
        public void GeneratedCanonicalReaderRejectsHugeTruncatedCollectionBeforeCapacityAllocation()
        {
            var registry = CreateRegistry();
            var codec = registry.Get(typeof(RuntimeSnapshotFixture_GRC));
            var context = new RuntimePatchArrayTestContext();
            using var writer = new CanonicalPatchBinaryWriter();
            writer.WriteInt32(10); // Count precedes the Indices array in this fixture's generated canonical field order.
            writer.WriteInt32(RuntimePatchGeneratedValueCodec.MAX_COLLECTION_ELEMENTS);
            var error = Assert.Throws<FormatException>(() => codec.DecodeCanonical(writer.ToArray(), context));
            Assert.That(error.Message, Does.Contain("minimum element encoding"));
        }

        [Test]
        public void AppliedPreparedValueCannotBeAppliedAgainOrChangedByDispose()
        {
            var registry = CreateRegistry();
            var target = new RuntimeSnapshotFixture_GRC();
            var prepared = new RuntimeComponentValueSnapshot(registry, CreateValue()).PrepareRestore(registry, target);
            prepared.Apply();
            MutateValue(target);

            Assert.Throws<InvalidOperationException>(() => prepared.Apply());
            Assert.That(target.Count, Is.EqualTo(-1));
            prepared.Dispose();
            prepared.Dispose();
            Assert.That(prepared.State, Is.EqualTo(RuntimePreparedComponentValueState.Applied));
        }

        [Test]
        public void DisposeReleasesReadyPreparedValueWithoutChangingTarget()
        {
            var registry = CreateRegistry();
            var target = new RuntimeSnapshotFixture_GRC { Count = 61 };
            var prepared = new RuntimeComponentValueSnapshot(registry, CreateValue()).PrepareRestore(registry, target);
            prepared.Dispose();
            prepared.Dispose();

            Assert.That(prepared.State, Is.EqualTo(RuntimePreparedComponentValueState.Released));
            Assert.Throws<InvalidOperationException>(() => prepared.Apply());
            Assert.That(target.Count, Is.EqualTo(61));
            Assert.That(target.Numbers, Is.Null);
        }

        [Test]
        public void ForeignRegistryWithIdenticalSchemaAndCodecCannotPrepareCapturedValue()
        {
            var registry = CreateRegistry();
            var foreign = new RuntimePatchCodecRegistry(registry.SchemaHash);
            foreign.Register(registry.Get(typeof(RuntimeSnapshotFixture_GRC)));
            var snapshot = new RuntimeComponentValueSnapshot(registry, CreateValue());
            var target = new RuntimeSnapshotFixture_GRC { Count = 67 };

            Assert.Throws<InvalidOperationException>(() => snapshot.PrepareRestore(foreign, target));
            Assert.That(target.Count, Is.EqualTo(67));
        }

        [Test]
        public void NullUnknownAndWrongConcreteTypesAreRejectedBeforeTargetMutation()
        {
            var registry = CreateRegistry();
            var source = CreateValue();
            var snapshot = new RuntimeComponentValueSnapshot(registry, source);
            var codec = registry.Get(typeof(RuntimeSnapshotFixture_GRC));
            var target = new RuntimeSnapshotFixture_GRC { Count = 71 };
            var derived = new RuntimeSnapshotDerivedFixture_GRC { Count = 73 };

            Assert.Throws<ArgumentNullException>(() => new RuntimeComponentValueSnapshot(null, source));
            Assert.Throws<ArgumentNullException>(() => new RuntimeComponentValueSnapshot(registry, null));
            Assert.Throws<KeyNotFoundException>(() => new RuntimeComponentValueSnapshot(registry, derived));
            Assert.Throws<InvalidOperationException>(() => snapshot.Copy<GameRuntimeComponent>());
            Assert.Throws<ArgumentNullException>(() => snapshot.PrepareRestore(registry, null));
            Assert.Throws<InvalidOperationException>(() => snapshot.PrepareRestore(registry, derived));
            Assert.Throws<InvalidOperationException>(() => snapshot.PrepareRestore(registry, new RuntimeSnapshotReadonlyFixture_GRC()));
            Assert.Throws<InvalidOperationException>(() => codec.InstallPreparedSchemaValues(derived, source));
            Assert.Throws<InvalidOperationException>(() => codec.InstallPreparedSchemaValues(target, derived));
            Assert.Throws<InvalidOperationException>(() => codec.CloneOwnedSchemaValues(derived));
            Assert.Throws<InvalidOperationException>(() => codec.InstallPreparedSchemaValues(target, target));
            Assert.That(target.Count, Is.EqualTo(71));
            Assert.That(derived.Count, Is.EqualTo(73));
        }

        [Test]
        public void GeneratedReadonlySchemaIsNotAdvertisedAsPreparedRestoreCapable()
        {
            var registry = CreateRegistry();
            var codec = registry.Get(typeof(RuntimeSnapshotReadonlyFixture_GRC));
            var source = new RuntimeSnapshotReadonlyFixture_GRC { Value = new RuntimeSnapshotReadonlyValue(79) };
            var target = new RuntimeSnapshotReadonlyFixture_GRC { Value = new RuntimeSnapshotReadonlyValue(83) };

            Assert.That(codec.SupportsPreparedSchemaRestore, Is.False);
            Assert.Throws<NotSupportedException>(() => new RuntimeComponentValueSnapshot(registry, source));
            Assert.Throws<NotSupportedException>(() => new RuntimePreparedComponentValue(codec, target, source));
            Assert.Throws<NotSupportedException>(() => codec.InstallPreparedSchemaValues(target, source));
            Assert.That(target.Value.Number, Is.EqualTo(83));
        }

        [Test]
        public void FailedCustomInstallIsConsumedBeforeCodecCallbackAndCannotBeRetried()
        {
            var registry = CreateRegistry();
            var codec = new RuntimeSnapshotFailingCodec(registry.Get(typeof(RuntimeSnapshotFixture_GRC)));
            var target = new RuntimeSnapshotFixture_GRC { Count = 89 };
            using var prepared = new RuntimePreparedComponentValue(codec, target, CreateValue());
            RuntimePreparedComponentValueState observed = RuntimePreparedComponentValueState.Ready;
            codec.BeforeFailure = () => observed = prepared.State;

            Assert.Throws<InvalidOperationException>(() => prepared.Apply());
            Assert.That(observed, Is.EqualTo(RuntimePreparedComponentValueState.Failed));
            Assert.That(prepared.State, Is.EqualTo(RuntimePreparedComponentValueState.Failed));
            Assert.Throws<InvalidOperationException>(() => prepared.Apply());
            prepared.Dispose();
            Assert.That(codec.InstallCalls, Is.EqualTo(1));
            Assert.That(prepared.State, Is.EqualTo(RuntimePreparedComponentValueState.Failed));
            Assert.That(target.Count, Is.EqualTo(89));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ValueOperationsOnAttachedComponentDoNotPublishOrConsumeExistingDirty(bool queuedDirty)
        {
            using var scope = new RuntimeSessionTestScope(preserveInstalledRuntimeTypes: true);
            var store = scope.Session.Stores.GetOrAddRuntimeStore("schema-values-tests");
            var runtimeObject = store.Create();
            var target = new RuntimeSnapshotFixture_GRC { Count = 97 };
            runtimeObject.AddOrReplaceById(COMPONENT_TYPE_ID, target);
            store.SetDirty(runtimeObject.InstanceId, COMPONENT_TYPE_ID);
            store.FlushToQuiescence();
            var lifecycleCalls = target.LifecycleCalls;
            if (queuedDirty)
                store.SetDirty(runtimeObject.InstanceId, COMPONENT_TYPE_ID);
            var storeRevision = store.StoreRevision;
            var publishVersion = store.DirtyPublishVersion;
            var entityRevision = runtimeObject.EntityFactoryMutationRevision;
            var componentDirty = runtimeObject.ComponentsChanges.ToArray();
            var structureDirty = runtimeObject.StructureChanges.ToArray();
            var callbacks = 0;
            store.StructureChanges += _ => callbacks++;
            store.ComponentStructureChanges += _ => callbacks++;
            store.ComponentChanges += _ => callbacks++;
            store.CommittedBatch += _ => callbacks++;
            store.DirtyPublishCompleted += _ => callbacks++;
            var registry = CreateRegistry();
            var snapshot = new RuntimeComponentValueSnapshot(registry, CreateValue());
            snapshot.Copy();
            using var prepared = snapshot.PrepareRestore(registry, target);
            Assert.That(target.Count, Is.EqualTo(97));
            prepared.Apply();

            Assert.That(store.TakeRO(runtimeObject.InstanceId), Is.SameAs(runtimeObject));
            Assert.That(runtimeObject.Components.Single(value => value.GetType() == typeof(RuntimeSnapshotFixture_GRC)), Is.SameAs(target));
            AssertOriginalValues(target);
            Assert.That(target.LifecycleCalls, Is.EqualTo(lifecycleCalls));
            Assert.That(store.StoreRevision, Is.EqualTo(storeRevision));
            Assert.That(store.DirtyPublishVersion, Is.EqualTo(publishVersion));
            Assert.That(runtimeObject.EntityFactoryMutationRevision, Is.EqualTo(entityRevision));
            Assert.That(runtimeObject.ComponentsChanges.ToArray(), Is.EqualTo(componentDirty));
            Assert.That(runtimeObject.StructureChanges.ToArray(), Is.EqualTo(structureDirty));
            Assert.That(callbacks, Is.Zero);
            Assert.That(store.FlushToQuiescence(), Is.EqualTo(queuedDirty ? 1 : 0));
            Assert.That(store.StoreRevision, Is.EqualTo(storeRevision + (queuedDirty ? 1UL : 0UL)));
            Assert.That(store.DirtyPublishVersion, Is.EqualTo(publishVersion + (queuedDirty ? 1UL : 0UL)));
            Assert.That(callbacks, Is.EqualTo(queuedDirty ? 3 : 0));
        }

        public RuntimePatchCodecRegistry GetGeneratedRegistry() => CreateRegistry();

        private RuntimePatchCodecRegistry CreateRegistry() => (RuntimePatchCodecRegistry)_registryType.GetMethod("CreateRegistry").Invoke(null, null);

        private static RuntimeSnapshotFixture_GRC CreateValue()
        {
            var patch = new RuntimeObjectPatch("nested-values");
            patch.Components.Add(new ComponentPatch(3, ComponentPatchKind.Add, new byte[] { 31 }));
            patch.Components.Add(new ComponentPatch(4, ComponentPatchKind.Fields));
            patch.Components[1].Fields.Add(new FieldPatch(5, FieldPatchKind.Set, new byte[] { 37 }));
            return new RuntimeSnapshotFixture_GRC
            {
                Count = 7,
                Numbers = new List<int> { 11, 13 },
                Indices = new[] { 17, 19 },
                Nested = new RuntimeSnapshotNestedValue { Value = 23, Entries = new List<int> { 29 }, RuntimeCache = 41 },
                Patch = patch,
                RuntimeStamp = 43,
                Callback = () => { },
            };
        }

        private static void MutateValue(RuntimeSnapshotFixture_GRC value)
        {
            value.Count = -1;
            value.Numbers[0] = -2;
            value.Indices[0] = -3;
            value.Nested.Value = -4;
            value.Nested.Entries[0] = -5;
            value.Patch.Components[0].Payload[0] = 199;
            value.Patch.Components[1].Fields[0].Payload[0] = 197;
        }

        private static void AssertOriginalValues(RuntimeSnapshotFixture_GRC value)
        {
            Assert.That(value.Count, Is.EqualTo(7));
            Assert.That(value.Numbers, Is.EqualTo(new[] { 11, 13 }));
            Assert.That(value.Indices, Is.EqualTo(new[] { 17, 19 }));
            Assert.That(value.Nested.Value, Is.EqualTo(23));
            Assert.That(value.Nested.Entries, Is.EqualTo(new[] { 29 }));
            Assert.That(value.Patch.SchemaHash, Is.EqualTo("nested-values"));
            Assert.That(value.Patch.Components[0].Payload, Is.EqualTo(new byte[] { 31 }));
            Assert.That(value.Patch.Components[1].Fields[0].Payload, Is.EqualTo(new byte[] { 37 }));
        }

    }

    // Fault injection exercises token ownership; all positive restores use the emitted codec above.
    public class RuntimeSnapshotFailingCodec : RuntimeComponentPatchCodec<RuntimeSnapshotFixture_GRC>
    {
        private readonly RuntimeComponentPatchCodec _generated;
        public int InstallCalls;
        public Action BeforeFailure;
        public override uint FieldCount => _generated.FieldCount;
        public override bool SupportsPreparedSchemaRestore => true;

        public RuntimeSnapshotFailingCodec(RuntimeComponentPatchCodec generated) : base(generated.ComponentTypeId) => _generated = generated;
        protected override RuntimeSnapshotFixture_GRC CloneTyped(RuntimeSnapshotFixture_GRC value) => (RuntimeSnapshotFixture_GRC)_generated.Clone(value);
        protected override void WriteCanonicalTyped(CanonicalPatchBinaryWriter writer, RuntimeSnapshotFixture_GRC value, RuntimePatchCodecContext context) => throw new NotSupportedException();
        protected override RuntimeSnapshotFixture_GRC ReadCanonicalTyped(CanonicalPatchBinaryReader reader, RuntimePatchCodecContext context) => throw new NotSupportedException();
        protected override void CollectFieldPatchesTyped(RuntimeSnapshotFixture_GRC baseline, RuntimeSnapshotFixture_GRC current, List<FieldPatch> fields, RuntimePatchCodecContext context) => throw new NotSupportedException();
        protected override void ApplyFieldPatchTyped(RuntimeSnapshotFixture_GRC target, FieldPatch fieldPatch, RuntimePatchCodecContext context) => throw new NotSupportedException();
        protected override void InstallPreparedSchemaValuesTyped(RuntimeSnapshotFixture_GRC target, RuntimeSnapshotFixture_GRC prepared)
        {
            InstallCalls++;
            BeforeFailure?.Invoke();
            throw new InvalidOperationException("Injected install failure.");
        }
    }
    // Shared technical fixture compiler; owns its temporary files until the installed compiler finishes.
    public class RuntimeGeneratedCodecCompilation
    {
        private string _tempRoot;
        private string _compileFailure;
        private Func<bool> _buildFinished;
        public Type RegistryType { get; private set; }
        internal byte[] AssemblyImage { get; private set; }

        // Use Unity's installed compiler without adding a Roslyn/Pipeline package dependency.
#pragma warning disable CS0618
        public IEnumerator Compile(string source, Type fixtureType, string registryTypeName, string owner)
        {
            if (RegistryType != null)
                yield break;
            if (_compileFailure != null)
                Assert.Fail(_compileFailure);
            _tempRoot = Path.Combine(Path.GetFullPath(Path.Combine(Application.dataPath, "..")), "Temp", owner, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempRoot);
            var name = registryTypeName.Substring(registryTypeName.LastIndexOf('.') + 1);
            var sourcePath = Path.Combine(_tempRoot, name + ".Generated.cs");
            var assemblyPath = Path.Combine(_tempRoot, name + ".dll");
            File.WriteAllText(sourcePath, source, new UTF8Encoding(false));
            var fixtureAssembly = CompilationPipeline.GetAssemblies(AssembliesType.Editor).Single(value => value.name == fixtureType.Assembly.GetName().Name);
            var builder = new AssemblyBuilder(assemblyPath, sourcePath)
            {
                flags = AssemblyBuilderFlags.EditorAssembly,
                referencesOptions = ReferencesOptions.UseEngineModules,
            };
            // Unity owns framework identities; add each remaining reference name once.
            var defaultReferences = new HashSet<string>(builder.defaultReferences.Select(value => Path.GetFileName(value)), StringComparer.OrdinalIgnoreCase);
            builder.additionalReferences = fixtureAssembly.allReferences.Concat(new[] { fixtureAssembly.outputPath }).Select(Path.GetFullPath).Where(value => !defaultReferences.Contains(Path.GetFileName(value))).GroupBy(value => Path.GetFileName(value), StringComparer.OrdinalIgnoreCase).Select(group => group.First()).ToArray();
            CompilerMessage[] messages = null;
            builder.buildFinished += (_, result) => messages = result;
            if (!builder.Build())
            {
                _compileFailure = "Unity did not admit the generated codec compilation.";
                Assert.Fail(_compileFailure);
            }
            _buildFinished = () => builder.status == AssemblyBuilderStatus.Finished;
            const int compileTimeoutSeconds = 600;
            var deadline = EditorApplication.timeSinceStartup + compileTimeoutSeconds;
            while (!_buildFinished())
            {
                if (EditorApplication.timeSinceStartup >= deadline)
                {
                    _compileFailure = $"Generated codec compilation exceeded {compileTimeoutSeconds} seconds. The pending compiler owns its files in {_tempRoot}";
                    Assert.Fail(_compileFailure);
                }
                yield return null;
            }
            if (messages == null)
            {
                _compileFailure = "The installed compiler completed without diagnostics.";
                Assert.Fail(_compileFailure);
            }
            var errors = messages.Where(value => value.type == CompilerMessageType.Error).ToArray();
            if (errors.Length != 0)
            {
                _compileFailure = string.Join(Environment.NewLine, errors.Select(value => value.message));
                Assert.Fail(_compileFailure);
            }
            Assert.That(File.Exists(assemblyPath), Is.True);
            AssemblyImage = File.ReadAllBytes(assemblyPath);
            RegistryType = ReflectionAssembly.Load(AssemblyImage).GetType(registryTypeName, throwOnError: true);
        }
#pragma warning restore CS0618

        public void ReleaseCompilerFiles()
        {
            if (_buildFinished != null && !_buildFinished())
            {
                TestContext.Progress.WriteLine("Retaining generated codec files while Unity compilation remains active: " + _tempRoot);
                return;
            }
            if (_tempRoot != null && Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, recursive: true);
        }
    }

}
