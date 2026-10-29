using System;
using System.Collections.Generic;
using DingoGameObjectsCMS.RuntimeObjects.Objects;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;
using DingoGameObjectsCMS.RuntimeObjects.Replay;

namespace DingoGameObjectsCMS.RuntimeObjects.Commands
{
    public readonly struct RuntimeCommandSchemaDescriptor
    {
        public readonly uint TypeId;
        public readonly int Version;
        public readonly string LayoutHash;
        public readonly int MaximumCanonicalBytes;
        public int PayloadLimit => MaximumCanonicalBytes < 0 ? RuntimeCommandSchemaRegistry.MAX_COMMAND_PAYLOAD_BYTES : Math.Max(1, Math.Min(MaximumCanonicalBytes, RuntimeCommandSchemaRegistry.MAX_COMMAND_PAYLOAD_BYTES));

        public RuntimeCommandSchemaDescriptor(uint typeId, int version, string layoutHash, int maximumCanonicalBytes = -1)
        {
            if (typeId == 0)
                throw new ArgumentOutOfRangeException(nameof(typeId));
            if (version <= 0)
                throw new ArgumentOutOfRangeException(nameof(version));
            if (!RuntimeReplayHash.IsSha256Hex(layoutHash))
                throw new ArgumentException("A command schema requires a SHA-256 layout hash.", nameof(layoutHash));
            if (maximumCanonicalBytes < -1)
                throw new ArgumentOutOfRangeException(nameof(maximumCanonicalBytes));
            TypeId = typeId;
            Version = version;
            LayoutHash = layoutHash.ToLowerInvariant();
            MaximumCanonicalBytes = maximumCanonicalBytes;
        }
    }

    public readonly struct RuntimeCommandSchemaEntry
    {
        public readonly Type ComponentType;
        public readonly RuntimeCommandSchemaDescriptor Descriptor;
        public RuntimeCommandSchemaEntry(Type componentType, RuntimeCommandSchemaDescriptor descriptor) { ComponentType = componentType; Descriptor = descriptor; }
    }

    public static class RuntimeCommandSchemaCatalog
    {
        public const uint FORMAT_VERSION = 1;

        public static string CalculateHash(IReadOnlyList<RuntimeCommandSchemaDescriptor> schemas)
        {
            if (schemas == null)
                throw new ArgumentNullException(nameof(schemas));
            var ordered = new RuntimeCommandSchemaDescriptor[schemas.Count];
            for (var i = 0; i < schemas.Count; i++)
            {
                var schema = schemas[i];
                ordered[i] = new RuntimeCommandSchemaDescriptor(schema.TypeId, schema.Version, schema.LayoutHash);
            }
            Array.Sort(ordered, (first, second) => first.TypeId.CompareTo(second.TypeId));
            using var writer = new CanonicalPatchBinaryWriter();
            writer.WriteUInt32(FORMAT_VERSION);
            writer.WriteInt32(ordered.Length);
            for (var i = 0; i < ordered.Length; i++)
            {
                var schema = ordered[i];
                if (i > 0 && ordered[i - 1].TypeId == schema.TypeId)
                    throw new InvalidOperationException($"Command schema id '{schema.TypeId}' is duplicated.");
                writer.WriteUInt32(schema.TypeId);
                writer.WriteInt32(schema.Version);
                writer.WriteString(schema.LayoutHash);
            }
            return RuntimeReplayHash.ToHex(RuntimeReplayHash.CalculateSha256(writer.ToArray()));
        }
    }

    public class RuntimeCommandSchemaRegistry
    {
        public const int MAX_COMMAND_PAYLOAD_BYTES = 32 * 1024;
        private readonly Dictionary<uint, RuntimeComponentPatchCodec> _codecs = new();
        private readonly Dictionary<Type, uint> _typeIds = new();
        private readonly List<RuntimeCommandSchemaDescriptor> _schemas = new();
        private readonly List<RuntimeCommandSchemaEntry> _entries = new();
        private readonly Dictionary<uint, RuntimeCommandSchemaDescriptor> _descriptors = new();
        private readonly List<uint> _reservedTypeIds = new();
        private readonly Dictionary<uint, RuntimeInputConsumptionSchema> _consumptions = new();

        public string CatalogHash { get; private set; }
        public string ConsumptionCatalogHash { get; private set; }
        public int ConsumptionCount => _consumptions.Count;
        public bool IsSealed { get; private set; }
        public int Count => _codecs.Count;
        public IReadOnlyList<RuntimeCommandSchemaEntry> Entries => _entries.AsReadOnly();
        public IReadOnlyList<uint> ReservedTypeIds => _reservedTypeIds.AsReadOnly();

        public static RuntimeCommandSchemaRegistry CreateEmptySealed()
        {
            var registry = new RuntimeCommandSchemaRegistry();
            registry.Seal();
            return registry;
        }

        public void Register(RuntimeComponentPatchCodec codec, int version, string layoutHash, int maximumCanonicalBytes = -1)
        {
            if (IsSealed)
                throw new InvalidOperationException("A sealed command schema registry cannot change.");
            if (codec == null)
                throw new ArgumentNullException(nameof(codec));
            var type = codec.ComponentRuntimeType;
            if (type == null || type.IsAbstract || !typeof(GameRuntimeComponent).IsAssignableFrom(type) || !typeof(ICommandLogic).IsAssignableFrom(type))
                throw new ArgumentException("A command codec requires a concrete ICommandLogic runtime component.", nameof(codec));
            var schema = new RuntimeCommandSchemaDescriptor(codec.ComponentTypeId, version, layoutHash, maximumCanonicalBytes);
            if (_codecs.ContainsKey(schema.TypeId) || _reservedTypeIds.Contains(schema.TypeId))
                throw new InvalidOperationException($"Command schema id '{schema.TypeId}' is already registered.");
            if (_typeIds.ContainsKey(type))
                throw new InvalidOperationException($"Command component '{type.FullName}' is already registered.");
            _codecs.Add(schema.TypeId, codec);
            _typeIds.Add(type, schema.TypeId);
            _schemas.Add(schema);
            _entries.Add(new RuntimeCommandSchemaEntry(type, schema));
            _descriptors.Add(schema.TypeId, schema);
        }

        public void Reserve(uint typeId)
        {
            if (IsSealed)
                throw new InvalidOperationException("A sealed command schema registry cannot change.");
            if (typeId == 0 || _codecs.ContainsKey(typeId) || _reservedTypeIds.Contains(typeId))
                throw new InvalidOperationException($"Reserved command schema id '{typeId}' is invalid or already allocated.");
            _reservedTypeIds.Add(typeId);
        }

        public void RegisterConsumption(RuntimeInputConsumptionSchema consumption)
        {
            if (IsSealed)
                throw new InvalidOperationException("A sealed command schema registry cannot change.");
            if (consumption == null)
                throw new ArgumentNullException(nameof(consumption));
            if (!_descriptors.TryGetValue(consumption.TypeId, out var command) || command.Version != consumption.CommandVersion || !string.Equals(command.LayoutHash, consumption.CommandLayoutHash, StringComparison.Ordinal))
                throw new ArgumentException("Input consumption must match an existing exact command schema.", nameof(consumption));
            RuntimeInputConsumptionValidation.Validate(_codecs[consumption.TypeId], consumption);
            if (!_consumptions.TryAdd(consumption.TypeId, consumption))
                throw new InvalidOperationException("Input consumption is already registered for this command schema.");
        }

        public RuntimeInputConsumptionSchema GetConsumption(Type componentType)
        {
            var id = GetTypeId(componentType);
            if (_consumptions.TryGetValue(id, out var consumption))
                return consumption;
            throw new NotSupportedException($"Command component '{componentType.FullName}' has no input consumption schema.");
        }

        public bool TryGetConsumption(uint typeId, out RuntimeInputConsumptionSchema consumption) => _consumptions.TryGetValue(typeId, out consumption);

        public string Seal()
        {
            if (IsSealed)
                return CatalogHash;
            CatalogHash = RuntimeCommandSchemaCatalog.CalculateHash(_schemas);
            ConsumptionCatalogHash = RuntimeInputConsumptionCatalog.CalculateHash(_consumptions.Values);
            IsSealed = true;
            return CatalogHash;
        }

        public bool Contains(Type componentType)
        {
            if (componentType == null)
                throw new ArgumentNullException(nameof(componentType));
            return _typeIds.ContainsKey(componentType);
        }

        public uint GetTypeId(Type componentType)
        {
            if (componentType == null)
                throw new ArgumentNullException(nameof(componentType));
            if (_typeIds.TryGetValue(componentType, out var typeId))
                return typeId;
            throw new NotSupportedException($"Command component '{componentType.FullName}' has no registered schema.");
        }

        public int GetPayloadLimit(Type componentType) => GetPayloadLimit(GetTypeId(componentType));

        public int GetPayloadLimit(uint typeId)
        {
            if (_descriptors.TryGetValue(typeId, out var descriptor))
                return descriptor.PayloadLimit;
            throw new NotSupportedException($"Command schema id '{typeId}' is not registered.");
        }

        public int GetMaximumCanonicalBytes(Type componentType) => _descriptors[GetTypeId(componentType)].MaximumCanonicalBytes;

        public byte[] Encode(GameRuntimeCommand command, RuntimePatchCodecContext context, out uint commandTypeId)
        {
            RequireSealed();
            if (command == null)
                throw new ArgumentNullException(nameof(command));
            if (context == null)
                throw new ArgumentNullException(nameof(context));
            if (command.Components.Count != 1 || command.Components[0] is not ICommandLogic)
                throw new NotSupportedException("A network command requires exactly one registered ICommandLogic component.");
            var component = command.Components[0];
            commandTypeId = GetTypeId(component.GetType());
            var payload = _codecs[commandTypeId].EncodeCanonical(component, context);
            if (payload.Length > GetPayloadLimit(commandTypeId))
                throw new InvalidOperationException($"Command schema id '{commandTypeId}' exceeds its generated payload budget.");
            return payload;
        }

        public GameRuntimeCommand Decode(uint commandTypeId, byte[] payload, RuntimePatchCodecContext context)
        {
            RequireSealed();
            if (payload == null)
                throw new ArgumentNullException(nameof(payload));
            if (context == null)
                throw new ArgumentNullException(nameof(context));
            if (!_codecs.TryGetValue(commandTypeId, out var codec))
                throw new NotSupportedException($"Command schema id '{commandTypeId}' is not registered.");
            if (payload.Length > GetPayloadLimit(commandTypeId))
                throw new FormatException($"Command schema id '{commandTypeId}' exceeds its generated payload budget.");
            var component = codec.DecodeCanonical(payload, context);
            if (component == null || component.GetType() != codec.ComponentRuntimeType || component is not ICommandLogic)
                throw new InvalidOperationException($"Command codec '{commandTypeId}' returned a different component type.");
            var command = new GameRuntimeCommand();
            command.AddOrReplace(component);
            return command;
        }

        private void RequireSealed()
        {
            if (!IsSealed)
                throw new InvalidOperationException("Command schema registration must be sealed before encoding or decoding.");
        }
    }
}
