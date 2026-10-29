using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using DingoGameObjectsCMS.RuntimeObjects.Commands;
using DingoGameObjectsCMS.RuntimeObjects.Objects;

namespace DingoGameObjectsCMS.Editor
{
    public class RuntimeInputConsumptionGroupDeclaration
    {
        public readonly RuntimeInputConsumptionKind Kind;
        public readonly IReadOnlyList<IReadOnlyList<FieldInfo>> Fields;

        public RuntimeInputConsumptionGroupDeclaration(RuntimeInputConsumptionKind kind, IEnumerable<IReadOnlyList<FieldInfo>> fields)
        {
            if (!Enum.IsDefined(typeof(RuntimeInputConsumptionKind), kind))
                throw new ArgumentOutOfRangeException(nameof(kind));
            Kind = kind;
            Fields = RuntimeInputConsumptionDeclaration.OwnFields(fields);
            if (Fields.Count == 0 && kind == RuntimeInputConsumptionKind.Continuous)
                throw new ArgumentException("Continuous input state requires fields.", nameof(fields));
        }
    }

    /// <summary>Frozen Editor-only field selections. Runtime output contains numeric paths, never expressions.</summary>
    public class RuntimeInputConsumptionDeclaration
    {
        public readonly Type ComponentType;
        public readonly IReadOnlyList<IReadOnlyList<FieldInfo>> SharedFields;
        public readonly IReadOnlyList<RuntimeInputConsumptionGroupDeclaration> Groups;

        public RuntimeInputConsumptionDeclaration(Type componentType, IEnumerable<IReadOnlyList<FieldInfo>> sharedFields, IEnumerable<RuntimeInputConsumptionGroupDeclaration> groups)
        {
            ComponentType = componentType ?? throw new ArgumentNullException(nameof(componentType));
            SharedFields = OwnFields(sharedFields);
            var ownedGroups = groups?.ToArray() ?? throw new ArgumentNullException(nameof(groups));
            if (ownedGroups.Length == 0 || ownedGroups.Any(value => value == null))
                throw new ArgumentException("Input consumption requires executable groups.", nameof(groups));
            Groups = Array.AsReadOnly(ownedGroups);
        }

        public RuntimeInputConsumptionSchema Resolve(RuntimePatchGeneratedComponentDescriptor component, uint typeId, int version, string layoutHash)
        {
            if (component == null || component.RuntimeType != ComponentType)
                throw new ArgumentException("Input consumption must use its exact command component schema.", nameof(component));
            var shared = SharedFields.Select(value => ResolvePath(component, value)).ToArray();
            var groups = Groups.Select(value => new RuntimeInputUnitSchema(1, value.Kind, value.Fields.Select(field => ResolvePath(component, field)).ToArray())).ToArray();
            Array.Sort(groups, CompareGroups);
            var units = groups.Select((value, index) => new RuntimeInputUnitSchema((uint)index + 1, value.Kind, value.Fields.ToArray())).ToArray();
            var schema = new RuntimeInputConsumptionSchema(typeId, version, layoutHash, shared, units);
            var selected = schema.SharedFields.Concat(schema.Units.SelectMany(value => value.Fields)).ToArray();
            foreach (var leaf in Leaves(component))
            {
                if (!selected.Any(value => RuntimeInputFieldPath.Overlaps(value, leaf)))
                    throw new InvalidOperationException($"Input consumption leaves a serialized field of '{ComponentType.FullName}' without shared or executable semantics.");
            }
            return schema;
        }

        public static IReadOnlyList<IReadOnlyList<FieldInfo>> OwnFields(IEnumerable<IReadOnlyList<FieldInfo>> fields)
        {
            if (fields == null)
                throw new ArgumentNullException(nameof(fields));
            var owned = fields.Select(value => value == null || value.Count == 0 || value.Any(field => field == null) ? throw new ArgumentException("Input selection requires a valid field path.", nameof(fields)) : (IReadOnlyList<FieldInfo>)Array.AsReadOnly(value.ToArray())).ToArray();
            return Array.AsReadOnly(owned);
        }

        private static RuntimeInputFieldPath ResolvePath(RuntimePatchGeneratedComponentDescriptor component, IReadOnlyList<FieldInfo> fields)
        {
            var rootIndex = component.Fields.FindIndex(value => value.Field.Equals(fields[0]));
            if (rootIndex < 0)
                throw new InvalidOperationException($"Input field '{fields[0].Name}' is not part of the command's serialized schema.");
            var path = new uint[fields.Count];
            path[0] = (uint)component.Fields[rootIndex].Schema.FieldId;
            var current = component.Fields[rootIndex].ValueType;
            for (var i = 1; i < fields.Count; i++)
            {
                if (current.Kind != RuntimePatchGeneratedValueKind.Struct)
                    throw new InvalidOperationException("Input field paths may descend through serialized value structs; collections are atomic values.");
                var memberIndex = current.Members.FindIndex(value => value.Field.Equals(fields[i]));
                if (memberIndex < 0)
                    throw new InvalidOperationException($"Input field '{fields[i].Name}' is not part of its serialized value schema.");
                path[i] = (uint)memberIndex;
                current = current.Members[memberIndex].ValueType;
            }
            return new RuntimeInputFieldPath(path);
        }

        private static IEnumerable<RuntimeInputFieldPath> Leaves(RuntimePatchGeneratedComponentDescriptor component)
        {
            foreach (var field in component.Fields)
            {
                foreach (var leaf in Leaves(field.ValueType, new[] { (uint)field.Schema.FieldId }))
                {
                    yield return leaf;
                }
            }
        }

        private static IEnumerable<RuntimeInputFieldPath> Leaves(RuntimePatchGeneratedTypeDescriptor value, uint[] path)
        {
            if (value.Kind != RuntimePatchGeneratedValueKind.Struct)
            {
                yield return new RuntimeInputFieldPath(path);
                yield break;
            }
            for (var i = 0; i < value.Members.Count; i++)
            {
                foreach (var leaf in Leaves(value.Members[i].ValueType, path.Concat(new[] { (uint)i }).ToArray()))
                {
                    yield return leaf;
                }
            }
        }

        private static int CompareGroups(RuntimeInputUnitSchema first, RuntimeInputUnitSchema second)
        {
            var kind = first.Kind.CompareTo(second.Kind);
            if (kind != 0)
                return kind;
            for (var i = 0; i < Math.Min(first.Fields.Count, second.Fields.Count); i++)
            {
                var field = RuntimeInputFieldPath.Compare(first.Fields[i], second.Fields[i]);
                if (field != 0)
                    return field;
            }
            return first.Fields.Count.CompareTo(second.Fields.Count);
        }
    }

    /// <summary>Authoring only: each Continuous/OrderedTransition call declares one indivisible unit.</summary>
    public class RuntimeInputConsumptionDeclaration<T> where T : GameRuntimeComponent, ICommandLogic
    {
        private readonly List<IReadOnlyList<FieldInfo>> _shared = new();
        private readonly List<RuntimeInputConsumptionGroupDeclaration> _groups = new();

        public RuntimeInputConsumptionDeclaration<T> Shared(params Expression<Func<T, object>>[] fields)
        {
            _shared.AddRange(ParseFields(fields));
            return this;
        }

        public RuntimeInputConsumptionDeclaration<T> Continuous(params Expression<Func<T, object>>[] fields) => Add(RuntimeInputConsumptionKind.Continuous, fields);
        public RuntimeInputConsumptionDeclaration<T> OrderedTransition(params Expression<Func<T, object>>[] fields) => Add(RuntimeInputConsumptionKind.OrderedTransition, fields);
        public RuntimeInputConsumptionDeclaration Freeze() => new(typeof(T), _shared, _groups);

        private RuntimeInputConsumptionDeclaration<T> Add(RuntimeInputConsumptionKind kind, Expression<Func<T, object>>[] fields)
        {
            var selected = kind == RuntimeInputConsumptionKind.OrderedTransition && fields != null && fields.Length == 0 ? Array.Empty<IReadOnlyList<FieldInfo>>() : ParseFields(fields);
            _groups.Add(new RuntimeInputConsumptionGroupDeclaration(kind, selected));
            return this;
        }

        private static IReadOnlyList<FieldInfo>[] ParseFields(Expression<Func<T, object>>[] fields)
        {
            if (fields == null || fields.Length == 0 || fields.Any(value => value == null))
                throw new ArgumentException("Input selections require typed field expressions.", nameof(fields));
            return fields.Select(ParseField).ToArray();
        }

        private static IReadOnlyList<FieldInfo> ParseField(Expression<Func<T, object>> expression)
        {
            var current = expression.Body;
            if (current is UnaryExpression conversion && conversion.NodeType == ExpressionType.Convert && conversion.Type == typeof(object) && conversion.Method == null)
                current = conversion.Operand;
            var fields = new List<FieldInfo>();
            while (current is MemberExpression member && member.Member is FieldInfo field && !field.IsStatic)
            {
                fields.Add(field);
                current = member.Expression;
            }
            if (!ReferenceEquals(current, expression.Parameters[0]) || fields.Count == 0)
                throw new ArgumentException("An input selector must reference fields rooted in its command parameter; properties, methods and collection indexing are not selectors.", nameof(expression));
            fields.Reverse();
            return Array.AsReadOnly(fields.ToArray());
        }
    }
}
