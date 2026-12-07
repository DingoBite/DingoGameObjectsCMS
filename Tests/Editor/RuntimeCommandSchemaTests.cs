using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Linq;
using System.Text;
using DingoGameObjectsCMS.Editor;
using DingoGameObjectsCMS.RuntimeObjects;
using DingoGameObjectsCMS.RuntimeObjects.Commands;
using DingoGameObjectsCMS.RuntimeObjects.Objects;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;
using DingoGameObjectsCMS.RuntimeObjects.Stores;
using NUnit.Framework;
using Unity.Collections;
using UnityEngine.Scripting;
using UnityEngine.Scripting.APIUpdating;
using UnityEngine.TestTools;

namespace DingoGameObjectsCMS.Tests.Editor
{
    [Serializable, Preserve]
    [MovedFrom(true, sourceAssembly: "Assembly-CSharp-Editor")]
    public class RuntimeCommandSchemaTestCommand : GameRuntimeComponent, ICommandLogic
    {
        public RuntimeInstance Target;
        public int Value;
        [NonSerialized] public Action Executor;

        public void Execute(GameRuntimeCommand command) => Executor?.Invoke();
    }

    [Serializable, Preserve]
    [MovedFrom(true, sourceAssembly: "Assembly-CSharp-Editor")]
    public class RuntimeCommandSchemaDerivedTestCommand : RuntimeCommandSchemaTestCommand { }

    [Serializable, Preserve]
    [MovedFrom(true, sourceAssembly: "Assembly-CSharp-Editor")]
    public class RuntimeCommandSchemaOtherTestCommand : GameRuntimeComponent, ICommandLogic
    {
        public int Value;

        public void Execute(GameRuntimeCommand command) { }
    }

    [Serializable, Preserve]
    [MovedFrom(true, sourceAssembly: "Assembly-CSharp-Editor")]
    public class RuntimeCommandSchemaFloatTestCommand : GameRuntimeComponent, ICommandLogic
    {
        public float Value;

        public void Execute(GameRuntimeCommand command) { }
    }

    [Serializable, Preserve]
    [MovedFrom(true, sourceAssembly: "Assembly-CSharp-Editor")]
    public class RuntimeCommandSchemaUnsupportedTestCommand : GameRuntimeComponent, ICommandLogic
    {
        public Action Unsupported;

        public void Execute(GameRuntimeCommand command) { }
    }

    [Serializable, Preserve]
    [MovedFrom(true, sourceAssembly: "Assembly-CSharp-Editor")]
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
    [MovedFrom(true, sourceAssembly: "Assembly-CSharp-Editor")]
    public class RuntimeCommandSchemaReadonlyResultCommand : GameRuntimeComponent, ICommandLogic
    {
        public RuntimeCommandSchemaReadonlyResult Result;
        public void Execute(GameRuntimeCommand command) { }
    }

    [Serializable, Preserve]
    [MovedFrom(true, sourceAssembly: "Assembly-CSharp-Editor")]
    public class RuntimeCommandSchemaReadonlyRowsCommand : GameRuntimeComponent, ICommandLogic
    {
        public RuntimeCommandSchemaReadonlyRows Result;
        public void Execute(GameRuntimeCommand command) { }
    }

    [Serializable, Preserve]
    [MovedFrom(true, sourceAssembly: "Assembly-CSharp-Editor")]
    public class RuntimeCommandSchemaReadonlyComponentCommand : GameRuntimeComponent, ICommandLogic
    {
        public readonly int Value;
        public void Execute(GameRuntimeCommand command) { }
    }

    [Serializable, Preserve]
    public readonly struct RuntimeCommandSchemaReverseConstructor
    {
        public readonly int Alpha;
        public readonly ulong Zeta;
        public RuntimeCommandSchemaReverseConstructor(ulong zeta, int alpha) { Zeta = zeta; Alpha = alpha; }
    }

    [Serializable, Preserve]
    public readonly struct RuntimeCommandSchemaWideConstructor
    {
        public readonly int A, B, C, D;
        public RuntimeCommandSchemaWideConstructor(int d, int c, int b, int a) { A = a; B = b; C = c; D = d; }
    }

    [Serializable, Preserve]
    public readonly struct RuntimeCommandSchemaNormalizingConstructor
    {
        public readonly int Value;
        public RuntimeCommandSchemaNormalizingConstructor(int value) { Value = Math.Abs(value); }
    }

    [Serializable, Preserve]
    public readonly struct RuntimeCommandSchemaThrowingConstructor
    {
        public readonly int Value;
        public RuntimeCommandSchemaThrowingConstructor(int value) { if (value < 0) throw new ArgumentOutOfRangeException(nameof(value)); Value = value; }
    }

    [Serializable, Preserve]
    public readonly struct RuntimeCommandSchemaSideEffectConstructor
    {
        public readonly int Value;
        public RuntimeCommandSchemaSideEffectConstructor(int value) { RuntimeCommandSchemaConstructorEffects.Calls++; Value = value; }
    }

    [Serializable, Preserve]
    public readonly struct RuntimeCommandSchemaPrivateConstructor
    {
        public readonly int Value;
        private RuntimeCommandSchemaPrivateConstructor(int value) { Value = value; }
    }

    public static class RuntimeCommandSchemaConstructorEffects
    {
        public static int Calls;
    }

    [Serializable, Preserve]
    public readonly struct RuntimeCommandSchemaStaticConstructor
    {
        public readonly int Value;
        static RuntimeCommandSchemaStaticConstructor() { RuntimeCommandSchemaConstructorEffects.Calls++; }
        public RuntimeCommandSchemaStaticConstructor(int value) { Value = value; }
    }

    [Serializable, Preserve]
    public readonly struct RuntimeCommandSchemaHiddenConstructor
    {
        public readonly int Value;
        [NonSerialized] public readonly int Hidden;
        public RuntimeCommandSchemaHiddenConstructor(int value) { Value = value; Hidden = 17; }
    }

    [Serializable, Preserve]
    public readonly struct RuntimeCommandSchemaByRefConstructor
    {
        public readonly int Value;
        public RuntimeCommandSchemaByRefConstructor(ref int value) { Value = value; }
    }

    [Serializable, Preserve]
    public readonly struct RuntimeCommandSchemaDuplicateConstructor
    {
        public readonly int First;
        public readonly int Second;
        public RuntimeCommandSchemaDuplicateConstructor(int first, int second) { First = first; First = first; Second = second; }
    }

    [Serializable, Preserve]
    public readonly struct RuntimeCommandSchemaSharedArgumentConstructor
    {
        public readonly int First;
        public readonly int Second;
        public RuntimeCommandSchemaSharedArgumentConstructor(int first, int second) { First = first; Second = first; }
    }

    [Serializable, Preserve]
    public readonly struct RuntimeCommandSchemaMissingCoverageConstructor
    {
        public readonly int First;
        public readonly int Second;
        public RuntimeCommandSchemaMissingCoverageConstructor(int first, int second) { First = first; Second = 0; }
    }

    [Serializable, Preserve]
    public readonly struct RuntimeCommandSchemaNoConstructor
    {
        public readonly int Value;
    }

    [Serializable, Preserve]
    public readonly struct RuntimeCommandSchemaObsoleteConstructor
    {
        public readonly int Value;
        [Obsolete("The generated fast path must not introduce this API usage.")]
        public RuntimeCommandSchemaObsoleteConstructor(int value) { Value = value; }
    }

    [Serializable, Preserve, StructLayout(LayoutKind.Explicit)]
    public readonly struct RuntimeCommandSchemaOverlappingConstructor
    {
        [FieldOffset(0)] public readonly int First;
        [FieldOffset(0)] public readonly int Second;
        public RuntimeCommandSchemaOverlappingConstructor(int first, int second) { Second = second; First = first; }
    }

    [Serializable, Preserve]
    public readonly struct RuntimeCommandSchemaFloatConstructor
    {
        public readonly float Value;
        public RuntimeCommandSchemaFloatConstructor(float value) { Value = value; }
    }

    [Serializable, Preserve]
    public struct RuntimeCommandSchemaVolatileValue
    {
        public volatile int Value;
    }

    [Serializable, Preserve]
    public readonly struct RuntimeCommandSchemaReferenceConstructor
    {
        public readonly RuntimeInstance Target;
        public RuntimeCommandSchemaReferenceConstructor(RuntimeInstance target) { Target = target; }
    }

    [Serializable, Preserve]
    [MovedFrom(true, sourceAssembly: "Assembly-CSharp-Editor")]
    public class RuntimeCommandSchemaReverseConstructorCommand : GameRuntimeComponent, ICommandLogic
    {
        public RuntimeCommandSchemaReverseConstructor Value;
        public void Execute(GameRuntimeCommand command) { }
    }

    [Serializable, Preserve]
    [MovedFrom(true, sourceAssembly: "Assembly-CSharp-Editor")]
    public class RuntimeCommandSchemaConstructorCasesCommand : GameRuntimeComponent, ICommandLogic
    {
        public RuntimeCommandSchemaReverseConstructor Reverse;
        public RuntimeCommandSchemaWideConstructor Wide;
        public RuntimeCommandSchemaNormalizingConstructor Normalizing;
        public RuntimeCommandSchemaThrowingConstructor Throwing;
        public RuntimeCommandSchemaSideEffectConstructor SideEffect;
        public RuntimeCommandSchemaPrivateConstructor Private;
        public RuntimeCommandSchemaStaticConstructor Static;
        public RuntimeCommandSchemaHiddenConstructor Hidden;
        public RuntimeCommandSchemaByRefConstructor ByRef;
        public RuntimeCommandSchemaDuplicateConstructor Duplicate;
        public RuntimeCommandSchemaSharedArgumentConstructor SharedArgument;
        public RuntimeCommandSchemaMissingCoverageConstructor Missing;
        public RuntimeCommandSchemaNoConstructor None;
        public RuntimeCommandSchemaObsoleteConstructor Obsolete;
        public RuntimeCommandSchemaOverlappingConstructor Overlapping;
        public RuntimeCommandSchemaFloatConstructor Float;
        public RuntimeCommandSchemaVolatileValue Volatile;
        public RuntimeCommandSchemaReferenceConstructor Reference;
        public RuntimeCommandSchemaReadonlyResult Nested;
        public RuntimeCommandSchemaReadonlyRows Rows;
        public void Execute(GameRuntimeCommand command) { }
    }

    [Serializable, Preserve]
    [MovedFrom(true, sourceAssembly: "Assembly-CSharp-Editor")]
    public class RuntimeCommandSchemaValidConstructorCasesCommand : GameRuntimeComponent, ICommandLogic
    {
        public RuntimeCommandSchemaReverseConstructor Reverse;
        public RuntimeCommandSchemaWideConstructor Wide;
        public RuntimeCommandSchemaFloatConstructor Float;
        public RuntimeCommandSchemaReferenceConstructor Reference;
        public RuntimeCommandSchemaReadonlyResult Nested;
        public RuntimeCommandSchemaReadonlyRows Rows;
        public void Execute(GameRuntimeCommand command) { }
    }

    // Closed concrete wrappers isolate each rejected value's generation diagnostic.
    [Serializable, Preserve]
    [MovedFrom(true, sourceAssembly: "Assembly-CSharp-Editor")]
    public class RuntimeCommandSchemaNormalizingCommand : GameRuntimeComponent, ICommandLogic { public RuntimeCommandSchemaNormalizingConstructor Value; public void Execute(GameRuntimeCommand command) { } }
    [Serializable, Preserve]
    [MovedFrom(true, sourceAssembly: "Assembly-CSharp-Editor")]
    public class RuntimeCommandSchemaThrowingCommand : GameRuntimeComponent, ICommandLogic { public RuntimeCommandSchemaThrowingConstructor Value; public void Execute(GameRuntimeCommand command) { } }
    [Serializable, Preserve]
    [MovedFrom(true, sourceAssembly: "Assembly-CSharp-Editor")]
    public class RuntimeCommandSchemaStaticCommand : GameRuntimeComponent, ICommandLogic { public RuntimeCommandSchemaStaticConstructor Value; public void Execute(GameRuntimeCommand command) { } }
    [Serializable, Preserve]
    [MovedFrom(true, sourceAssembly: "Assembly-CSharp-Editor")]
    public class RuntimeCommandSchemaHiddenCommand : GameRuntimeComponent, ICommandLogic { public RuntimeCommandSchemaHiddenConstructor Value; public void Execute(GameRuntimeCommand command) { } }
    [Serializable, Preserve]
    [MovedFrom(true, sourceAssembly: "Assembly-CSharp-Editor")]
    public class RuntimeCommandSchemaByRefCommand : GameRuntimeComponent, ICommandLogic { public RuntimeCommandSchemaByRefConstructor Value; public void Execute(GameRuntimeCommand command) { } }
    [Serializable, Preserve]
    [MovedFrom(true, sourceAssembly: "Assembly-CSharp-Editor")]
    public class RuntimeCommandSchemaDuplicateCommand : GameRuntimeComponent, ICommandLogic { public RuntimeCommandSchemaDuplicateConstructor Value; public void Execute(GameRuntimeCommand command) { } }
    [Serializable, Preserve]
    [MovedFrom(true, sourceAssembly: "Assembly-CSharp-Editor")]
    public class RuntimeCommandSchemaSharedArgumentCommand : GameRuntimeComponent, ICommandLogic { public RuntimeCommandSchemaSharedArgumentConstructor Value; public void Execute(GameRuntimeCommand command) { } }
    [Serializable, Preserve]
    [MovedFrom(true, sourceAssembly: "Assembly-CSharp-Editor")]
    public class RuntimeCommandSchemaMissingCoverageCommand : GameRuntimeComponent, ICommandLogic { public RuntimeCommandSchemaMissingCoverageConstructor Value; public void Execute(GameRuntimeCommand command) { } }
    [Serializable, Preserve]
    [MovedFrom(true, sourceAssembly: "Assembly-CSharp-Editor")]
    public class RuntimeCommandSchemaNoConstructorCommand : GameRuntimeComponent, ICommandLogic { public RuntimeCommandSchemaNoConstructor Value; public void Execute(GameRuntimeCommand command) { } }
    [Serializable, Preserve]
    [MovedFrom(true, sourceAssembly: "Assembly-CSharp-Editor")]
    public class RuntimeCommandSchemaObsoleteCommand : GameRuntimeComponent, ICommandLogic { public RuntimeCommandSchemaObsoleteConstructor Value; public void Execute(GameRuntimeCommand command) { } }
    [Serializable, Preserve]
    [MovedFrom(true, sourceAssembly: "Assembly-CSharp-Editor")]
    public class RuntimeCommandSchemaOverlappingCommand : GameRuntimeComponent, ICommandLogic { public RuntimeCommandSchemaOverlappingConstructor Value; public void Execute(GameRuntimeCommand command) { } }
    [Serializable, Preserve]
    [MovedFrom(true, sourceAssembly: "Assembly-CSharp-Editor")]
    public class RuntimeCommandSchemaSideEffectCommand : GameRuntimeComponent, ICommandLogic { public RuntimeCommandSchemaSideEffectConstructor Value; public void Execute(GameRuntimeCommand command) { } }
    [Serializable, Preserve]
    [MovedFrom(true, sourceAssembly: "Assembly-CSharp-Editor")]
    public class RuntimeCommandSchemaPrivateCommand : GameRuntimeComponent, ICommandLogic { public RuntimeCommandSchemaPrivateConstructor Value; public void Execute(GameRuntimeCommand command) { } }
    [Serializable, Preserve]
    [MovedFrom(true, sourceAssembly: "Assembly-CSharp-Editor")]
    public class RuntimeCommandSchemaInvalidArrayCommand : GameRuntimeComponent, ICommandLogic { public RuntimeCommandSchemaNoConstructor[] Values; public void Execute(GameRuntimeCommand command) { } }
    [Serializable, Preserve]
    [MovedFrom(true, sourceAssembly: "Assembly-CSharp-Editor")]
    public class RuntimeCommandSchemaInvalidListCommand : GameRuntimeComponent, ICommandLogic { public List<RuntimeCommandSchemaNormalizingConstructor> Values; public void Execute(GameRuntimeCommand command) { } }

    [Serializable, Preserve]
    public readonly struct RuntimeCommandSchemaOwnedConstructorValue
    {
        public readonly RuntimeInstance Alpha;
        public readonly double Double;
        public readonly float Number;
        public readonly float[] Samples;
        public readonly string Text;
        public readonly RuntimeInstance Zeta;
        public RuntimeCommandSchemaOwnedConstructorValue(RuntimeInstance zeta, string text, float[] samples, float number, double doubleValue, RuntimeInstance alpha)
        {
            Zeta = zeta; Text = text; Samples = samples; Number = number; Double = doubleValue; Alpha = alpha;
        }
    }

    [Serializable, Preserve]
    [MovedFrom(true, sourceAssembly: "Assembly-CSharp-Editor")]
    public class RuntimeCommandSchemaOwnedConstructorCommand : GameRuntimeComponent, ICommandLogic
    {
        public RuntimeCommandSchemaOwnedConstructorValue Value;
        [NonSerialized] public Action Executor;
        public void Execute(GameRuntimeCommand command) => Executor?.Invoke();
    }

    // Simulates a reflection provider which cannot expose a body without executing or generating IL.
    public class RuntimeCommandSchemaUnavailableConstructor : ConstructorInfo
    {
        private readonly ConstructorInfo _source;
        private readonly bool _throws;
        public RuntimeCommandSchemaUnavailableConstructor(ConstructorInfo source, bool throws) { _source = source; _throws = throws; }
        public override MethodAttributes Attributes => _source.Attributes;
        public override Type DeclaringType => _source.DeclaringType;
        public override string Name => _source.Name;
        public override Type ReflectedType => _source.ReflectedType;
        public override RuntimeMethodHandle MethodHandle => _source.MethodHandle;
        public override Module Module => _source.Module;
        public override int MetadataToken => _source.MetadataToken;
        public override bool ContainsGenericParameters => _source.ContainsGenericParameters;
        public override CallingConventions CallingConvention => _source.CallingConvention;
        public override MethodImplAttributes GetMethodImplementationFlags() => _source.GetMethodImplementationFlags();
        public override ParameterInfo[] GetParameters() => _source.GetParameters();
        public override object[] GetCustomAttributes(bool inherit) => _source.GetCustomAttributes(inherit);
        public override object[] GetCustomAttributes(Type attributeType, bool inherit) => _source.GetCustomAttributes(attributeType, inherit);
        public override bool IsDefined(Type attributeType, bool inherit) => _source.IsDefined(attributeType, inherit);
        public override object Invoke(BindingFlags invokeAttr, Binder binder, object[] parameters, CultureInfo culture) => _source.Invoke(invokeAttr, binder, parameters, culture);
        public override object Invoke(object obj, BindingFlags invokeAttr, Binder binder, object[] parameters, CultureInfo culture) => _source.Invoke(obj, invokeAttr, binder, parameters, culture);
        public override MethodBody GetMethodBody()
        {
            if (_throws)
                throw new NotSupportedException("Deliberately unavailable method body.");
            return null;
        }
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
            Assert.That(source, Does.Not.Contain("private static readonly FieldInfo BOXED_FIELD_"));
            Assert.That(source, Does.Not.Contain(".SetValue(boxed"));
            Assert.That(source, Does.Contain("new global::DingoGameObjectsCMS.Tests.Editor.RuntimeCommandSchemaReadonlyLeaf("));
            Assert.That(source, Does.Contain("new global::DingoGameObjectsCMS.Tests.Editor.RuntimeCommandSchemaReadonlyResult("));
            Assert.That(source, Does.Contain("result = value;"));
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
            Assert.That(source, Does.Not.Contain("BOXED_FIELD_"));
            Assert.That(source, Does.Not.Contain(".GetField(nameof(global::DingoGameObjectsCMS.Tests.Editor.RuntimeCommandSchemaReadonlyLeaf.@Sequence))"));
            Assert.That(source, Does.Contain("new global::DingoGameObjectsCMS.Tests.Editor.RuntimeCommandSchemaReadonlyRows("));
            Assert.That(source, Does.Not.Contain(".SetValue(boxed"));
            Assert.That(source, Does.Not.Match(@"value\.@Rows\s*=(?!=)"));
            Assert.That(source, Does.Not.Match(@"result\.@Rows\s*=(?!=)"));
            Assert.That(source, Does.Not.Contain("SupportsPreparedSchemaRestore"));
            Assert.That(source, Does.Not.Contain("InstallPreparedSchemaValuesTyped"));
        }

        [Test]
        public void ProvenReadonlyConstructorMapsArgumentsWithoutChangingCanonicalReadOrder()
        {
            var descriptor = ConstructorDescriptor(typeof(RuntimeCommandSchemaReverseConstructor));
            Assert.That(RuntimePatchReadonlyStructConstruction.TryGetConstructor(descriptor, out var members), Is.True);
            CollectionAssert.AreEqual(new[] { 1, 0 }, members);
            using var writer = new CanonicalPatchBinaryWriter();
            writer.WriteInt32(-17);
            writer.WriteUInt64(ulong.MaxValue);
            var reader = new CanonicalPatchBinaryReader(writer.ToArray());
            var values = new object[] { reader.ReadInt32(), reader.ReadUInt64() };
            var arguments = members.Select(index => values[index]).ToArray();
            var constructor = typeof(RuntimeCommandSchemaReverseConstructor).GetConstructors().Single();
            var value = (RuntimeCommandSchemaReverseConstructor)constructor.Invoke(arguments);
            Assert.That(value.Alpha, Is.EqualTo(-17));
            Assert.That(value.Zeta, Is.EqualTo(ulong.MaxValue));
            reader.RequireEnd();
            var source = RuntimeCommandSchemaGenerator.Generate(Profile(new RuntimeCommandSchemaDeclaration(7, typeof(RuntimeCommandSchemaReverseConstructorCommand))));
            Assert.That(source, Does.Contain("member0 = reader.ReadInt32();"));
            Assert.That(source, Does.Contain("member1 = reader.ReadUInt64();"));
            Assert.That(source, Does.Contain("value = new global::DingoGameObjectsCMS.Tests.Editor.RuntimeCommandSchemaReverseConstructor(member1, member0);"));
            Assert.That(source, Does.Not.Contain(".SetValue(boxed"));
            Assert.That(source, Does.Not.Contain("BOXED_FIELD_"));
        }

        [Test]
        public void ProvenReadonlyConstructorSupportsShortArgumentOpcodesAndNestedIdentityCopies()
        {
            Assert.That(RuntimePatchReadonlyStructConstruction.TryGetConstructor(ConstructorDescriptor(typeof(RuntimeCommandSchemaWideConstructor)), out var members), Is.True);
            CollectionAssert.AreEqual(new[] { 3, 2, 1, 0 }, members);
            Assert.That(RuntimePatchReadonlyStructConstruction.CanCopyIdentity(ConstructorDescriptor(typeof(RuntimeCommandSchemaReadonlyResult))), Is.True);
            Assert.That(RuntimePatchReadonlyStructConstruction.CanCopyIdentity(ConstructorDescriptor(typeof(RuntimeCommandSchemaReverseConstructor))), Is.True);
        }

        [TestCase(typeof(RuntimeCommandSchemaNormalizingConstructor))]
        [TestCase(typeof(RuntimeCommandSchemaThrowingConstructor))]
        [TestCase(typeof(RuntimeCommandSchemaSideEffectConstructor))]
        [TestCase(typeof(RuntimeCommandSchemaPrivateConstructor))]
        [TestCase(typeof(RuntimeCommandSchemaStaticConstructor))]
        [TestCase(typeof(RuntimeCommandSchemaHiddenConstructor))]
        [TestCase(typeof(RuntimeCommandSchemaByRefConstructor))]
        [TestCase(typeof(RuntimeCommandSchemaDuplicateConstructor))]
        [TestCase(typeof(RuntimeCommandSchemaSharedArgumentConstructor))]
        [TestCase(typeof(RuntimeCommandSchemaMissingCoverageConstructor))]
        [TestCase(typeof(RuntimeCommandSchemaNoConstructor))]
        [TestCase(typeof(RuntimeCommandSchemaObsoleteConstructor))]
        [TestCase(typeof(RuntimeCommandSchemaOverlappingConstructor))]
        public void UnprovenReadonlyConstructorsAreNotAdmittedByTheAnalyzer(Type type)
        {
            var calls = RuntimeCommandSchemaConstructorEffects.Calls;
            Assert.That(RuntimePatchReadonlyStructConstruction.TryGetConstructor(ConstructorDescriptor(type), out var members), Is.False);
            Assert.That(members, Is.Null);
            Assert.That(RuntimeCommandSchemaConstructorEffects.Calls, Is.EqualTo(calls), "Inspecting a type must not run its static constructor.");
        }

        [TestCase(false)]
        [TestCase(true)]
        public void UnavailableConstructorBodiesCannotProvideConstructionProof(bool throws)
        {
            var descriptor = ConstructorDescriptor(typeof(RuntimeCommandSchemaReverseConstructor));
            var constructor = new RuntimeCommandSchemaUnavailableConstructor(typeof(RuntimeCommandSchemaReverseConstructor).GetConstructors().Single(), throws);
            Assert.That(RuntimePatchReadonlyStructConstruction.TryAnalyzeConstructor(descriptor, constructor, out var members), Is.False);
            Assert.That(members, Is.Null);
        }

        [TestCase(typeof(RuntimeCommandSchemaHiddenConstructor))]
        [TestCase(typeof(RuntimeCommandSchemaStaticConstructor))]
        [TestCase(typeof(RuntimeCommandSchemaOverlappingConstructor))]
        [TestCase(typeof(RuntimeCommandSchemaFloatConstructor))]
        [TestCase(typeof(RuntimeCommandSchemaVolatileValue))]
        [TestCase(typeof(RuntimeCommandSchemaReferenceConstructor))]
        [TestCase(typeof(RuntimeCommandSchemaReadonlyRows))]
        [TestCase(typeof(RuntimeCommandSchemaNoConstructor))]
        [TestCase(typeof(RuntimeCommandSchemaNormalizingConstructor))]
        [TestCase(typeof(RuntimeCommandSchemaPrivateConstructor))]
        public void IdentityCopiesRejectHiddenStateCanonicalizationAndOwnedReferenceLeaves(Type type)
        {
            Assert.That(RuntimePatchReadonlyStructConstruction.CanCopyIdentity(ConstructorDescriptor(type)), Is.False);
        }

        [Test]
        public void GeneratedReadonlyConstructionUsesOnlyProvenConstructorsAndRetainsCanonicalRemapOperations()
        {
            var source = RuntimeCommandSchemaGenerator.Generate(Profile(new RuntimeCommandSchemaDeclaration(7, typeof(RuntimeCommandSchemaValidConstructorCasesCommand))));
            Assert.That(source, Does.Not.Contain("BOXED_FIELD_"));
            Assert.That(source, Does.Not.Contain(".SetValue(boxed"));
            Assert.That(source, Does.Contain("RuntimeCanonicalValueNormalization.Single("));
            Assert.That(source, Does.Contain("originalContext.RemapRuntimeInstance("));
            Assert.That(source, Does.Contain("new global::DingoGameObjectsCMS.Tests.Editor.RuntimeCommandSchemaFloatConstructor("));
            Assert.That(source, Does.Contain("new global::DingoGameObjectsCMS.Tests.Editor.RuntimeCommandSchemaReferenceConstructor("));
            Assert.That(source, Does.Contain("new global::DingoGameObjectsCMS.Tests.Editor.RuntimeCommandSchemaReadonlyRows("));
            Assert.That(source, Does.Not.Contain("GetMethodBody"), "IL proof belongs to generation, never to Player code.");
        }

        [TestCase(typeof(RuntimeCommandSchemaNormalizingCommand), typeof(RuntimeCommandSchemaNormalizingConstructor))]
        [TestCase(typeof(RuntimeCommandSchemaThrowingCommand), typeof(RuntimeCommandSchemaThrowingConstructor))]
        [TestCase(typeof(RuntimeCommandSchemaStaticCommand), typeof(RuntimeCommandSchemaStaticConstructor))]
        [TestCase(typeof(RuntimeCommandSchemaHiddenCommand), typeof(RuntimeCommandSchemaHiddenConstructor))]
        [TestCase(typeof(RuntimeCommandSchemaByRefCommand), typeof(RuntimeCommandSchemaByRefConstructor))]
        [TestCase(typeof(RuntimeCommandSchemaDuplicateCommand), typeof(RuntimeCommandSchemaDuplicateConstructor))]
        [TestCase(typeof(RuntimeCommandSchemaSharedArgumentCommand), typeof(RuntimeCommandSchemaSharedArgumentConstructor))]
        [TestCase(typeof(RuntimeCommandSchemaMissingCoverageCommand), typeof(RuntimeCommandSchemaMissingCoverageConstructor))]
        [TestCase(typeof(RuntimeCommandSchemaNoConstructorCommand), typeof(RuntimeCommandSchemaNoConstructor))]
        [TestCase(typeof(RuntimeCommandSchemaObsoleteCommand), typeof(RuntimeCommandSchemaObsoleteConstructor))]
        [TestCase(typeof(RuntimeCommandSchemaOverlappingCommand), typeof(RuntimeCommandSchemaOverlappingConstructor))]
        [TestCase(typeof(RuntimeCommandSchemaSideEffectCommand), typeof(RuntimeCommandSchemaSideEffectConstructor))]
        [TestCase(typeof(RuntimeCommandSchemaPrivateCommand), typeof(RuntimeCommandSchemaPrivateConstructor))]
        [TestCase(typeof(RuntimeCommandSchemaInvalidArrayCommand), typeof(RuntimeCommandSchemaNoConstructor))]
        [TestCase(typeof(RuntimeCommandSchemaInvalidListCommand), typeof(RuntimeCommandSchemaNormalizingConstructor))]
        public void GenerationRejectsEveryUnprovenReadonlyValueBeforeWritingOutput(Type commandType, Type rejectedType)
        {
            var calls = RuntimeCommandSchemaConstructorEffects.Calls;
            var error = Assert.Throws<InvalidOperationException>(() => RuntimeCommandSchemaGenerator.GenerateAndWrite(Profile(new RuntimeCommandSchemaDeclaration(7, commandType))));
            Assert.That(error.Message, Does.Contain(rejectedType.FullName));
            Assert.That(error.Message, Does.Contain("public constructor"));
            Assert.That(File.Exists(_output), Is.False);
            Assert.That(RuntimeCommandSchemaConstructorEffects.Calls, Is.EqualTo(calls), "Generation must not execute rejected constructors or type initializers.");
        }

        [Test]
        public void ReadonlyAdmissionFailureLeavesAllEarlierGeneratedProfilesUnchanged()
        {
            var first = Profile(new RuntimeCommandSchemaDeclaration(7, typeof(RuntimeCommandSchemaOtherTestCommand)));
            RuntimeCommandSchemaGenerator.GenerateAndWrite(first);
            var before = File.ReadAllBytes(_output);
            var changed = Profile(new RuntimeCommandSchemaDeclaration(7, typeof(RuntimeCommandSchemaOtherTestCommand), 2));
            var rejectedPath = Path.Combine(_tempRoot, "RejectedReadonly.Generated.cs");
            var rejected = new RuntimeCommandSchemaGenerationProfile(rejectedPath, "CommandSchemaFixtures", "RejectedReadonly", new RuntimeCommandSchemaDeclaration(17, typeof(RuntimeCommandSchemaNoConstructorCommand)));
            Assert.Throws<InvalidOperationException>(() => RuntimeCommandSchemaGenerator.GenerateAndWrite(changed, rejected));
            Assert.That(File.ReadAllBytes(_output), Is.EqualTo(before));
            Assert.That(File.Exists(rejectedPath), Is.False);
        }

        private RuntimePatchGeneratedTypeDescriptor ConstructorDescriptor(Type type)
        {
            var component = RuntimePatchSchemaDiscovery.DescribeComponent(typeof(RuntimeCommandSchemaConstructorCasesCommand), 7, allowReadonlyValueFields: true);
            return component.Fields.Single(field => field.Field.FieldType == type).ValueType;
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

    public class RuntimeCommandSchemaConstructionBehaviorTests
    {
        private readonly RuntimeGeneratedCodecCompilation _compilation = new();
        private RuntimeComponentPatchCodec _codec;

        [UnityOneTimeSetUp]
        public IEnumerator CompileReadonlyCommandCodec()
        {
            if (_codec != null)
                yield break;
            var profile = new RuntimeCommandSchemaGenerationProfile(Path.Combine(Path.GetTempPath(), "ReadonlyCommandCodecs.Generated.cs"), "DingoGameObjectsCMS.Tests.Editor.GeneratedReadonlyCommands", "ReadonlyCommandCodecs", new RuntimeCommandSchemaDeclaration(17, typeof(RuntimeCommandSchemaOwnedConstructorCommand)));
            var source = RuntimeCommandSchemaGenerator.Generate(profile);
            Assert.That(source, Does.Not.Contain("BOXED_FIELD_"));
            Assert.That(source, Does.Not.Contain(".SetValue(boxed"));
            yield return _compilation.Compile(source, typeof(RuntimeCommandSchemaOwnedConstructorCommand), "DingoGameObjectsCMS.Tests.Editor.GeneratedReadonlyCommands.ReadonlyCommandCodecs", nameof(RuntimeCommandSchemaConstructionBehaviorTests));
            var codecType = _compilation.RegistryType.Assembly.GetTypes().Single(type => typeof(RuntimeComponentPatchCodec).IsAssignableFrom(type) && !type.IsAbstract);
            _codec = (RuntimeComponentPatchCodec)Activator.CreateInstance(codecType);
        }

        [OneTimeTearDown]
        public void ReleaseCompilerFiles() => _compilation.ReleaseCompilerFiles();

        [Test]
        public void CompiledReadMapsReversedConstructorArgumentsAndCanonicalValuesExactly()
        {
            var source = Value();
            var bytes = _codec.EncodeCanonical(source, Context(1));
            var read = (RuntimeCommandSchemaOwnedConstructorCommand)_codec.DecodeCanonical(bytes, Context(9));
            AssertCanonical(read.Value);
            Assert.That(read.Value.Text, Is.EqualTo(source.Value.Text));
            Assert.That(read.Value.Alpha.Id, Is.EqualTo(11));
            Assert.That(read.Value.Zeta.Id, Is.EqualTo(29));
            Assert.That(read.Value.Alpha.Epoch, Is.EqualTo(9));
            Assert.That(read.Value.Zeta.Epoch, Is.EqualTo(9));
            Assert.That(read.Value.Samples, Is.Not.SameAs(source.Value.Samples));
            Assert.That(read.Executor, Is.Null);
            Assert.That(_codec.EncodeCanonical(read, Context(9)), Is.EqualTo(bytes));
        }

        [Test]
        public void CompiledCloneKeepsRawFloatBitsAndOwnsMutableCollectionsWithoutExecutingBindings()
        {
            var source = Value();
            var calls = 0;
            source.Executor = () => calls++;
            var clone = (RuntimeCommandSchemaOwnedConstructorCommand)_codec.Clone(source);
            Assert.That(clone, Is.Not.SameAs(source));
            Assert.That(clone.Value.Samples, Is.Not.SameAs(source.Value.Samples));
            Assert.That(BitConverter.SingleToInt32Bits(clone.Value.Number), Is.EqualTo(unchecked((int)0xffc00031)));
            Assert.That(BitConverter.DoubleToInt64Bits(clone.Value.Double), Is.EqualTo(long.MinValue));
            Assert.That(clone.Value.Samples.Select(BitConverter.SingleToInt32Bits), Is.EqualTo(source.Value.Samples.Select(BitConverter.SingleToInt32Bits)));
            Assert.That(clone.Value.Text, Is.EqualTo(source.Value.Text));
            Assert.That(clone.Value.Alpha, Is.EqualTo(source.Value.Alpha));
            Assert.That(clone.Value.Zeta, Is.EqualTo(source.Value.Zeta));
            source.Value.Samples[0] = 99;
            Assert.That(BitConverter.SingleToInt32Bits(clone.Value.Samples[0]), Is.EqualTo(int.MinValue));
            clone.Value.Samples[1] = 37;
            Assert.That(BitConverter.SingleToInt32Bits(source.Value.Samples[1]), Is.EqualTo(unchecked((int)0xffc00017)));
            Assert.That(clone.Executor, Is.Null);
            Assert.That(calls, Is.Zero);
        }

        [Test]
        public void CompiledOwnedRemapKeepsOwnedArrayAndMatchesCanonicalRoundTrip()
        {
            var source = Value();
            var trace = new List<string>();
            var original = Context(1, true, trace);
            var target = Context(9, true, trace);
            var expected = _codec.DecodeCanonical(_codec.EncodeCanonical(source, original), target);
            trace.Clear();
            var owned = (RuntimeCommandSchemaOwnedConstructorCommand)_codec.Clone(source);
            var samples = owned.Value.Samples;
            var actual = (RuntimeCommandSchemaOwnedConstructorCommand)_codec.RemapCanonicalOwnedValues(owned, original, target);
            Assert.That(actual, Is.SameAs(owned));
            Assert.That(actual.Value.Samples, Is.SameAs(samples));
            Assert.That(trace, Is.EqualTo(new[] { "write:11", "read:11", "write:29", "read:29" }));
            AssertCanonical(actual.Value);
            Assert.That(actual.Value.Alpha.Epoch, Is.EqualTo(9));
            Assert.That(actual.Value.Zeta.Epoch, Is.EqualTo(9));
            Assert.That(_codec.EncodeCanonical(actual, target), Is.EqualTo(_codec.EncodeCanonical(expected, target)));
            Assert.That(BitConverter.SingleToInt32Bits(source.Value.Number), Is.EqualTo(unchecked((int)0xffc00031)));
            Assert.That(BitConverter.SingleToInt32Bits(source.Value.Samples[0]), Is.EqualTo(int.MinValue));
            Assert.That(source.Value.Alpha.Epoch, Is.EqualTo(1));
        }

        [Test]
        public void CompiledRemapPreservesWholeWriteThenReadOrderForStatefulContexts()
        {
            var trace = new List<string>();
            var original = Context(1, false, trace);
            var target = Context(9, false, trace);
            var owned = Value();
            var actual = (RuntimeCommandSchemaOwnedConstructorCommand)_codec.RemapCanonicalOwnedValues(owned, original, target);
            Assert.That(actual, Is.Not.SameAs(owned));
            Assert.That(trace, Is.EqualTo(new[] { "write:11", "write:29", "read:11", "read:29" }));
            AssertCanonical(actual.Value);
            Assert.That(actual.Value.Alpha.Id, Is.EqualTo(11));
            Assert.That(actual.Value.Zeta.Id, Is.EqualTo(29));
            Assert.That(actual.Value.Alpha.Epoch, Is.EqualTo(9));
            Assert.That(actual.Value.Zeta.Epoch, Is.EqualTo(9));
        }

        [Test]
        public void CompiledRemapRejectsMalformedUtf8BeforeTheLaterReference()
        {
            var source = Value("invalid\ud800");
            Assert.Throws<EncoderFallbackException>(() => _codec.EncodeCanonical(source, Context(1)));
            var trace = new List<string>();
            Assert.Throws<EncoderFallbackException>(() => _codec.RemapCanonicalOwnedValues(source, Context(1, true, trace), Context(9, true, trace)));
            Assert.That(trace, Is.EqualTo(new[] { "write:11", "read:11" }));
        }

        [Test]
        public void CompiledRemapRejectsOversizedCollectionBeforeTheLaterReference()
        {
            var source = Value(samples: new float[RuntimePatchGeneratedValueCodec.MAX_COLLECTION_ELEMENTS + 1]);
            Assert.Throws<InvalidOperationException>(() => _codec.EncodeCanonical(source, Context(1)));
            var trace = new List<string>();
            Assert.Throws<InvalidOperationException>(() => _codec.RemapCanonicalOwnedValues(source, Context(1, true, trace), Context(9, true, trace)));
            Assert.That(trace, Is.EqualTo(new[] { "write:11", "read:11" }));
        }

        [Test]
        public void CompiledRemapPropagatesReferenceFailureWithoutInstallingPartiallyConstructedReadonlyValue()
        {
            var owned = Value();
            var trace = new List<string>();
            var target = Context(9, true, trace);
            target.FailedReadId = 29;
            target.ReadFailure = new InvalidOperationException("Fixture reference cannot resolve.");
            var error = Assert.Throws<InvalidOperationException>(() => _codec.RemapCanonicalOwnedValues(owned, Context(1, true, trace), target));
            Assert.That(error, Is.SameAs(target.ReadFailure));
            Assert.That(trace, Is.EqualTo(new[] { "write:11", "read:11", "write:29", "read:29" }));
            Assert.That(owned.Value.Alpha.Epoch, Is.EqualTo(1));
            Assert.That(owned.Value.Zeta.Epoch, Is.EqualTo(1));
            // Owned arrays may already be canonicalized; failure is not a transactional rollback.
        }

        [TestCase(false)]
        [TestCase(true)]
        public void CompiledConstructionPreservesNullAndEmptyCollections(bool empty)
        {
            var reference = new RuntimeInstance { StoreId = "readonly", Id = 11, Epoch = 1 };
            var source = new RuntimeCommandSchemaOwnedConstructorCommand { Value = new RuntimeCommandSchemaOwnedConstructorValue(reference, string.Empty, empty ? Array.Empty<float>() : null, 0, 0, reference) };
            var clone = (RuntimeCommandSchemaOwnedConstructorCommand)_codec.Clone(source);
            var read = (RuntimeCommandSchemaOwnedConstructorCommand)_codec.DecodeCanonical(_codec.EncodeCanonical(source, Context(1)), Context(9));
            var remapped = (RuntimeCommandSchemaOwnedConstructorCommand)_codec.RemapCanonicalOwnedValues(clone, Context(1, true), Context(9, true));
            if (empty)
            {
                Assert.That(clone.Value.Samples, Is.Empty);
                Assert.That(read.Value.Samples, Is.Empty);
                Assert.That(remapped.Value.Samples, Is.Empty);
            }
            else
            {
                Assert.That(clone.Value.Samples, Is.Null);
                Assert.That(read.Value.Samples, Is.Null);
                Assert.That(remapped.Value.Samples, Is.Null);
            }
            Assert.That(_codec.EncodeCanonical(read, Context(9)), Is.EqualTo(_codec.EncodeCanonical(remapped, Context(9))));
        }

        private static RuntimeCommandSchemaOwnedConstructorCommand Value(string text = "UTF8: русский 😀\0", float[] samples = null)
        {
            return new RuntimeCommandSchemaOwnedConstructorCommand
            {
                Value = new RuntimeCommandSchemaOwnedConstructorValue(new RuntimeInstance { StoreId = "readonly", Id = 29, Epoch = 1 }, text,
                    samples ?? new[] { BitConverter.Int32BitsToSingle(int.MinValue), BitConverter.Int32BitsToSingle(unchecked((int)0xffc00017)), BitConverter.Int32BitsToSingle(1) },
                    BitConverter.Int32BitsToSingle(unchecked((int)0xffc00031)), BitConverter.Int64BitsToDouble(long.MinValue), new RuntimeInstance { StoreId = "readonly", Id = 11, Epoch = 1 }),
                Executor = () => throw new InvalidOperationException("A codec must not execute the command."),
            };
        }

        private static RuntimeCommandSchemaConstructionContext Context(uint epoch, bool independent = false, List<string> trace = null) => new() { Epoch = epoch, Independent = independent, Trace = trace };

        private static void AssertCanonical(RuntimeCommandSchemaOwnedConstructorValue value)
        {
            Assert.That(BitConverter.SingleToInt32Bits(value.Number), Is.EqualTo(0x7fc00000));
            Assert.That(BitConverter.DoubleToInt64Bits(value.Double), Is.Zero);
            Assert.That(value.Samples.Select(BitConverter.SingleToInt32Bits), Is.EqualTo(new[] { 0, 0x7fc00000, 1 }));
        }
    }

    public class RuntimeCommandSchemaConstructionContext : RuntimePatchCodecContext
    {
        public uint Epoch;
        public bool Independent;
        public List<string> Trace;
        public long FailedReadId;
        public InvalidOperationException ReadFailure;
        public override bool SupportsIndependentCanonicalRemap => Independent;

        public override void WriteRuntimeInstance(CanonicalPatchBinaryWriter writer, in RuntimeInstance value)
        {
            if (value.Epoch != Epoch || value.StoreId.ToString() != "readonly")
                throw new InvalidOperationException("Fixture reference is outside its original scope.");
            Trace?.Add($"write:{value.Id}");
            writer.WriteString(value.StoreId.ToString());
            writer.WriteInt64(value.Id);
        }

        public override RuntimeInstance ReadRuntimeInstance(CanonicalPatchBinaryReader reader)
        {
            var store = reader.ReadString();
            var id = reader.ReadInt64();
            Trace?.Add($"read:{id}");
            if (ReadFailure != null && id == FailedReadId)
                throw ReadFailure;
            return new RuntimeInstance { StoreId = store, Id = id, Epoch = Epoch };
        }

        public override bool RuntimeInstancesEqual(in RuntimeInstance first, in RuntimeInstance second) => first.Equals(second);
    }
}
