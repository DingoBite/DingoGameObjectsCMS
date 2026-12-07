using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;
using UnityEngine;

namespace DingoGameObjectsCMS.Editor
{
    public interface IRuntimePatchCodeEmissionExtension
    {
        void EmitRegistryMembers(
            RuntimePatchSourceBuilder builder,
            RuntimePatchSchemaManifest manifest,
            IReadOnlyList<RuntimePatchGeneratedComponentDescriptor> components);

        void EmitComponentMembers(
            RuntimePatchSourceBuilder builder,
            RuntimePatchGeneratedComponentDescriptor component);
    }

    public sealed class RuntimePatchCodeEmissionProfile
    {
        public string GeneratedNamespace { get; }
        public string RegistryClassName { get; }
        public IReadOnlyList<IRuntimePatchCodeEmissionExtension> Extensions { get; }

        public RuntimePatchCodeEmissionProfile(
            string generatedNamespace,
            string registryClassName,
            IReadOnlyList<IRuntimePatchCodeEmissionExtension> extensions = null)
        {
            GeneratedNamespace = RuntimeGeneratedCodeNames.RequireNamespace(generatedNamespace, nameof(generatedNamespace));
            RegistryClassName = RuntimeGeneratedCodeNames.RequireIdentifier(registryClassName, nameof(registryClassName));
            if (extensions == null)
                Extensions = Array.Empty<IRuntimePatchCodeEmissionExtension>();
            else
                Extensions = new List<IRuntimePatchCodeEmissionExtension>(extensions).AsReadOnly();

            for (var i = 0; i < Extensions.Count; i++)
            {
                if (Extensions[i] == null)
                    throw new ArgumentException("Runtime patch code emission extensions cannot contain null entries.", nameof(extensions));
            }
        }

    }

    public class RuntimePatchSourceBuilder
    {
        private readonly StringBuilder _builder = new();
        private int _indent;

        public void Line(string value = "")
        {
            if (value.Length > 0)
                _builder.Append(' ', _indent * 4).Append(value);
            _builder.Append('\n');
        }

        public void Open(string declaration)
        {
            Line(declaration);
            Line("{");
            _indent++;
        }

        public void Close(string suffix = "")
        {
            _indent--;
            Line("}" + suffix);
        }

        public override string ToString()
        {
            return _builder.ToString();
        }
    }

    // Editor-only admission for readonly value construction. No IL inspection is emitted at runtime.
    public static class RuntimePatchReadonlyStructConstruction
    {
        public static bool CanCopyIdentity(RuntimePatchGeneratedTypeDescriptor descriptor)
        {
            if (descriptor.Kind != RuntimePatchGeneratedValueKind.Struct)
            {
                return descriptor.Kind == RuntimePatchGeneratedValueKind.Boolean
                    || descriptor.Kind == RuntimePatchGeneratedValueKind.Byte
                    || descriptor.Kind == RuntimePatchGeneratedValueKind.SByte
                    || descriptor.Kind == RuntimePatchGeneratedValueKind.Int16
                    || descriptor.Kind == RuntimePatchGeneratedValueKind.UInt16
                    || descriptor.Kind == RuntimePatchGeneratedValueKind.Int32
                    || descriptor.Kind == RuntimePatchGeneratedValueKind.UInt32
                    || descriptor.Kind == RuntimePatchGeneratedValueKind.Int64
                    || descriptor.Kind == RuntimePatchGeneratedValueKind.UInt64
                    || descriptor.Kind == RuntimePatchGeneratedValueKind.Enum;
            }
            if (!HasFullSchemaCoverage(descriptor))
                return false;
            if (descriptor.Members.Any(member => member.Field.IsInitOnly) && !TryGetConstructor(descriptor, out _))
                return false;
            foreach (var member in descriptor.Members)
            {
                if (!CanCopyIdentity(member.ValueType))
                    return false;
            }
            return true;
        }

        public static bool TryGetConstructor(RuntimePatchGeneratedTypeDescriptor descriptor, out int[] constructorMembers)
        {
            constructorMembers = null;
            if (!HasFullSchemaCoverage(descriptor))
                return false;
            try
            {
                foreach (var constructor in descriptor.RuntimeType.GetConstructors(BindingFlags.Public | BindingFlags.Instance).OrderBy(value => value.MetadataToken))
                {
                    if (TryAnalyzeConstructor(descriptor, constructor, out constructorMembers))
                        return true;
                }
            }
            catch (NotSupportedException)
            {
                // Some reflection providers expose no inspectable constructor metadata.
            }
            catch (InvalidOperationException)
            {
                // The caller reports unsupported readonly construction when no body can be proven.
            }
            return false;
        }

        public static int[] RequireConstructor(RuntimePatchGeneratedTypeDescriptor descriptor)
        {
            if (TryGetConstructor(descriptor, out var constructorMembers))
                return constructorMembers;
            throw new InvalidOperationException($"Readonly runtime patch value type '{descriptor.RuntimeType.FullName}' requires a public constructor that directly assigns every declared instance field from a matching parameter without additional state or computation.");
        }

        public static bool TryAnalyzeConstructor(RuntimePatchGeneratedTypeDescriptor descriptor, ConstructorInfo constructor, out int[] constructorMembers)
        {
            constructorMembers = null;
            if (!HasFullSchemaCoverage(descriptor) || constructor == null || !constructor.IsPublic
                || constructor.IsStatic || constructor.DeclaringType != descriptor.RuntimeType
                || constructor.ContainsGenericParameters || constructor.IsDefined(typeof(ObsoleteAttribute), false)
                || (constructor.CallingConvention & CallingConventions.VarArgs) != 0)
                return false;
            try
            {
                var flags = constructor.GetMethodImplementationFlags();
                if ((flags & MethodImplAttributes.CodeTypeMask) != MethodImplAttributes.IL
                    || (flags & MethodImplAttributes.ManagedMask) != MethodImplAttributes.Managed
                    || (flags & (MethodImplAttributes.InternalCall | MethodImplAttributes.Synchronized | MethodImplAttributes.ForwardRef)) != 0)
                    return false;
                var parameters = constructor.GetParameters();
                if (parameters.Length != descriptor.Members.Count)
                    return false;
                foreach (var parameter in parameters)
                {
                    if (parameter.ParameterType.IsByRef || parameter.ParameterType.IsPointer || parameter.IsOut)
                        return false;
                }
                var body = constructor.GetMethodBody();
                if (body == null || body.LocalVariables.Count != 0 || body.ExceptionHandlingClauses.Count != 0)
                    return false;
                var il = body.GetILAsByteArray();
                if (il == null || il.Length == 0)
                    return false;
                var mapping = new int[parameters.Length];
                for (var index = 0; index < mapping.Length; index++)
                {
                    mapping[index] = -1;
                }
                var assigned = new bool[descriptor.Members.Count];
                var position = 0;
                var assignments = 0;
                while (true)
                {
                    SkipNops(il, ref position);
                    if (position >= il.Length)
                        return false;
                    if (il[position] == 0x2a) // ret
                    {
                        position++;
                        SkipNops(il, ref position);
                        if (position != il.Length || assignments != descriptor.Members.Count)
                            return false;
                        constructorMembers = mapping;
                        return true;
                    }
                    if (!TryReadArgument(il, ref position, out var receiver) || receiver != 0
                        || !TryReadArgument(il, ref position, out var argument)
                        || argument <= 0 || argument > parameters.Length)
                        return false;
                    SkipNops(il, ref position);
                    if (position >= il.Length || il[position++] != 0x7d || il.Length - position < sizeof(int)) // stfld
                        return false;
                    var token = il[position] | il[position + 1] << 8 | il[position + 2] << 16 | il[position + 3] << 24;
                    position += sizeof(int);
                    var field = TryResolveField(constructor.Module, token);
                    var memberIndex = FindMember(descriptor, field);
                    if (memberIndex < 0 || assigned[memberIndex] || mapping[argument - 1] != -1
                        || field.FieldType != parameters[argument - 1].ParameterType)
                        return false;
                    assigned[memberIndex] = true;
                    mapping[argument - 1] = memberIndex;
                    assignments++;
                }
            }
            catch (NotSupportedException)
            {
                return false;
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        }

        private static bool HasFullSchemaCoverage(RuntimePatchGeneratedTypeDescriptor descriptor)
        {
            if (descriptor == null || descriptor.Kind != RuntimePatchGeneratedValueKind.Struct)
                return false;
            var type = descriptor.RuntimeType;
            if (type == null || !type.IsValueType || !type.IsVisible || type.IsGenericType || type.ContainsGenericParameters || type.IsExplicitLayout)
                return false;
            try
            {
                // Even a beforefieldinit constructor can introduce observable initialization through new T(...).
                if (type.TypeInitializer != null || descriptor.Members.Count == 0)
                    return false;
                var fields = type.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
                if (fields.Length != descriptor.Members.Count)
                    return false;
                foreach (var field in fields)
                {
                    if (!field.IsPublic || field.GetRequiredCustomModifiers().Length != 0
                        || field.GetOptionalCustomModifiers().Length != 0 || FindMember(descriptor, field) < 0)
                        return false;
                }
                return true;
            }
            catch (NotSupportedException)
            {
                return false;
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        }

        private static int FindMember(RuntimePatchGeneratedTypeDescriptor descriptor, FieldInfo field)
        {
            if (field == null || field.IsStatic || field.DeclaringType != descriptor.RuntimeType)
                return -1;
            for (var index = 0; index < descriptor.Members.Count; index++)
            {
                var candidate = descriptor.Members[index].Field;
                if (candidate != null && candidate.Module == field.Module && candidate.MetadataToken == field.MetadataToken
                    && candidate.DeclaringType == field.DeclaringType)
                    return index;
            }
            return -1;
        }

        private static FieldInfo TryResolveField(Module module, int token)
        {
            try
            {
                // Generic structs are intentionally unsupported by this construction contract.
                return module.ResolveField(token);
            }
            catch (ArgumentException)
            {
                return null;
            }
            catch (BadImageFormatException)
            {
                return null;
            }
            catch (MissingFieldException)
            {
                return null;
            }
        }

        private static void SkipNops(byte[] il, ref int position)
        {
            while (position < il.Length && il[position] == 0x00)
            {
                position++;
            }
        }

        private static bool TryReadArgument(byte[] il, ref int position, out int argument)
        {
            argument = -1;
            SkipNops(il, ref position);
            if (position >= il.Length)
                return false;
            var code = il[position++];
            if (code >= 0x02 && code <= 0x05) // ldarg.0 .. ldarg.3
            {
                argument = code - 0x02;
                return true;
            }
            if (code == 0x0e && position < il.Length) // ldarg.s
            {
                argument = il[position++];
                return true;
            }
            if (code == 0xfe && il.Length - position >= 3 && il[position++] == 0x09) // ldarg
            {
                argument = il[position] | il[position + 1] << 8;
                position += 2;
                return true;
            }
            return false;
        }
    }

    /// <summary>Canonical numeric leaves shared by generated field metadata and Editor Input declarations.</summary>
    public static class RuntimePatchNumericFieldPaths
    {
        public static IEnumerable<uint[]> Collect(RuntimePatchGeneratedComponentDescriptor component)
        {
            if (component == null)
                throw new ArgumentNullException(nameof(component));
            foreach (var field in component.Fields)
            {
                foreach (var path in Collect(field.ValueType, new[] { (uint)field.Schema.FieldId }))
                {
                    yield return path;
                }
            }
        }

        private static IEnumerable<uint[]> Collect(RuntimePatchGeneratedTypeDescriptor value, uint[] path)
        {
            if (value.Kind != RuntimePatchGeneratedValueKind.Struct)
            {
                yield return path;
                yield break;
            }
            for (var index = 0; index < value.Members.Count; index++)
            {
                foreach (var leaf in Collect(value.Members[index].ValueType, path.Concat(new[] { (uint)index }).ToArray()))
                {
                    yield return leaf;
                }
            }
        }
    }

    public static class RuntimePatchCodeEmitter
    {
        public static void AppendCanonicalWrite(RuntimePatchSourceBuilder builder, RuntimePatchGeneratedTypeDescriptor descriptor, string value, ref int index)
        {
            EmitWriteValue(builder, descriptor, value, ref index);
        }

        public static void AppendCanonicalRead(RuntimePatchSourceBuilder builder, RuntimePatchGeneratedTypeDescriptor descriptor, string target, ref int index)
        {
            ValidateReadonlyConstructors(descriptor);
            EmitReadAssignments(builder, descriptor, target, ref index);
        }

        public static string Generate(
            RuntimePatchSchemaManifest manifest,
            IReadOnlyList<RuntimePatchGeneratedComponentDescriptor> components,
            RuntimePatchCodeEmissionProfile profile)
        {
            if (manifest == null)
                throw new ArgumentNullException(nameof(manifest));
            if (components == null)
                throw new ArgumentNullException(nameof(components));
            if (profile == null)
                throw new ArgumentNullException(nameof(profile));
            if (string.IsNullOrWhiteSpace(manifest.SchemaHash))
                throw new InvalidOperationException("Generated runtime patch registry requires a schema hash.");

            var builder = new RuntimePatchSourceBuilder();
            builder.Line("// <auto-generated />");
            builder.Line("using System;");
            builder.Line("using System.Collections.Generic;");
            builder.Line("using System.Reflection;");
            builder.Line("using DingoGameObjectsCMS.RuntimeObjects.Overrides;");
            builder.Line();
            builder.Open($"namespace {profile.GeneratedNamespace}");
            EmitRegistry(builder, manifest, components, profile);
            for (var i = 0; i < components.Count; i++)
            {
                builder.Line();
                EmitComponentCodec(builder, components[i], profile);
            }
            builder.Close();
            return builder.ToString();
        }

        private static void EmitRegistry(
            RuntimePatchSourceBuilder builder,
            RuntimePatchSchemaManifest manifest,
            IReadOnlyList<RuntimePatchGeneratedComponentDescriptor> components,
            RuntimePatchCodeEmissionProfile profile)
        {
            builder.Open($"public static class {profile.RegistryClassName}");
            builder.Line($"public const string SCHEMA_HASH = {Quote(manifest.SchemaHash)};");
            builder.Line();
            EmitCreateManifest(builder, manifest);
            builder.Line();
            builder.Open("public static RuntimePatchCodecRegistry CreateRegistry()");
            builder.Line("var registry = new RuntimePatchCodecRegistry(SCHEMA_HASH);");
            builder.Line("Register(registry);");
            builder.Line("return registry;");
            builder.Close();
            builder.Line();
            builder.Open("public static void Register(RuntimePatchCodecRegistry registry)");
            builder.Line("if (registry == null)");
            builder.Line("    throw new ArgumentNullException(nameof(registry));");
            builder.Line("if (!string.Equals(registry.SchemaHash, SCHEMA_HASH, StringComparison.Ordinal))");
            builder.Line("    throw new InvalidOperationException($\"Runtime patch registry schema '{registry.SchemaHash}' does not match generated schema '{SCHEMA_HASH}'.\");");
            for (var i = 0; i < components.Count; i++)
            {
                builder.Line($"registry.Register(new {CodecClassName(components[i])}());");
            }
            builder.Close();
            for (var i = 0; i < profile.Extensions.Count; i++)
            {
                builder.Line();
                profile.Extensions[i].EmitRegistryMembers(builder, manifest, components);
            }
            builder.Close();
        }

        private static void EmitCreateManifest(
            RuntimePatchSourceBuilder builder,
            RuntimePatchSchemaManifest manifest)
        {
            builder.Open("public static RuntimePatchSchemaManifest CreateManifest()");
            builder.Line("return new RuntimePatchSchemaManifest");
            builder.Line("{");
            builder.Line($"    FormatVersion = {manifest.FormatVersion},");
            builder.Line($"    CodecVersion = {manifest.CodecVersion},");
            builder.Line($"    ComponentRegistryHash = {Quote(manifest.ComponentRegistryHash)},");
            builder.Line("    SchemaHash = SCHEMA_HASH,");
            builder.Line("    Components = new List<RuntimePatchComponentSchema>");
            builder.Line("    {");
            foreach (var component in manifest.Components
                         .Where(value => value != null)
                         .OrderBy(value => value.ComponentTypeId))
            {
                if (component.RuntimeType == null)
                {
                    throw new InvalidOperationException(
                        $"Runtime patch component {component.ComponentTypeId} requires RuntimeType = typeof(T).");
                }
                builder.Line("        new RuntimePatchComponentSchema");
                builder.Line("        {");
                builder.Line($"            ComponentTypeId = {component.ComponentTypeId},");
                builder.Line($"            RuntimeType = typeof({TypeName(component.RuntimeType)}),");
                builder.Line("            Fields = new List<RuntimePatchFieldSchema>");
                builder.Line("            {");
                foreach (var field in (component.Fields
                             ?? new List<RuntimePatchFieldSchema>())
                         .Where(value => value != null)
                         .OrderBy(value => value.FieldId))
                {
                    builder.Line("                new RuntimePatchFieldSchema");
                    builder.Line("                {");
                    builder.Line($"                    FieldId = {field.FieldId},");
                    builder.Line($"                    Encoding = RuntimePatchFieldEncoding.{field.Encoding},");
                    builder.Line("                },");
                }
                builder.Line("            },");
                builder.Line("        },");
            }
            builder.Line("    },");
            builder.Line("};");
            builder.Close();
        }

        private static void EmitComponentCodec(
            RuntimePatchSourceBuilder builder,
            RuntimePatchGeneratedComponentDescriptor component,
            RuntimePatchCodeEmissionProfile profile)
        {
            if (component?.Schema == null || component.RuntimeType == null)
                throw new InvalidOperationException("Generated runtime patch component descriptor is incomplete.");
            EmitComponentCodec(builder, component, profile, CodecClassName(component), (uint)component.Schema.ComponentTypeId);
        }

        public static void EmitComponentCodec(RuntimePatchSourceBuilder builder, RuntimePatchGeneratedComponentDescriptor component, RuntimePatchCodeEmissionProfile profile, string codecClassName, uint componentTypeId)
        {
            if (builder == null)
                throw new ArgumentNullException(nameof(builder));
            if (profile == null)
                throw new ArgumentNullException(nameof(profile));
            if (component?.Schema == null || component.RuntimeType == null)
                throw new InvalidOperationException("Generated runtime patch component descriptor is incomplete.");
            codecClassName = RuntimeGeneratedCodeNames.RequireIdentifier(codecClassName, nameof(codecClassName));
            foreach (var field in component.Fields)
            {
                ValidateReadonlyConstructors(field.ValueType);
            }
            var componentType = TypeName(component.RuntimeType);
            builder.Open($"public class {codecClassName} : RuntimeComponentPatchCodec<{componentType}>");
            for (var i = 0; i < component.Fields.Count; i++)
            {
                var field = component.Fields[i];
                builder.Line($"public const uint {FieldIdConstant(field)} = {field.Schema.FieldId}u;");
            }
            if (component.Fields.Count > 0)
                builder.Line();
            builder.Open($"public {codecClassName}() : base({componentTypeId}u)");
            builder.Close();
            builder.Line();
            EmitNumericFieldSchema(builder, component, componentType);
            builder.Line();
            EmitFieldInfoLookup(builder, component, componentType);
            builder.Line();
            EmitClone(builder, component, componentType);
            builder.Line();
            EmitSchemaValueEstimate(builder, component, componentType);
            if (CanInstallPreparedSchemaValues(component))
            {
                builder.Line();
                EmitPreparedSchemaRestore(builder, component, componentType);
            }
            builder.Line();
            EmitCanonicalWrite(builder, component, componentType);
            builder.Line();
            EmitCanonicalRead(builder, component, componentType);
            builder.Line();
            EmitCanonicalRemap(builder, component, componentType, codecClassName);
            builder.Line();
            EmitDiff(builder, component, componentType);
            builder.Line();
            EmitApplyField(builder, component, componentType);
            if (component.UsesCustomCodec)
            {
                builder.Line();
                EmitCustomCodec(builder, component, componentType);
            }
            for (var i = 0; i < component.Fields.Count; i++)
            {
                builder.Line();
                EmitFieldHelpers(builder, component.Fields[i]);
            }
            for (var i = 0; i < profile.Extensions.Count; i++)
            {
                builder.Line();
                profile.Extensions[i].EmitComponentMembers(builder, component);
            }
            builder.Close();
        }

        private static void EmitNumericFieldSchema(RuntimePatchSourceBuilder builder, RuntimePatchGeneratedComponentDescriptor component, string componentType)
        {
            builder.Open("public override bool HasField(uint fieldId)");
            if (component.Fields.Count == 0)
                builder.Line("return false;");
            else
            {
                builder.Open("switch (fieldId)");
                foreach (var field in component.Fields)
                {
                    builder.Line($"case {FieldIdConstant(field)}:");
                }
                builder.Line("    return true;");
                builder.Line("default:");
                builder.Line("    return false;");
                builder.Close();
            }
            builder.Close();
            builder.Line();
            builder.Line("public override RuntimeComponentFieldSchema FieldSchema => NumericFieldSchemaHolder.Value;");
            builder.Line();
            builder.Open("public static class NumericFieldSchemaHolder");
            var leaves = RuntimePatchNumericFieldPaths.Collect(component).Select(path => $", new uint[] {{ {string.Join(", ", path.Select(segment => segment + "u"))} }}");
            builder.Line($"public static readonly RuntimeComponentFieldSchema Value = new RuntimeComponentFieldSchema(typeof({componentType}){string.Concat(leaves)});");
            // An explicit constructor prevents beforefieldinit from allocating paths during unrelated codec use.
            builder.Open("static NumericFieldSchemaHolder()");
            builder.Close();
            builder.Close();
        }

        private static void EmitFieldInfoLookup(
            RuntimePatchSourceBuilder builder,
            RuntimePatchGeneratedComponentDescriptor component,
            string componentType)
        {
            builder.Line($"public override uint FieldCount => {component.Fields.Count}u;");
            builder.Line();
            builder.Open("public override bool TryGetFieldInfo(uint fieldId, out FieldInfo field)");
            if (component.Fields.Count == 0)
            {
                builder.Line("field = null;");
                builder.Line("return false;");
                builder.Close();
                return;
            }

            builder.Open("switch (fieldId)");
            for (var i = 0; i < component.Fields.Count; i++)
            {
                var field = component.Fields[i];
                builder.Line($"case {FieldIdConstant(field)}:");
                builder.Line($"    field = typeof({componentType}).GetField(nameof({componentType}.{FieldAccess(field.Field.Name)}));");
                builder.Line("    return true;");
            }
            builder.Line("default:");
            builder.Line("    field = null;");
            builder.Line("    return false;");
            builder.Close();
            builder.Close();
        }

        private static void EmitClone(
            RuntimePatchSourceBuilder builder,
            RuntimePatchGeneratedComponentDescriptor component,
            string componentType)
        {
            builder.Open($"protected override {componentType} CloneTyped({componentType} value)");
            builder.Line($"var result = new {componentType}();");
            for (var i = 0; i < component.Fields.Count; i++)
            {
                var field = component.Fields[i];
                builder.Line($"result.{FieldAccess(field.Field.Name)} = CloneField_{field.Schema.FieldId}(value.{FieldAccess(field.Field.Name)});");
            }
            builder.Line("return result;");
            builder.Close();
        }

        private static bool CanInstallPreparedSchemaValues(RuntimePatchGeneratedComponentDescriptor component)
        {
            foreach (var field in component.Fields)
            {
                if (field.Field.IsInitOnly || !CanInstallPreparedSchemaValue(field.ValueType))
                    return false;
            }
            return true;
        }

        private static void EmitSchemaValueEstimate(RuntimePatchSourceBuilder builder, RuntimePatchGeneratedComponentDescriptor component, string componentType)
        {
            var inlineBytes = EstimateInstanceStorageBytes(component.RuntimeType);
            builder.Line("public override bool SupportsSchemaValueEstimate => true;");
            builder.Line();
            builder.Open($"protected override long EstimateSchemaValueBytesTyped({componentType} value)");
            builder.Line($"var bytes = checked(RuntimeSchemaValueMemory.OBJECT_BYTES + {inlineBytes}L);");
            var temporaryIndex = 0;
            foreach (var field in component.Fields)
            {
                EmitSchemaReferencedEstimate(builder, field.ValueType, $"value.{FieldAccess(field.Field.Name)}", ref temporaryIndex);
            }
            builder.Line("return bytes;");
            builder.Close();
        }

        private static long EstimateSchemaInlineBytes(RuntimePatchGeneratedTypeDescriptor descriptor)
        {
            return EstimateInlineStorageBytes(descriptor.RuntimeType);
        }

        // Clone allocates the complete CLR instance/array stride, including excluded field slots.
        // Reflection belongs to generation; emitted estimators read only declared schema references.
        private static long EstimateInlineStorageBytes(Type type)
        {
            if (!type.IsValueType || type == typeof(IntPtr) || type == typeof(UIntPtr))
                return RuntimeSchemaValueMemory.REFERENCE_BYTES;
            if (type.IsEnum)
                return EstimateInlineStorageBytes(Enum.GetUnderlyingType(type));
            switch (Type.GetTypeCode(type))
            {
                case TypeCode.Boolean:
                case TypeCode.Byte:
                case TypeCode.SByte:
                    return 1;
                case TypeCode.Char:
                case TypeCode.Int16:
                case TypeCode.UInt16:
                    return 2;
                case TypeCode.Int32:
                case TypeCode.UInt32:
                case TypeCode.Single:
                    return 4;
                case TypeCode.Int64:
                case TypeCode.UInt64:
                case TypeCode.Double:
                case TypeCode.DateTime:
                    return 8;
                case TypeCode.Decimal:
                    return 16;
                default:
                    return Math.Max(RuntimeSchemaValueMemory.ALIGNMENT_BYTES, EstimateInstanceStorageBytes(type));
            }
        }

        private static long EstimateInstanceStorageBytes(Type type)
        {
            long bytes = 0;
            for (var declaring = type; declaring != null && declaring != typeof(object); declaring = declaring.BaseType)
            {
                long slots = 0;
                long extent = 0;
                foreach (var field in declaring.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                {
                    var fieldBytes = EstimateInlineStorageBytes(field.FieldType);
                    slots = checked(slots + RuntimeSchemaValueMemory.Align(fieldBytes));
                    var offset = field.GetCustomAttribute<FieldOffsetAttribute>();
                    if (offset != null)
                        extent = Math.Max(extent, checked(offset.Value + fieldBytes));
                }
                var layout = declaring.StructLayoutAttribute;
                if (layout != null)
                    extent = Math.Max(extent, layout.Size);
                bytes = checked(bytes + Math.Max(slots, RuntimeSchemaValueMemory.Align(extent)));
            }
            return bytes;
        }

        private static bool HasSchemaReferencedValues(RuntimePatchGeneratedTypeDescriptor descriptor)
        {
            if (descriptor.Kind == RuntimePatchGeneratedValueKind.String || descriptor.Kind == RuntimePatchGeneratedValueKind.RuntimeObjectPatch || IsList(descriptor))
                return true;
            foreach (var member in descriptor.Members)
            {
                if (HasSchemaReferencedValues(member.ValueType))
                    return true;
            }
            return false;
        }

        private static void EmitSchemaReferencedEstimate(RuntimePatchSourceBuilder builder, RuntimePatchGeneratedTypeDescriptor descriptor, string value, ref int temporaryIndex)
        {
            if (descriptor.Kind == RuntimePatchGeneratedValueKind.Struct)
            {
                foreach (var member in descriptor.Members)
                {
                    EmitSchemaReferencedEstimate(builder, member.ValueType, $"{value}.{FieldAccess(member.Field.Name)}", ref temporaryIndex);
                }
                return;
            }
            if (descriptor.Kind == RuntimePatchGeneratedValueKind.String)
            {
                builder.Line($"bytes = checked(bytes + RuntimeSchemaValueMemory.StringBytes({value}));");
                return;
            }
            if (descriptor.Kind == RuntimePatchGeneratedValueKind.RuntimeObjectPatch)
            {
                builder.Line($"bytes = checked(bytes + RuntimeSchemaValueMemory.RuntimeObjectPatchBytes({value}));");
                return;
            }
            if (!IsList(descriptor))
                return;
            var element = ListElementType(descriptor);
            var count = CollectionCount(descriptor, value);
            var estimateMethod = descriptor.Kind == RuntimePatchGeneratedValueKind.Array ? "ArrayBytes" : "ListBytes";
            builder.Open($"if ({value} != null)");
            builder.Line($"bytes = checked(bytes + RuntimeSchemaValueMemory.{estimateMethod}({count}, {EstimateSchemaInlineBytes(element)}L));");
            if (HasSchemaReferencedValues(element))
            {
                var index = temporaryIndex++;
                builder.Open($"for (var itemIndex{index} = 0; itemIndex{index} < {count}; itemIndex{index}++)");
                EmitSchemaReferencedEstimate(builder, element, $"{value}[itemIndex{index}]", ref temporaryIndex);
                builder.Close();
            }
            builder.Close();
        }

        private static bool CanInstallPreparedSchemaValue(RuntimePatchGeneratedTypeDescriptor descriptor)
        {
            if (descriptor.Kind != RuntimePatchGeneratedValueKind.Struct)
                return true;
            foreach (var member in descriptor.Members)
            {
                if (member.Field.IsInitOnly || !CanInstallPreparedSchemaValue(member.ValueType))
                    return false;
            }
            return true;
        }

        private static void EmitPreparedSchemaRestore(RuntimePatchSourceBuilder builder, RuntimePatchGeneratedComponentDescriptor component, string componentType)
        {
            builder.Line("public override bool SupportsPreparedSchemaRestore => true;");
            builder.Line();
            builder.Open($"protected override void InstallPreparedSchemaValuesTyped({componentType} target, {componentType} prepared)");
            foreach (var field in component.Fields)
            {
                EmitPreparedSchemaAssignment(builder, field.ValueType, $"target.{FieldAccess(field.Field.Name)}", $"prepared.{FieldAccess(field.Field.Name)}");
            }
            builder.Close();
        }

        private static void EmitPreparedSchemaAssignment(RuntimePatchSourceBuilder builder, RuntimePatchGeneratedTypeDescriptor descriptor, string target, string prepared)
        {
            if (descriptor.Kind == RuntimePatchGeneratedValueKind.Struct)
            {
                foreach (var member in descriptor.Members)
                {
                    EmitPreparedSchemaAssignment(builder, member.ValueType, $"{target}.{FieldAccess(member.Field.Name)}", $"{prepared}.{FieldAccess(member.Field.Name)}");
                }
                return;
            }
            builder.Line($"{target} = {prepared};");
        }

        private static void EmitCanonicalWrite(
            RuntimePatchSourceBuilder builder,
            RuntimePatchGeneratedComponentDescriptor component,
            string componentType)
        {
            builder.Open(
                $"protected override void WriteCanonicalTyped(CanonicalPatchBinaryWriter writer, {componentType} value, RuntimePatchCodecContext context)");
            for (var i = 0; i < component.Fields.Count; i++)
            {
                var field = component.Fields[i];
                builder.Line($"WriteField_{field.Schema.FieldId}(writer, value.{FieldAccess(field.Field.Name)}, context);");
            }
            builder.Close();
        }

        private static void EmitCanonicalRead(
            RuntimePatchSourceBuilder builder,
            RuntimePatchGeneratedComponentDescriptor component,
            string componentType)
        {
            builder.Open(
                $"protected override {componentType} ReadCanonicalTyped(CanonicalPatchBinaryReader reader, RuntimePatchCodecContext context)");
            builder.Line($"var result = new {componentType}();");
            for (var i = 0; i < component.Fields.Count; i++)
            {
                var field = component.Fields[i];
                builder.Line($"result.{FieldAccess(field.Field.Name)} = ReadField_{field.Schema.FieldId}(reader, context);");
            }
            builder.Line("return result;");
            builder.Close();
        }

        private static void EmitDiff(
            RuntimePatchSourceBuilder builder,
            RuntimePatchGeneratedComponentDescriptor component,
            string componentType)
        {
            builder.Open(
                $"protected override void CollectFieldPatchesTyped({componentType} baseline, {componentType} current, List<FieldPatch> fields, RuntimePatchCodecContext context)");
            if (!component.UsesCustomCodec)
            {
                for (var i = 0; i < component.Fields.Count; i++)
                {
                    var field = component.Fields[i];
                    builder.Line($"if (!AreField_{field.Schema.FieldId}Equal(baseline.{FieldAccess(field.Field.Name)}, current.{FieldAccess(field.Field.Name)}, context))");
                    builder.Line($"    fields.Add(new FieldPatch({FieldIdConstant(field)}, FieldPatchKind.Set, EncodeField_{field.Schema.FieldId}(current.{FieldAccess(field.Field.Name)}, context)));");
                }
            }
            builder.Close();
        }

        private static void EmitApplyField(
            RuntimePatchSourceBuilder builder,
            RuntimePatchGeneratedComponentDescriptor component,
            string componentType)
        {
            builder.Open(
                $"protected override void ApplyFieldPatchTyped({componentType} target, FieldPatch fieldPatch, RuntimePatchCodecContext context)");
            if (component.UsesCustomCodec || component.Fields.Count == 0)
            {
                builder.Line($"throw new InvalidOperationException($\"Component {component.Schema.ComponentTypeId} has no field patch '{{fieldPatch.FieldId}}'.\");");
                builder.Close();
                return;
            }
            builder.Open("switch (fieldPatch.FieldId)");
            for (var i = 0; i < component.Fields.Count; i++)
            {
                var field = component.Fields[i];
                builder.Line($"case {FieldIdConstant(field)}:");
                builder.Line($"    target.{FieldAccess(field.Field.Name)} = fieldPatch.Kind == FieldPatchKind.Remove");
                builder.Line($"        ? default({TypeName(field.Field.FieldType)})");
                builder.Line($"        : DecodeField_{field.Schema.FieldId}(fieldPatch.Payload, context);");
                builder.Line("    return;");
            }
            builder.Line("default:");
            builder.Line("    throw new InvalidOperationException($\"Unknown runtime patch field id {fieldPatch.FieldId}.\");");
            builder.Close();
            builder.Close();
        }

        private static void EmitCustomCodec(
            RuntimePatchSourceBuilder builder,
            RuntimePatchGeneratedComponentDescriptor component,
            string componentType)
        {
            builder.Open(
                $"protected override bool TryBuildCustomPatchTyped({componentType} baseline, {componentType} current, RuntimePatchCodecContext context, out byte[] payload)");
            var equalParts = new List<string>();
            for (var i = 0; i < component.Fields.Count; i++)
            {
                var field = component.Fields[i];
                equalParts.Add($"AreField_{field.Schema.FieldId}Equal(baseline.{FieldAccess(field.Field.Name)}, current.{FieldAccess(field.Field.Name)}, context)");
            }
            var equalExpression = equalParts.Count == 0 ? "true" : string.Join(" && ", equalParts);
            builder.Line($"if ({equalExpression})");
            builder.Open("");
            builder.Line("payload = null;");
            builder.Line("return false;");
            builder.Close();
            builder.Line("using var writer = new CanonicalPatchBinaryWriter();");
            builder.Line("WriteCanonicalTyped(writer, current, context);");
            builder.Line("payload = writer.ToArray();");
            builder.Line("return true;");
            builder.Close();
            builder.Line();
            builder.Open(
                $"protected override {componentType} ApplyCustomPatchTyped({componentType} baseline, byte[] payload, RuntimePatchCodecContext context)");
            builder.Line("var reader = new CanonicalPatchBinaryReader(payload);");
            builder.Line("var result = ReadCanonicalTyped(reader, context);");
            builder.Line("reader.RequireEnd();");
            builder.Line("return result;");
            builder.Close();
        }

        private static void EmitFieldHelpers(
            RuntimePatchSourceBuilder builder,
            RuntimePatchGeneratedFieldDescriptor field)
        {
            var id = field.Schema.FieldId;
            var fieldType = TypeName(field.Field.FieldType);
            builder.Open(
                $"private static void WriteField_{id}(CanonicalPatchBinaryWriter writer, {fieldType} value, RuntimePatchCodecContext context)");
            var loopIndex = 0;
            EmitWriteValue(builder, field.ValueType, "value", ref loopIndex);
            builder.Close();
            builder.Line();
            builder.Open(
                $"private static {fieldType} ReadField_{id}(CanonicalPatchBinaryReader reader, RuntimePatchCodecContext context)");
            builder.Line($"var value = default({fieldType});");
            var readIndex = 0;
            EmitReadAssignments(builder, field.ValueType, "value", ref readIndex);
            builder.Line("return value;");
            builder.Close();
            builder.Line();
            builder.Open(
                $"private static bool AreField_{id}Equal({fieldType} first, {fieldType} second, RuntimePatchCodecContext context)");
            var equalityIndex = 0;
            EmitEqualityChecks(builder, field.ValueType, "first", "second", ref equalityIndex);
            builder.Line("return true;");
            builder.Close();
            builder.Line();
            builder.Open($"private static {fieldType} CloneField_{id}({fieldType} value)");
            builder.Line($"var result = default({fieldType});");
            var cloneIndex = 0;
            EmitCloneAssignments(builder, field.ValueType, "result", "value", ref cloneIndex);
            builder.Line("return result;");
            builder.Close();
            builder.Line();
            builder.Open($"private static {fieldType} RemapField_{id}({fieldType} value, RuntimePatchCodecContext originalContext, RuntimePatchCodecContext targetContext)");
            builder.Line($"var result = default({fieldType});");
            var remapIndex = 0;
            EmitRemapAssignments(builder, field.ValueType, "result", "value", ref remapIndex);
            builder.Line("return result;");
            builder.Close();
            builder.Line();
            builder.Open(
                $"private static byte[] EncodeField_{id}({fieldType} value, RuntimePatchCodecContext context)");
            builder.Line("using var writer = new CanonicalPatchBinaryWriter();");
            builder.Line($"WriteField_{id}(writer, value, context);");
            builder.Line("return writer.ToArray();");
            builder.Close();
            builder.Line();
            builder.Open(
                $"private static {fieldType} DecodeField_{id}(byte[] payload, RuntimePatchCodecContext context)");
            builder.Line("var reader = new CanonicalPatchBinaryReader(payload);");
            builder.Line($"var value = ReadField_{id}(reader, context);");
            builder.Line("reader.RequireEnd();");
            builder.Line("return value;");
            builder.Close();
        }

        private static void EmitCanonicalRemap(RuntimePatchSourceBuilder builder, RuntimePatchGeneratedComponentDescriptor component, string componentType, string codecClassName)
        {
            builder.Open($"protected override {componentType} RemapCanonicalOwnedValuesTyped({componentType} owned, RuntimePatchCodecContext originalContext, RuntimePatchCodecContext targetContext)");
            builder.Line($"if (GetType() != typeof({codecClassName}) || !originalContext.SupportsIndependentCanonicalRemap || !targetContext.SupportsIndependentCanonicalRemap)");
            builder.Line("    return base.RemapCanonicalOwnedValuesTyped(owned, originalContext, targetContext);");
            foreach (var field in component.Fields)
            {
                builder.Line($"owned.{FieldAccess(field.Field.Name)} = RemapField_{field.Schema.FieldId}(owned.{FieldAccess(field.Field.Name)}, originalContext, targetContext);");
            }
            builder.Line("return owned;");
            builder.Close();
        }

        private static void EmitRemapAssignments(RuntimePatchSourceBuilder builder, RuntimePatchGeneratedTypeDescriptor descriptor, string target, string source, ref int temporaryIndex)
        {
            if (descriptor.Kind == RuntimePatchGeneratedValueKind.Struct)
            {
                if (RuntimePatchReadonlyStructConstruction.CanCopyIdentity(descriptor))
                {
                    builder.Line($"{target} = {source};");
                    return;
                }
                if (descriptor.Members.Any(member => member.Field.IsInitOnly))
                {
                    var constructorMembers = RuntimePatchReadonlyStructConstruction.RequireConstructor(descriptor);
                    var memberValues = new string[descriptor.Members.Count];
                    for (var memberIndex = 0; memberIndex < descriptor.Members.Count; memberIndex++)
                    {
                        var member = descriptor.Members[memberIndex];
                        var value = $"member{temporaryIndex++}";
                        memberValues[memberIndex] = value;
                        builder.Line($"var {value} = default({TypeName(member.ValueType.RuntimeType)});");
                        EmitRemapAssignments(builder, member.ValueType, value, $"{source}.{FieldAccess(member.Field.Name)}", ref temporaryIndex);
                    }
                    var arguments = constructorMembers.Select(memberIndex => memberValues[memberIndex]);
                    builder.Line($"{target} = new {TypeName(descriptor.RuntimeType)}({string.Join(", ", arguments)});");
                    return;
                }
                foreach (var member in descriptor.Members)
                {
                    EmitRemapAssignments(builder, member.ValueType, $"{target}.{FieldAccess(member.Field.Name)}", $"{source}.{FieldAccess(member.Field.Name)}", ref temporaryIndex);
                }
                return;
            }
            if (IsList(descriptor))
            {
                var index = temporaryIndex++;
                var elementType = ListElementType(descriptor);
                var count = CollectionCount(descriptor, source);
                builder.Line($"if ({source} == null)");
                builder.Line($"    {target} = null;");
                builder.Line("else");
                builder.Open("");
                builder.Line($"RuntimePatchGeneratedValueCodec.RequireCollectionCountForWrite({count});");
                builder.Open($"for (var itemIndex{index} = 0; itemIndex{index} < {count}; itemIndex{index}++)");
                builder.Line($"var sourceItem{index} = {source}[itemIndex{index}];");
                builder.Line($"var item{index} = default({TypeName(elementType.RuntimeType)});");
                EmitRemapAssignments(builder, elementType, $"item{index}", $"sourceItem{index}", ref temporaryIndex);
                builder.Line($"{source}[itemIndex{index}] = item{index};");
                builder.Close();
                builder.Line($"{target} = {source};");
                builder.Close();
                return;
            }
            var expression = descriptor.Kind switch
            {
                RuntimePatchGeneratedValueKind.Single => $"RuntimeCanonicalValueNormalization.Single({source})",
                RuntimePatchGeneratedValueKind.Double => $"RuntimeCanonicalValueNormalization.Double({source})",
                RuntimePatchGeneratedValueKind.Float2 => $"new global::Unity.Mathematics.float2(RuntimeCanonicalValueNormalization.Single({source}.x), RuntimeCanonicalValueNormalization.Single({source}.y))",
                RuntimePatchGeneratedValueKind.String => $"RuntimeCanonicalValueNormalization.String({source})",
                RuntimePatchGeneratedValueKind.RuntimeInstance => $"originalContext.RemapRuntimeInstance({source}, targetContext)",
                RuntimePatchGeneratedValueKind.RuntimeObjectPatch => $"RuntimePatchGeneratedValueCodec.CloneRuntimeObjectPatch({source})",
                _ => source,
            };
            builder.Line($"{target} = {expression};");
        }

        private static void EmitWriteValue(
            RuntimePatchSourceBuilder builder,
            RuntimePatchGeneratedTypeDescriptor descriptor,
            string value,
            ref int loopIndex)
        {
            if (descriptor.Kind == RuntimePatchGeneratedValueKind.Struct)
            {
                for (var i = 0; i < descriptor.Members.Count; i++)
                {
                    var member = descriptor.Members[i];
                    EmitWriteValue(builder, member.ValueType, $"{value}.{FieldAccess(member.Field.Name)}", ref loopIndex);
                }
                return;
            }
            if (IsList(descriptor))
            {
                var index = loopIndex++;
                var elementType = ListElementType(descriptor);
                var count = CollectionCount(descriptor, value);
                builder.Line($"if ({value} == null)");
                builder.Line("    writer.WriteInt32(-1);");
                builder.Line("else");
                builder.Open("");
                builder.Line($"RuntimePatchGeneratedValueCodec.RequireCollectionCountForWrite({count});");
                builder.Line($"writer.WriteInt32({count});");
                builder.Open($"for (var itemIndex{index} = 0; itemIndex{index} < {count}; itemIndex{index}++)");
                EmitWriteValue(builder, elementType, $"{value}[itemIndex{index}]", ref loopIndex);
                builder.Close();
                builder.Close();
                return;
            }
            builder.Line(WriteStatement(descriptor, value));
        }

        private static void EmitReadAssignments(
            RuntimePatchSourceBuilder builder,
            RuntimePatchGeneratedTypeDescriptor descriptor,
            string target,
            ref int temporaryIndex)
        {
            if (descriptor.Kind == RuntimePatchGeneratedValueKind.Struct)
            {
                if (descriptor.Members.Any(member => member.Field.IsInitOnly))
                {
                    var constructorMembers = RuntimePatchReadonlyStructConstruction.RequireConstructor(descriptor);
                    var memberValues = new string[descriptor.Members.Count];
                    for (var memberIndex = 0; memberIndex < descriptor.Members.Count; memberIndex++)
                    {
                        var member = descriptor.Members[memberIndex];
                        var value = $"member{temporaryIndex++}";
                        memberValues[memberIndex] = value;
                        builder.Line($"var {value} = default({TypeName(member.ValueType.RuntimeType)});");
                        EmitReadAssignments(builder, member.ValueType, value, ref temporaryIndex);
                    }
                    var arguments = constructorMembers.Select(memberIndex => memberValues[memberIndex]);
                    builder.Line($"{target} = new {TypeName(descriptor.RuntimeType)}({string.Join(", ", arguments)});");
                    return;
                }
                for (var i = 0; i < descriptor.Members.Count; i++)
                {
                    var member = descriptor.Members[i];
                    EmitReadAssignments(builder, member.ValueType, $"{target}.{FieldAccess(member.Field.Name)}", ref temporaryIndex);
                }
                return;
            }
            if (IsList(descriptor))
            {
                var index = temporaryIndex++;
                var elementType = ListElementType(descriptor);
                builder.Line($"var count{index} = RuntimePatchGeneratedValueCodec.ReadCollectionCount(reader, {MinimumCanonicalBytes(elementType)});");
                builder.Line($"if (count{index} < 0)");
                builder.Line($"    {target} = null;");
                builder.Line("else");
                builder.Open("");
                builder.Line($"var list{index} = {CollectionAllocation(descriptor, $"count{index}")};");
                builder.Open($"for (var itemIndex{index} = 0; itemIndex{index} < count{index}; itemIndex{index}++)");
                builder.Line($"var item{index} = default({TypeName(elementType.RuntimeType)});");
                EmitReadAssignments(builder, elementType, $"item{index}", ref temporaryIndex);
                builder.Line(CollectionItemAssignment(descriptor, index));
                builder.Close();
                builder.Line($"{target} = list{index};");
                builder.Close();
                return;
            }
            builder.Line($"{target} = {ReadExpression(descriptor)};");
        }

        private static void EmitCloneAssignments(
            RuntimePatchSourceBuilder builder,
            RuntimePatchGeneratedTypeDescriptor descriptor,
            string target,
            string source,
            ref int temporaryIndex)
        {
            if (descriptor.Kind == RuntimePatchGeneratedValueKind.Struct)
            {
                if (RuntimePatchReadonlyStructConstruction.CanCopyIdentity(descriptor))
                {
                    builder.Line($"{target} = {source};");
                    return;
                }
                if (descriptor.Members.Any(member => member.Field.IsInitOnly))
                {
                    var constructorMembers = RuntimePatchReadonlyStructConstruction.RequireConstructor(descriptor);
                    var memberValues = new string[descriptor.Members.Count];
                    for (var memberIndex = 0; memberIndex < descriptor.Members.Count; memberIndex++)
                    {
                        var member = descriptor.Members[memberIndex];
                        var value = $"member{temporaryIndex++}";
                        memberValues[memberIndex] = value;
                        builder.Line($"var {value} = default({TypeName(member.ValueType.RuntimeType)});");
                        EmitCloneAssignments(builder, member.ValueType, value, $"{source}.{FieldAccess(member.Field.Name)}", ref temporaryIndex);
                    }
                    var arguments = constructorMembers.Select(memberIndex => memberValues[memberIndex]);
                    builder.Line($"{target} = new {TypeName(descriptor.RuntimeType)}({string.Join(", ", arguments)});");
                    return;
                }
                for (var i = 0; i < descriptor.Members.Count; i++)
                {
                    var member = descriptor.Members[i];
                    EmitCloneAssignments(
                        builder,
                        member.ValueType,
                        $"{target}.{FieldAccess(member.Field.Name)}",
                        $"{source}.{FieldAccess(member.Field.Name)}",
                        ref temporaryIndex);
                }
                return;
            }
            if (IsList(descriptor))
            {
                var index = temporaryIndex++;
                var elementType = ListElementType(descriptor);
                var count = CollectionCount(descriptor, source);
                builder.Line($"if ({source} == null)");
                builder.Line($"    {target} = null;");
                builder.Line("else");
                builder.Open("");
                builder.Line($"var list{index} = {CollectionAllocation(descriptor, count)};");
                builder.Open($"for (var itemIndex{index} = 0; itemIndex{index} < {count}; itemIndex{index}++)");
                builder.Line($"var item{index} = default({TypeName(elementType.RuntimeType)});");
                EmitCloneAssignments(
                    builder,
                    elementType,
                    $"item{index}",
                    $"{source}[itemIndex{index}]",
                    ref temporaryIndex);
                builder.Line(CollectionItemAssignment(descriptor, index));
                builder.Close();
                builder.Line($"{target} = list{index};");
                builder.Close();
                return;
            }
            if (descriptor.Kind == RuntimePatchGeneratedValueKind.RuntimeObjectPatch)
            {
                builder.Line($"{target} = RuntimePatchGeneratedValueCodec.CloneRuntimeObjectPatch({source});");
                return;
            }
            builder.Line($"{target} = {source};");
        }

        private static void EmitEqualityChecks(
            RuntimePatchSourceBuilder builder,
            RuntimePatchGeneratedTypeDescriptor descriptor,
            string first,
            string second,
            ref int temporaryIndex)
        {
            if (descriptor.Kind == RuntimePatchGeneratedValueKind.Struct)
            {
                for (var i = 0; i < descriptor.Members.Count; i++)
                {
                    var member = descriptor.Members[i];
                    EmitEqualityChecks(
                        builder,
                        member.ValueType,
                        $"{first}.{FieldAccess(member.Field.Name)}",
                        $"{second}.{FieldAccess(member.Field.Name)}",
                        ref temporaryIndex);
                }
                return;
            }
            if (IsList(descriptor))
            {
                var index = temporaryIndex++;
                var elementType = ListElementType(descriptor);
                var firstCount = CollectionCount(descriptor, first);
                var secondCount = CollectionCount(descriptor, second);
                builder.Open($"if (!ReferenceEquals({first}, {second}))");
                builder.Line($"if ({first} == null || {second} == null || {firstCount} != {secondCount})");
                builder.Line("    return false;");
                builder.Open($"for (var itemIndex{index} = 0; itemIndex{index} < {firstCount}; itemIndex{index}++)");
                EmitEqualityChecks(
                    builder,
                    elementType,
                    $"{first}[itemIndex{index}]",
                    $"{second}[itemIndex{index}]",
                    ref temporaryIndex);
                builder.Close();
                builder.Close();
                return;
            }

            string equalExpression;
            switch (descriptor.Kind)
            {
                case RuntimePatchGeneratedValueKind.String:
                    equalExpression = $"string.Equals({first}, {second}, StringComparison.Ordinal)";
                    break;
                case RuntimePatchGeneratedValueKind.Single:
                case RuntimePatchGeneratedValueKind.Double:
                case RuntimePatchGeneratedValueKind.Int2:
                case RuntimePatchGeneratedValueKind.Float2:
                case RuntimePatchGeneratedValueKind.Vector2Int:
                case RuntimePatchGeneratedValueKind.Hash128:
                    equalExpression = $"{first}.Equals({second})";
                    break;
                case RuntimePatchGeneratedValueKind.RuntimeInstance:
                    equalExpression = $"context.RuntimeInstancesEqual({first}, {second})";
                    break;
                case RuntimePatchGeneratedValueKind.RuntimeObjectPatch:
                    equalExpression =
                        $"RuntimePatchGeneratedValueCodec.RuntimeObjectPatchesEqual({first}, {second})";
                    break;
                default:
                    equalExpression = $"{first} == {second}";
                    break;
            }
            builder.Line($"if (!({equalExpression}))");
            builder.Line("    return false;");
        }

        private static bool IsList(RuntimePatchGeneratedTypeDescriptor descriptor)
        {
            return descriptor.Kind == RuntimePatchGeneratedValueKind.List
                   || descriptor.Kind == RuntimePatchGeneratedValueKind.Array
                   || descriptor.Kind == RuntimePatchGeneratedValueKind.ListVector2Int;
        }

        private static string CollectionCount(RuntimePatchGeneratedTypeDescriptor descriptor, string value) => $"{value}.{(descriptor.Kind == RuntimePatchGeneratedValueKind.Array ? "Length" : "Count")}";

        private static string CollectionAllocation(RuntimePatchGeneratedTypeDescriptor descriptor, string count) => descriptor.Kind == RuntimePatchGeneratedValueKind.Array ? $"new {TypeName(descriptor.ElementType.RuntimeType)}[{count}]" : $"new {TypeName(descriptor.RuntimeType)}({count})";

        private static string CollectionItemAssignment(RuntimePatchGeneratedTypeDescriptor descriptor, int index) => descriptor.Kind == RuntimePatchGeneratedValueKind.Array ? $"list{index}[itemIndex{index}] = item{index};" : $"list{index}.Add(item{index});";

        private static RuntimePatchGeneratedTypeDescriptor ListElementType(
            RuntimePatchGeneratedTypeDescriptor descriptor)
        {
            if (descriptor.Kind == RuntimePatchGeneratedValueKind.List || descriptor.Kind == RuntimePatchGeneratedValueKind.Array)
            {
                return descriptor.ElementType
                       ?? throw new InvalidOperationException(
                           $"Generated list descriptor '{descriptor.RuntimeType}' has no element type.");
            }
            if (descriptor.Kind == RuntimePatchGeneratedValueKind.ListVector2Int)
            {
                return new RuntimePatchGeneratedTypeDescriptor
                {
                    RuntimeType = typeof(Vector2Int),
                    Kind = RuntimePatchGeneratedValueKind.Vector2Int,
                };
            }
            throw new InvalidOperationException($"Generated patch value '{descriptor.Kind}' is not a list.");
        }

        private static string WriteStatement(RuntimePatchGeneratedTypeDescriptor descriptor, string value)
        {
            switch (descriptor.Kind)
            {
                case RuntimePatchGeneratedValueKind.Boolean: return $"writer.WriteBoolean({value});";
                case RuntimePatchGeneratedValueKind.Byte: return $"writer.WriteByte({value});";
                case RuntimePatchGeneratedValueKind.SByte: return $"writer.WriteByte(unchecked((byte){value}));";
                case RuntimePatchGeneratedValueKind.Int16: return $"writer.WriteInt32({value});";
                case RuntimePatchGeneratedValueKind.UInt16: return $"writer.WriteUInt32({value});";
                case RuntimePatchGeneratedValueKind.Int32: return $"writer.WriteInt32({value});";
                case RuntimePatchGeneratedValueKind.UInt32: return $"writer.WriteUInt32({value});";
                case RuntimePatchGeneratedValueKind.Int64: return $"writer.WriteInt64({value});";
                case RuntimePatchGeneratedValueKind.UInt64: return $"writer.WriteUInt64({value});";
                case RuntimePatchGeneratedValueKind.Single: return $"writer.WriteSingle({value});";
                case RuntimePatchGeneratedValueKind.Double: return $"writer.WriteDouble({value});";
                case RuntimePatchGeneratedValueKind.String: return $"writer.WriteString({value});";
                case RuntimePatchGeneratedValueKind.Int2:
                    return $"writer.WriteInt32({value}.x); writer.WriteInt32({value}.y);";
                case RuntimePatchGeneratedValueKind.Float2:
                    return $"writer.WriteSingle({value}.x); writer.WriteSingle({value}.y);";
                case RuntimePatchGeneratedValueKind.Vector2Int:
                    return $"writer.WriteInt32({value}.x); writer.WriteInt32({value}.y);";
                case RuntimePatchGeneratedValueKind.RuntimeInstance:
                    return $"context.WriteRuntimeInstance(writer, {value});";
                case RuntimePatchGeneratedValueKind.Hash128:
                    return $"writer.WriteHash128({value});";
                case RuntimePatchGeneratedValueKind.RuntimeObjectPatch:
                    return $"RuntimePatchGeneratedValueCodec.WriteRuntimeObjectPatch(writer, {value});";
                case RuntimePatchGeneratedValueKind.Enum:
                    return WriteEnumStatement(descriptor.EnumUnderlyingType, value);
                default:
                    throw new InvalidOperationException($"Cannot emit scalar write for {descriptor.Kind}.");
            }
        }

        private static int MinimumCanonicalBytes(RuntimePatchGeneratedTypeDescriptor descriptor)
        {
            switch (descriptor.Kind)
            {
                case RuntimePatchGeneratedValueKind.Boolean:
                case RuntimePatchGeneratedValueKind.Byte:
                case RuntimePatchGeneratedValueKind.SByte:
                case RuntimePatchGeneratedValueKind.RuntimeInstance:
                case RuntimePatchGeneratedValueKind.RuntimeObjectPatch:
                    return 1;
                case RuntimePatchGeneratedValueKind.Int16:
                case RuntimePatchGeneratedValueKind.UInt16:
                case RuntimePatchGeneratedValueKind.Int32:
                case RuntimePatchGeneratedValueKind.UInt32:
                case RuntimePatchGeneratedValueKind.Single:
                case RuntimePatchGeneratedValueKind.String:
                case RuntimePatchGeneratedValueKind.ListVector2Int:
                case RuntimePatchGeneratedValueKind.List:
                case RuntimePatchGeneratedValueKind.Array:
                    return 4;
                case RuntimePatchGeneratedValueKind.Int64:
                case RuntimePatchGeneratedValueKind.UInt64:
                case RuntimePatchGeneratedValueKind.Double:
                case RuntimePatchGeneratedValueKind.Int2:
                case RuntimePatchGeneratedValueKind.Float2:
                case RuntimePatchGeneratedValueKind.Vector2Int:
                    return 8;
                case RuntimePatchGeneratedValueKind.Hash128:
                    return 36;
                case RuntimePatchGeneratedValueKind.Enum:
                    if (descriptor.EnumUnderlyingType == typeof(byte) || descriptor.EnumUnderlyingType == typeof(sbyte))
                        return 1;
                    return descriptor.EnumUnderlyingType == typeof(long) || descriptor.EnumUnderlyingType == typeof(ulong) ? 8 : 4;
                case RuntimePatchGeneratedValueKind.Struct:
                    var bytes = 0;
                    foreach (var member in descriptor.Members)
                    {
                        bytes = checked(bytes + MinimumCanonicalBytes(member.ValueType));
                    }
                    return bytes;
                default:
                    throw new InvalidOperationException($"Cannot determine the canonical lower bound for {descriptor.Kind}.");
            }
        }

        private static string ReadExpression(RuntimePatchGeneratedTypeDescriptor descriptor)
        {
            switch (descriptor.Kind)
            {
                case RuntimePatchGeneratedValueKind.Boolean: return "reader.ReadBoolean()";
                case RuntimePatchGeneratedValueKind.Byte: return "reader.ReadByte()";
                case RuntimePatchGeneratedValueKind.SByte: return "unchecked((sbyte)reader.ReadByte())";
                case RuntimePatchGeneratedValueKind.Int16: return "checked((short)reader.ReadInt32())";
                case RuntimePatchGeneratedValueKind.UInt16: return "checked((ushort)reader.ReadUInt32())";
                case RuntimePatchGeneratedValueKind.Int32: return "reader.ReadInt32()";
                case RuntimePatchGeneratedValueKind.UInt32: return "reader.ReadUInt32()";
                case RuntimePatchGeneratedValueKind.Int64: return "reader.ReadInt64()";
                case RuntimePatchGeneratedValueKind.UInt64: return "reader.ReadUInt64()";
                case RuntimePatchGeneratedValueKind.Single: return "reader.ReadSingle()";
                case RuntimePatchGeneratedValueKind.Double: return "reader.ReadDouble()";
                case RuntimePatchGeneratedValueKind.String: return "reader.ReadString()";
                case RuntimePatchGeneratedValueKind.Int2:
                    return "new global::Unity.Mathematics.int2(reader.ReadInt32(), reader.ReadInt32())";
                case RuntimePatchGeneratedValueKind.Float2:
                    return "new global::Unity.Mathematics.float2(reader.ReadSingle(), reader.ReadSingle())";
                case RuntimePatchGeneratedValueKind.Vector2Int:
                    return "new global::UnityEngine.Vector2Int(reader.ReadInt32(), reader.ReadInt32())";
                case RuntimePatchGeneratedValueKind.RuntimeInstance:
                    return "context.ReadRuntimeInstance(reader)";
                case RuntimePatchGeneratedValueKind.Hash128:
                    return "RuntimePatchGeneratedValueCodec.ReadHash128(reader)";
                case RuntimePatchGeneratedValueKind.RuntimeObjectPatch:
                    return "RuntimePatchGeneratedValueCodec.ReadRuntimeObjectPatch(reader)";
                case RuntimePatchGeneratedValueKind.Enum:
                    return $"({TypeName(descriptor.RuntimeType)})({ReadUnderlyingExpression(descriptor.EnumUnderlyingType)})";
                default:
                    throw new InvalidOperationException($"Cannot emit scalar read for {descriptor.Kind}.");
            }
        }

        private static string EqualityExpression(
            RuntimePatchGeneratedTypeDescriptor descriptor,
            string first,
            string second)
        {
            if (descriptor.Kind == RuntimePatchGeneratedValueKind.Struct)
            {
                var parts = new List<string>();
                for (var i = 0; i < descriptor.Members.Count; i++)
                {
                    var member = descriptor.Members[i];
                    parts.Add(EqualityExpression(
                        member.ValueType,
                        $"{first}.{FieldAccess(member.Field.Name)}",
                        $"{second}.{FieldAccess(member.Field.Name)}"));
                }
                return parts.Count == 0 ? "true" : $"({string.Join(" && ", parts)})";
            }
            switch (descriptor.Kind)
            {
                case RuntimePatchGeneratedValueKind.String:
                    return $"string.Equals({first}, {second}, StringComparison.Ordinal)";
                case RuntimePatchGeneratedValueKind.Single:
                case RuntimePatchGeneratedValueKind.Double:
                case RuntimePatchGeneratedValueKind.Int2:
                case RuntimePatchGeneratedValueKind.Float2:
                case RuntimePatchGeneratedValueKind.Vector2Int:
                case RuntimePatchGeneratedValueKind.Hash128:
                    return $"{first}.Equals({second})";
                case RuntimePatchGeneratedValueKind.RuntimeInstance:
                    return $"context.RuntimeInstancesEqual({first}, {second})";
                case RuntimePatchGeneratedValueKind.RuntimeObjectPatch:
                    return $"RuntimePatchGeneratedValueCodec.RuntimeObjectPatchesEqual({first}, {second})";
                case RuntimePatchGeneratedValueKind.ListVector2Int:
                case RuntimePatchGeneratedValueKind.List:
                case RuntimePatchGeneratedValueKind.Array:
                    throw new InvalidOperationException("List equality requires an explicit generated loop.");
                default:
                    return $"{first} == {second}";
            }
        }

        private static string WriteEnumStatement(Type underlyingType, string value)
        {
            var cast = $"({TypeName(underlyingType)}){value}";
            if (underlyingType == typeof(byte)) return $"writer.WriteByte({cast});";
            if (underlyingType == typeof(sbyte)) return $"writer.WriteByte(unchecked((byte){cast}));";
            if (underlyingType == typeof(short)) return $"writer.WriteInt32({cast});";
            if (underlyingType == typeof(ushort)) return $"writer.WriteUInt32({cast});";
            if (underlyingType == typeof(int)) return $"writer.WriteInt32({cast});";
            if (underlyingType == typeof(uint)) return $"writer.WriteUInt32({cast});";
            if (underlyingType == typeof(long)) return $"writer.WriteInt64({cast});";
            if (underlyingType == typeof(ulong)) return $"writer.WriteUInt64({cast});";
            throw new InvalidOperationException($"Unsupported enum underlying type '{underlyingType.FullName}'.");
        }

        private static string ReadUnderlyingExpression(Type underlyingType)
        {
            if (underlyingType == typeof(byte)) return "reader.ReadByte()";
            if (underlyingType == typeof(sbyte)) return "unchecked((sbyte)reader.ReadByte())";
            if (underlyingType == typeof(short)) return "checked((short)reader.ReadInt32())";
            if (underlyingType == typeof(ushort)) return "checked((ushort)reader.ReadUInt32())";
            if (underlyingType == typeof(int)) return "reader.ReadInt32()";
            if (underlyingType == typeof(uint)) return "reader.ReadUInt32()";
            if (underlyingType == typeof(long)) return "reader.ReadInt64()";
            if (underlyingType == typeof(ulong)) return "reader.ReadUInt64()";
            throw new InvalidOperationException($"Unsupported enum underlying type '{underlyingType.FullName}'.");
        }

        private static string TypeName(Type type)
        {
            if (type == null)
                throw new ArgumentNullException(nameof(type));
            if (type.IsArray)
                return TypeName(type.GetElementType()) + "[]";
            if (type == typeof(List<Vector2Int>))
                return "global::System.Collections.Generic.List<global::UnityEngine.Vector2Int>";
            if (type.IsGenericType)
            {
                var definition = type.GetGenericTypeDefinition();
                var definitionName = definition.FullName;
                if (string.IsNullOrWhiteSpace(definitionName))
                    throw new InvalidOperationException($"Runtime patch generic type '{type}' has no full name.");
                var tick = definitionName.IndexOf('`');
                if (tick >= 0)
                    definitionName = definitionName.Substring(0, tick);
                var arguments = type.GetGenericArguments();
                var argumentNames = new string[arguments.Length];
                for (var i = 0; i < arguments.Length; i++)
                    argumentNames[i] = TypeName(arguments[i]);
                return $"global::{definitionName.Replace('+', '.')}<{string.Join(", ", argumentNames)}>";
            }
            var name = type.FullName;
            if (string.IsNullOrWhiteSpace(name))
                throw new InvalidOperationException($"Runtime patch type '{type}' has no full name.");
            return "global::" + name.Replace('+', '.');
        }

        private static void ValidateReadonlyConstructors(RuntimePatchGeneratedTypeDescriptor descriptor)
        {
            if (descriptor.Kind == RuntimePatchGeneratedValueKind.Struct)
            {
                if (descriptor.Members.Any(member => member.Field.IsInitOnly))
                    RuntimePatchReadonlyStructConstruction.RequireConstructor(descriptor);
                foreach (var member in descriptor.Members)
                {
                    ValidateReadonlyConstructors(member.ValueType);
                }
            }
            if (descriptor.ElementType != null)
                ValidateReadonlyConstructors(descriptor.ElementType);
        }

        private static string CodecClassName(RuntimePatchGeneratedComponentDescriptor component)
        {
            return $"RuntimePatchCodec_{component.Schema.ComponentTypeId}";
        }

        private static string FieldIdConstant(RuntimePatchGeneratedFieldDescriptor field)
        {
            return $"FIELD_{field.Schema.FieldId}_ID";
        }

        private static string FieldAccess(string fieldName)
        {
            return "@" + fieldName;
        }

        private static string Quote(string value)
        {
            if (value == null)
                return "null";
            var builder = new StringBuilder(value.Length + 2);
            builder.Append('"');
            for (var i = 0; i < value.Length; i++)
            {
                switch (value[i])
                {
                    case '\\': builder.Append("\\\\"); break;
                    case '"': builder.Append("\\\""); break;
                    case '\r': builder.Append("\\r"); break;
                    case '\n': builder.Append("\\n"); break;
                    case '\t': builder.Append("\\t"); break;
                    default:
                        if (char.IsControl(value[i]))
                            builder.Append("\\u").Append(((int)value[i]).ToString("x4"));
                        else
                            builder.Append(value[i]);
                        break;
                }
            }
            builder.Append('"');
            return builder.ToString();
        }

    }
}
