using System;
using System.Collections.Generic;
using DingoGameObjectsCMS.RuntimeObjects.DotsState;
using DingoGameObjectsCMS.RuntimeObjects.Objects;
using DingoGameObjectsCMS.RuntimeObjects.Stores;
using Unity.Entities;

namespace DingoGameObjectsCMS.RuntimeObjects.Replay
{
    public interface IRuntimeDotsFactoryTopologyRestorer
    {
        Entity RestoreProduct(RuntimeStore store, EntityManager entityManager, Entity factoryRoot, GameRuntimeObject factory, in RuntimeDotsTopologyRecord product);
    }

    public readonly struct RuntimeDotsTopologyRecord
    {
        public readonly RuntimeDotsStateEntityKey Key;
        public readonly uint DefinitionIndex;
        public readonly byte[] Metadata;

        public RuntimeDotsTopologyRecord(in RuntimeDotsStateEntityKey key, uint definitionIndex, byte[] metadata = null)
        {
            Key = key;
            DefinitionIndex = definitionIndex;
            Metadata = metadata == null ? Array.Empty<byte>() : (byte[])metadata.Clone();
        }
    }

    public readonly struct RuntimeDotsTrackedProjection
    {
        public readonly RuntimeDotsTopologyRecord Topology;
        public readonly Entity Entity;

        public RuntimeDotsTrackedProjection(in RuntimeDotsTopologyRecord topology, Entity entity)
        {
            Topology = topology;
            Entity = entity;
        }
    }

    // The factory/projection owner registers logical products here. Technical graph
    // children and pooled presentation instances are reconstructed by that owner.
    public class RuntimeDotsTopologyRegistry
    {
        private readonly Dictionary<RuntimeDotsStateEntityKey, RuntimeDotsTrackedProjection> _projections = new();
        private readonly Dictionary<Entity, RuntimeDotsStateEntityKey> _keysByEntity = new();
        private readonly HashSet<RuntimeDotsStateEntityKey> _dirty = new();
        private readonly HashSet<RuntimeDotsStateEntityKey> _removed = new();
        private readonly Func<RuntimeDotsTopologyRecord, Entity> _materialize;
        private readonly Action<RuntimeDotsTrackedProjection> _retire;

        public readonly World World;
        public ulong ChangeRevision { get; private set; }
        public int Count => _projections.Count;
        public bool HasChanges => _dirty.Count != 0 || _removed.Count != 0;

        public RuntimeDotsTopologyRegistry(World world, Func<RuntimeDotsTopologyRecord, Entity> materialize, Action<RuntimeDotsTrackedProjection> retire)
        {
            World = world ?? throw new ArgumentNullException(nameof(world));
            _materialize = materialize ?? throw new ArgumentNullException(nameof(materialize));
            _retire = retire ?? throw new ArgumentNullException(nameof(retire));
        }

        public void Track(in RuntimeDotsStateEntityKey key, Entity entity, uint definitionIndex, byte[] metadata = null)
        {
            if (key.StoreId.Length == 0 || key.FactoryId < 0 || definitionIndex == 0 || !World.EntityManager.Exists(entity))
                throw new ArgumentException("A tracked DOTS projection requires a stable key, exact definition and live entity.");
            if (_projections.TryGetValue(key, out var existing) && existing.Entity != entity)
                throw new InvalidOperationException("A stable DOTS product identity is already occupied.");
            if (_keysByEntity.TryGetValue(entity, out var occupied) && occupied != key)
                throw new InvalidOperationException("One entity cannot represent two stable DOTS products.");
            var topology = new RuntimeDotsTopologyRecord(key, definitionIndex, metadata);
            _projections[key] = new RuntimeDotsTrackedProjection(topology, entity);
            _keysByEntity[entity] = key;
            MarkDirty(key);
        }

        public bool TryGet(in RuntimeDotsStateEntityKey key, out RuntimeDotsTrackedProjection projection) => _projections.TryGetValue(key, out projection);

        public void MarkDirty(in RuntimeDotsStateEntityKey key)
        {
            if (!_projections.ContainsKey(key))
                throw new InvalidOperationException("Cannot mark an unregistered DOTS product dirty.");
            _dirty.Add(key);
            _removed.Remove(key);
            ChangeRevision++;
        }

        // Destruction remains owned by the factory. Call this in the same
        // completed barrier as removal, before its stable identity is forgotten.
        public bool Remove(in RuntimeDotsStateEntityKey key)
        {
            if (!_projections.TryGetValue(key, out var projection))
                return false;
            _projections.Remove(key);
            _keysByEntity.Remove(projection.Entity);
            _dirty.Remove(key);
            _removed.Add(key);
            ChangeRevision++;
            return true;
        }

        public IReadOnlyList<RuntimeDotsTrackedProjection> OrderedProjections(bool dirtyOnly = false)
        {
            var result = new List<RuntimeDotsTrackedProjection>(dirtyOnly ? _dirty.Count : _projections.Count);
            if (dirtyOnly)
            {
                foreach (var key in _dirty)
                {
                    result.Add(_projections[key]);
                }
            }
            else
            {
                foreach (var pair in _projections)
                {
                    result.Add(pair.Value);
                }
            }
            result.Sort((left, right) => Compare(left.Topology.Key, right.Topology.Key));
            return result;
        }

        public IReadOnlyList<RuntimeDotsStateEntityKey> OrderedRemovals()
        {
            var result = new List<RuntimeDotsStateEntityKey>(_removed);
            result.Sort(Compare);
            return result;
        }

        public void CommitDirty(ulong capturedRevision)
        {
            if (capturedRevision != ChangeRevision)
                throw new InvalidOperationException("DOTS topology changed during outcome encoding.");
            _dirty.Clear();
            _removed.Clear();
        }

        public RuntimeDotsTrackedProjection Materialize(in RuntimeDotsTopologyRecord topology)
        {
            if (_projections.TryGetValue(topology.Key, out var existing))
            {
                if (existing.Topology.DefinitionIndex != topology.DefinitionIndex || !EqualBytes(existing.Topology.Metadata, topology.Metadata))
                    throw new InvalidOperationException("A live DOTS product cannot change its authored projection definition.");
                return existing;
            }
            var entity = _materialize(topology);
            Track(topology.Key, entity, topology.DefinitionIndex, topology.Metadata);
            return _projections[topology.Key];
        }

        public void Retire(in RuntimeDotsStateEntityKey key)
        {
            if (!_projections.TryGetValue(key, out var projection))
                return;
            _retire(projection);
            Remove(key);
        }

        public static int Compare(RuntimeDotsStateEntityKey left, RuntimeDotsStateEntityKey right)
        {
            var store = left.StoreId.CompareTo(right.StoreId);
            if (store != 0)
                return store;
            var factory = left.FactoryId.CompareTo(right.FactoryId);
            return factory != 0 ? factory : left.ProductId.CompareTo(right.ProductId);
        }

        private static bool EqualBytes(byte[] left, byte[] right)
        {
            if (left.Length != right.Length)
                return false;
            for (var index = 0; index < left.Length; index++)
            {
                if (left[index] != right[index])
                    return false;
            }
            return true;
        }
    }

    public readonly struct RuntimeDotsEncodedRow
    {
        public readonly RuntimeDotsTopologyRecord Topology;
        public readonly byte[] State;

        public RuntimeDotsEncodedRow(in RuntimeDotsTopologyRecord topology, byte[] state)
        {
            Topology = topology;
            State = state;
        }
    }

    public readonly struct RuntimeDotsDeltaSnapshot
    {
        public readonly ulong ChangeRevision;
        public readonly byte[] Payload;

        public RuntimeDotsDeltaSnapshot(ulong changeRevision, byte[] payload)
        {
            ChangeRevision = changeRevision;
            Payload = payload;
        }
    }

    public class RuntimeDotsCheckpointParticipant : IRuntimeReplayCheckpointParticipant, IRuntimeReplayCheckpointPrevalidator, IRuntimeReplayCheckpointSchemaFingerprintContributor
    {
        public const uint DEFAULT_SECTION_ID = 0x00020000;
        public const int MAX_ROWS = 1_000_000;
        public const int MAX_TOPOLOGY_BYTES = 64 * 1024;

        private readonly string _schemaHash;
        private RuntimeDotsTopologyRegistry _topology;
        private readonly Action<EntityManager, Entity, RuntimeReplayCheckpointWriter> _write;
        private readonly Action<RuntimeReplayCheckpointReader> _prevalidate;
        private readonly Action<EntityManager, Entity, RuntimeReplayCheckpointReader> _prevalidateTarget;
        private readonly Action<EntityManager, Entity, RuntimeReplayCheckpointReader> _read;

        public uint SectionId { get; }
        public uint CurrentVersion => 1;
        public RuntimeDotsTopologyRegistry Topology => _topology;

        public void RebindTopology(RuntimeDotsTopologyRegistry topology) => _topology = topology ?? throw new ArgumentNullException(nameof(topology));

        // Bind the generated fixed-order row methods directly. No CLR discovery,
        // component reflection or second authored capability catalog is involved.
        public RuntimeDotsCheckpointParticipant(uint sectionId, string schemaHash, RuntimeDotsTopologyRegistry topology, Action<EntityManager, Entity, RuntimeReplayCheckpointWriter> write, Action<RuntimeReplayCheckpointReader> prevalidate, Action<EntityManager, Entity, RuntimeReplayCheckpointReader> prevalidateTarget, Action<EntityManager, Entity, RuntimeReplayCheckpointReader> read)
        {
            if (!RuntimeReplayHash.IsSha256Hex(schemaHash))
                throw new ArgumentException("A generated DOTS state schema hash is required.", nameof(schemaHash));
            SectionId = sectionId;
            _schemaHash = schemaHash;
            _topology = topology ?? throw new ArgumentNullException(nameof(topology));
            _write = write ?? throw new ArgumentNullException(nameof(write));
            _prevalidate = prevalidate ?? throw new ArgumentNullException(nameof(prevalidate));
            _prevalidateTarget = prevalidateTarget ?? throw new ArgumentNullException(nameof(prevalidateTarget));
            _read = read ?? throw new ArgumentNullException(nameof(read));
        }

        public void Capture(RuntimeReplayCheckpointWriter writer)
        {
            _topology.World.EntityManager.CompleteAllTrackedJobs();
            WriteRows(writer, _topology.OrderedProjections());
        }

        public void Prevalidate(RuntimeReplayCheckpointReader reader) => ReadRows(reader);

        // Restore must be bound to an unpublished store/product cohort. Network
        // staged baselines already restore the Store section before this section.
        public void Restore(RuntimeReplayCheckpointReader reader)
        {
            var rows = ReadRows(reader);
            ApplyRows(rows, null, true);
        }

        public void AppendFingerprint(RuntimeReplayCheckpointWriter writer) => Capture(writer);
        public void AppendCheckpointSchemaFingerprint(RuntimeReplayCheckpointWriter writer) => writer.WriteString(_schemaHash);

        public RuntimeDotsDeltaSnapshot CaptureDirty()
        {
            _topology.World.EntityManager.CompleteAllTrackedJobs();
            var version = _topology.ChangeRevision;
            using var writer = new RuntimeReplayCheckpointWriter(maxBytes: RuntimeReplayCheckpointCodec.MAX_SECTION_BYTES);
            var removals = _topology.OrderedRemovals();
            writer.WriteInt32(removals.Count);
            for (var index = 0; index < removals.Count; index++)
            {
                WriteKey(writer, removals[index]);
            }
            WriteRows(writer, _topology.OrderedProjections(true));
            return new RuntimeDotsDeltaSnapshot(version, writer.ToArray());
        }

        public void ApplyDirty(byte[] payload)
        {
            using var reader = new RuntimeReplayCheckpointReader(payload, RuntimeReplayCheckpointCodec.MAX_SECTION_BYTES);
            var count = ReadCount(reader);
            var removals = new List<RuntimeDotsStateEntityKey>(count);
            for (var index = 0; index < count; index++)
            {
                var key = ReadKey(reader);
                if (index > 0 && RuntimeDotsTopologyRegistry.Compare(removals[index - 1], key) >= 0)
                    throw new FormatException("DOTS removal identities are not strictly ordered.");
                removals.Add(key);
            }
            var rows = ReadRows(reader);
            reader.RequireEnd();
            var removedSet = new HashSet<RuntimeDotsStateEntityKey>(removals);
            for (var index = 0; index < rows.Count; index++)
            {
                if (removedSet.Contains(rows[index].Topology.Key))
                    throw new FormatException("An outcome cannot update and remove the same DOTS product.");
            }
            ApplyRows(rows, removals, false);
        }

        private void WriteRows(RuntimeReplayCheckpointWriter writer, IReadOnlyList<RuntimeDotsTrackedProjection> projections)
        {
            if (projections.Count > MAX_ROWS)
                throw new InvalidOperationException("DOTS checkpoint row count exceeds the supported limit.");
            writer.WriteString(_schemaHash);
            writer.WriteInt32(projections.Count);
            for (var index = 0; index < projections.Count; index++)
            {
                var projection = projections[index];
                WriteKey(writer, projection.Topology.Key);
                writer.WriteUInt32(projection.Topology.DefinitionIndex);
                writer.WriteBytes(projection.Topology.Metadata);
                using var state = new RuntimeReplayCheckpointWriter(maxBytes: RuntimeReplayCheckpointCodec.MAX_SECTION_BYTES);
                _write(_topology.World.EntityManager, projection.Entity, state);
                writer.WriteBytes(state.ToArray());
            }
        }

        private IReadOnlyList<RuntimeDotsEncodedRow> ReadRows(RuntimeReplayCheckpointReader reader)
        {
            if (reader.ReadString(64) != _schemaHash)
                throw new FormatException("DOTS checkpoint schema mismatch.");
            var count = ReadCount(reader);
            var rows = new List<RuntimeDotsEncodedRow>(count);
            for (var index = 0; index < count; index++)
            {
                var key = ReadKey(reader);
                if (index > 0 && RuntimeDotsTopologyRegistry.Compare(rows[index - 1].Topology.Key, key) >= 0)
                    throw new FormatException("DOTS checkpoint identities are not strictly ordered.");
                var definition = reader.ReadUInt32();
                if (definition == 0)
                    throw new FormatException("DOTS topology requires an exact authored definition.");
                var metadata = reader.ReadBytes(MAX_TOPOLOGY_BYTES);
                var state = reader.ReadBytes(RuntimeReplayCheckpointCodec.MAX_SECTION_BYTES);
                if (metadata == null || state == null)
                    throw new FormatException("DOTS checkpoint contains a missing row section.");
                using var valueReader = new RuntimeReplayCheckpointReader(state, RuntimeReplayCheckpointCodec.MAX_SECTION_BYTES);
                _prevalidate(valueReader);
                valueReader.RequireEnd();
                rows.Add(new RuntimeDotsEncodedRow(new RuntimeDotsTopologyRecord(key, definition, metadata), state));
            }
            return rows;
        }

        private void ApplyRows(IReadOnlyList<RuntimeDotsEncodedRow> rows, IReadOnlyList<RuntimeDotsStateEntityKey> removals, bool fullSet)
        {
            var manager = _topology.World.EntityManager;
            manager.CompleteAllTrackedJobs();
            var created = new List<RuntimeDotsStateEntityKey>();
            var targets = new List<RuntimeDotsTrackedProjection>(rows.Count);
            try
            {
                for (var index = 0; index < rows.Count; index++)
                {
                    var existed = _topology.TryGet(rows[index].Topology.Key, out _);
                    targets.Add(_topology.Materialize(rows[index].Topology));
                    if (!existed)
                        created.Add(rows[index].Topology.Key);
                }
                for (var index = 0; index < rows.Count; index++)
                {
                    using var reader = new RuntimeReplayCheckpointReader(rows[index].State, RuntimeReplayCheckpointCodec.MAX_SECTION_BYTES);
                    _prevalidateTarget(manager, targets[index].Entity, reader);
                    reader.RequireEnd();
                }
            }
            catch
            {
                for (var index = created.Count - 1; index >= 0; index--)
                {
                    _topology.Retire(created[index]);
                }
                throw;
            }
            for (var index = 0; index < rows.Count; index++)
            {
                using var reader = new RuntimeReplayCheckpointReader(rows[index].State, RuntimeReplayCheckpointCodec.MAX_SECTION_BYTES);
                _read(manager, targets[index].Entity, reader);
                reader.RequireEnd();
            }
            if (fullSet)
            {
                var present = new HashSet<RuntimeDotsStateEntityKey>();
                for (var index = 0; index < rows.Count; index++)
                {
                    present.Add(rows[index].Topology.Key);
                }
                var old = _topology.OrderedProjections();
                for (var index = old.Count - 1; index >= 0; index--)
                {
                    if (!present.Contains(old[index].Topology.Key))
                        _topology.Retire(old[index].Topology.Key);
                }
            }
            if (removals != null)
            {
                for (var index = removals.Count - 1; index >= 0; index--)
                {
                    _topology.Retire(removals[index]);
                }
            }
            _topology.CommitDirty(_topology.ChangeRevision);
        }

        private static void WriteKey(RuntimeReplayCheckpointWriter writer, in RuntimeDotsStateEntityKey key)
        {
            writer.WriteFixedString32Bytes(key.StoreId);
            writer.WriteInt64(key.FactoryId);
            writer.WriteUInt64(key.ProductId);
        }

        private static RuntimeDotsStateEntityKey ReadKey(RuntimeReplayCheckpointReader reader)
        {
            var key = new RuntimeDotsStateEntityKey(reader.ReadFixedString32Bytes(), reader.ReadInt64(), reader.ReadUInt64());
            if (key.StoreId.Length == 0 || key.FactoryId < 0)
                throw new FormatException("DOTS checkpoint product identity is invalid.");
            return key;
        }

        private static int ReadCount(RuntimeReplayCheckpointReader reader)
        {
            var count = reader.ReadInt32();
            if (count < 0 || count > MAX_ROWS)
                throw new FormatException("DOTS checkpoint row count exceeds the supported limit.");
            return count;
        }
    }
}
