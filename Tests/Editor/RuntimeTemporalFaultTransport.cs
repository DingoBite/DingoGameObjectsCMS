#if UNITY_EDITOR && MIRROR
using System;
using System.Collections.Generic;
using System.IO;
using Mirror;

namespace DingoGameObjectsCMS.Tests.Editor
{
    public enum RuntimeTemporalFaultDirection { ClientToServer, ServerToClient }

    public readonly struct RuntimeTemporalFaultOfferInfo
    {
        public readonly RuntimeTemporalFaultDirection Direction;
        public readonly int Channel;
        public readonly Type MessageType;
        public readonly ushort MessageId;
        public readonly long Ordinal;
        public readonly long TypeOrdinal;
        public readonly long OfferedStep;
        public readonly int WovenBytes;

        public RuntimeTemporalFaultOfferInfo(RuntimeTemporalFaultDirection direction, int channel, Type messageType, ushort messageId, long ordinal, long typeOrdinal, long offeredStep, int wovenBytes)
        {
            Direction = direction;
            Channel = channel;
            MessageType = messageType;
            MessageId = messageId;
            Ordinal = ordinal;
            TypeOrdinal = typeOrdinal;
            OfferedStep = offeredStep;
            WovenBytes = wovenBytes;
        }
    }

    /// <summary>Default means clean delivery. DuplicateCount counts additional datagrams; a nonzero XOR enables corruption.</summary>
    public readonly struct RuntimeTemporalFaultDecision
    {
        public readonly long DelaySteps;
        public readonly bool Drop;
        public readonly int DuplicateCount;
        public readonly long DuplicateSpacingSteps;
        public readonly int CorruptByteOffset;
        public readonly byte CorruptXor;

        public RuntimeTemporalFaultDecision(long delaySteps = 0, bool drop = false, int duplicateCount = 0, long duplicateSpacingSteps = 0, int corruptByteOffset = 0, byte corruptXor = 0)
        {
            if (delaySteps < 0 || duplicateCount < 0 || duplicateSpacingSteps < 0 || corruptByteOffset < 0)
                throw new ArgumentOutOfRangeException(nameof(delaySteps), "Fault delays, duplicate counts and byte offsets must be nonnegative.");
            if (drop && (duplicateCount != 0 || corruptXor != 0))
                throw new ArgumentException("A dropped offer cannot also produce duplicate or corrupted datagrams.");
            DelaySteps = delaySteps;
            Drop = drop;
            DuplicateCount = duplicateCount;
            DuplicateSpacingSteps = duplicateSpacingSteps;
            CorruptByteOffset = corruptByteOffset;
            CorruptXor = corruptXor;
        }
    }

    /// <summary>Immutable owned wire evidence. BatchedBytes measures one message in a real Mirror Batcher, excluding socket headers.</summary>
    public class RuntimeTemporalFaultRecord
    {
        public readonly RuntimeTemporalFaultOfferInfo Info;
        public readonly long DueStep;
        public readonly int CopyIndex;
        public readonly bool IsDropped;
        public readonly bool IsCorrupted;
        public readonly bool IsAdversarial;
        public readonly int WovenBytes;
        public readonly int BatchedBytes;
        private readonly byte[] _bytes;

        public RuntimeTemporalFaultRecord(RuntimeTemporalFaultOfferInfo info, long dueStep, int copyIndex, bool isDropped, bool isCorrupted, bool isAdversarial, byte[] bytes, int batchedBytes)
        {
            Info = info;
            DueStep = dueStep;
            CopyIndex = copyIndex;
            IsDropped = isDropped;
            IsCorrupted = isCorrupted;
            IsAdversarial = isAdversarial;
            _bytes = (byte[])bytes.Clone();
            WovenBytes = bytes.Length;
            BatchedBytes = batchedBytes;
        }

        public byte[] CopyWovenBytes() => (byte[])_bytes.Clone();
    }

    public readonly struct RuntimeTemporalFaultDelivery
    {
        public readonly RuntimeTemporalFaultRecord Record;
        public readonly long DeliveredStep;

        public RuntimeTemporalFaultDelivery(RuntimeTemporalFaultRecord record, long deliveredStep)
        {
            Record = record;
            DeliveredStep = deliveredStep;
        }
    }

    public class RuntimeTemporalFaultRoute
    {
        public readonly Type MessageType;
        public readonly Func<NetworkReader, object> Read;
        public readonly Action<object> Receive;

        public RuntimeTemporalFaultRoute(Type messageType, Func<NetworkReader, object> read, Action<object> receive)
        {
            MessageType = messageType;
            Read = read;
            Receive = receive;
        }
    }

    /// <summary>Technical woven-byte boundary, not a socket transport. Reliable offers preserve FIFO and exactly-once delivery; only their delay is faulted.</summary>
    public class RuntimeTemporalFaultTransport
    {
        private readonly Func<RuntimeTemporalFaultOfferInfo, RuntimeTemporalFaultDecision> _schedule;
        private readonly int _maxQueuedPackets;
        private readonly long _maxQueuedBytes;
        private readonly int _packetBudgetBytes;
        private readonly int _maxRecordedPackets;
        private readonly long _maxRecordedBytes;
        private readonly Dictionary<(RuntimeTemporalFaultDirection, ushort), RuntimeTemporalFaultRoute> _routes = new();
        private readonly Dictionary<(RuntimeTemporalFaultDirection, ushort), long> _typeOrdinals = new();
        private readonly Dictionary<RuntimeTemporalFaultDirection, long> _reliableDue = new();
        private readonly List<RuntimeTemporalFaultRecord> _queue = new();
        private readonly List<RuntimeTemporalFaultRecord> _records = new();
        private readonly List<RuntimeTemporalFaultDelivery> _deliveries = new();
        private readonly IReadOnlyList<RuntimeTemporalFaultRecord> _readonlyRecords;
        private readonly IReadOnlyList<RuntimeTemporalFaultDelivery> _readonlyDeliveries;
        private long _nextOrdinal;
        private bool _advancing;

        public long CurrentStep { get; private set; }
        public int QueuedPackets => _queue.Count;
        public long QueuedBytes { get; private set; }
        public int PeakQueuedPackets { get; private set; }
        public long PeakQueuedBytes { get; private set; }
        public long RetainedRecordBytes { get; private set; }
        public long OfferedPackets { get; private set; }
        public long OfferedWovenBytes { get; private set; }
        public long OfferedBatchedBytes { get; private set; }
        public long ScheduledPackets { get; private set; }
        public long ScheduledWovenBytes { get; private set; }
        public long ScheduledBatchedBytes { get; private set; }
        public long DroppedPackets { get; private set; }
        public long DroppedWovenBytes { get; private set; }
        public long DroppedBatchedBytes { get; private set; }
        public long DuplicatedPackets { get; private set; }
        public long CorruptedPackets { get; private set; }
        public long AdversarialPackets { get; private set; }
        public long DeliveredPackets { get; private set; }
        public long DeliveredWovenBytes { get; private set; }
        public long DeliveredBatchedBytes { get; private set; }
        public long MalformedPackets { get; private set; }
        public long ClearedPackets { get; private set; }
        public long ClearedWovenBytes { get; private set; }
        public IReadOnlyList<RuntimeTemporalFaultRecord> Records => _readonlyRecords;
        public IReadOnlyList<RuntimeTemporalFaultDelivery> Deliveries => _readonlyDeliveries;

        public RuntimeTemporalFaultTransport(Func<RuntimeTemporalFaultOfferInfo, RuntimeTemporalFaultDecision> schedule = null, int maxQueuedPackets = 4096, long maxQueuedBytes = 16 * 1024 * 1024, int packetBudgetBytes = 1200, int maxRecordedPackets = 65536, long maxRecordedBytes = 64 * 1024 * 1024)
        {
            if (maxQueuedPackets <= 0 || maxQueuedBytes <= 0 || packetBudgetBytes <= 0 || maxRecordedPackets <= 0 || maxRecordedBytes <= 0)
                throw new ArgumentOutOfRangeException(nameof(maxQueuedPackets), "Fault transport queue, record and batching limits must be positive.");
            _schedule = schedule;
            _maxQueuedPackets = maxQueuedPackets;
            _maxQueuedBytes = maxQueuedBytes;
            _packetBudgetBytes = packetBudgetBytes;
            _maxRecordedPackets = maxRecordedPackets;
            _maxRecordedBytes = maxRecordedBytes;
            _readonlyRecords = _records.AsReadOnly();
            _readonlyDeliveries = _deliveries.AsReadOnly();
        }

        public void Register<T>(RuntimeTemporalFaultDirection direction, Action<T> receive) where T : struct, NetworkMessage
        {
            ValidateDirection(direction);
            if (receive == null)
                throw new ArgumentNullException(nameof(receive));
            var key = (direction, NetworkMessageId<T>.Id);
            if (_routes.ContainsKey(key))
                throw new InvalidOperationException("A woven message route is already registered for this direction and id.");
            _routes.Add(key, new RuntimeTemporalFaultRoute(typeof(T), reader => reader.Read<T>(), value => receive((T)value)));
        }

        public RuntimeTemporalFaultRecord Offer<T>(RuntimeTemporalFaultDirection direction, int channel, T message) where T : struct, NetworkMessage
        {
            ValidateDirection(direction);
            ValidateChannel(channel);
            var bytes = RuntimeTemporalFaultWire.Pack(message);
            var info = CreateInfo(direction, channel, typeof(T), NetworkMessageId<T>.Id, bytes.Length);
            var decision = _schedule?.Invoke(info) ?? default;
            if (channel == Channels.Reliable && (decision.Drop || decision.DuplicateCount != 0 || decision.CorruptXor != 0))
                throw new ArgumentException("Ordinary reliable offers support delay only; raw adversarial injection is a separate boundary probe.");
            if (decision.CorruptXor != 0 && decision.CorruptByteOffset >= bytes.Length)
                throw new ArgumentOutOfRangeException(nameof(decision), "Corruption offset must address the packed woven message.");
            var dueStep = checked(CurrentStep + decision.DelaySteps);
            if (channel == Channels.Reliable && _reliableDue.TryGetValue(direction, out var previousDue))
                dueStep = Math.Max(dueStep, previousDue);
            var count = checked(1 + decision.DuplicateCount);
            var lastDueStep = checked(dueStep + checked(decision.DuplicateSpacingSteps * decision.DuplicateCount));
            var batchedBytes = RuntimeTemporalFaultWire.MeasureBatchedBytes(bytes, _packetBudgetBytes, CurrentStep);
            if (channel == Channels.Unreliable && batchedBytes > _packetBudgetBytes)
                throw new ArgumentException("The single-message unreliable Mirror batch exceeds the explicit fixture packet budget.");
            Reserve(count, bytes.Length, decision.Drop ? 0 : count);
            if (decision.CorruptXor != 0)
                bytes[decision.CorruptByteOffset] ^= decision.CorruptXor;
            RuntimeTemporalFaultRecord first = null;
            for (var copyIndex = 0; copyIndex < count; copyIndex++)
            {
                var record = new RuntimeTemporalFaultRecord(info, copyIndex == count - 1 ? lastDueStep : checked(dueStep + decision.DuplicateSpacingSteps * copyIndex), copyIndex, decision.Drop, decision.CorruptXor != 0, false, bytes, batchedBytes);
                AddRecord(record);
                first ??= record;
            }
            CommitInfo(info);
            OfferedPackets++;
            OfferedWovenBytes += bytes.Length;
            OfferedBatchedBytes += batchedBytes;
            DuplicatedPackets += decision.DuplicateCount;
            if (channel == Channels.Reliable)
                _reliableDue[direction] = dueStep;
            return first;
        }

        /// <summary>Bypasses normal channel semantics deliberately. This tests malformed/stale/adversarial admission, not reliable transport behavior.</summary>
        public RuntimeTemporalFaultRecord InjectRaw(RuntimeTemporalFaultDirection direction, int channel, byte[] wovenBytes, long dueStep)
        {
            ValidateDirection(direction);
            ValidateChannel(channel);
            if (wovenBytes == null)
                throw new ArgumentNullException(nameof(wovenBytes));
            if (dueStep < CurrentStep)
                throw new ArgumentOutOfRangeException(nameof(dueStep));
            ushort id;
            using (var reader = NetworkReaderPool.Get(wovenBytes))
            {
                NetworkMessages.UnpackId(reader, out id);
            }
            _routes.TryGetValue((direction, id), out var route);
            var info = CreateInfo(direction, channel, route?.MessageType, id, wovenBytes.Length);
            var batchedBytes = RuntimeTemporalFaultWire.MeasureBatchedBytes(wovenBytes, _packetBudgetBytes, CurrentStep);
            Reserve(1, wovenBytes.Length, 1);
            var record = new RuntimeTemporalFaultRecord(info, dueStep, 0, false, false, true, wovenBytes, batchedBytes);
            AddRecord(record);
            CommitInfo(info);
            AdversarialPackets++;
            return record;
        }

        /// <summary>Delivers only the due packets present at entry. Replies queued by a receiver wait for the next explicit call, even at the same step.</summary>
        public int AdvanceTo(long step)
        {
            if (step < CurrentStep)
                throw new ArgumentOutOfRangeException(nameof(step), "Synthetic transport steps must be monotonic.");
            if (_advancing)
                throw new InvalidOperationException("Fault transport delivery cannot be pumped recursively.");
            CurrentStep = step;
            var due = new List<RuntimeTemporalFaultRecord>();
            foreach (var packet in _queue)
            {
                if (packet.DueStep <= step)
                    due.Add(packet);
            }
            due.Sort((left, right) => left.DueStep != right.DueStep ? left.DueStep.CompareTo(right.DueStep) : left.Info.Ordinal != right.Info.Ordinal ? left.Info.Ordinal.CompareTo(right.Info.Ordinal) : left.CopyIndex.CompareTo(right.CopyIndex));
            var delivered = 0;
            _advancing = true;
            try
            {
                foreach (var packet in due)
                {
                    if (!_queue.Remove(packet))
                        continue;
                    QueuedBytes -= packet.WovenBytes;
                    Deliver(packet, step);
                    delivered++;
                }
            }
            finally
            {
                _advancing = false;
            }
            return delivered;
        }

        /// <summary>Explicit fixture teardown cancellation. Preserves bounded wire evidence and never counts abandoned packets as network loss.</summary>
        public int ClearQueue()
        {
            var count = _queue.Count;
            ClearedPackets += count;
            ClearedWovenBytes += QueuedBytes;
            _queue.Clear();
            QueuedBytes = 0;
            _reliableDue.Clear();
            return count;
        }

        private RuntimeTemporalFaultOfferInfo CreateInfo(RuntimeTemporalFaultDirection direction, int channel, Type type, ushort id, int wovenBytes)
        {
            _typeOrdinals.TryGetValue((direction, id), out var typeOrdinal);
            return new RuntimeTemporalFaultOfferInfo(direction, channel, type, id, checked(_nextOrdinal + 1), checked(typeOrdinal + 1), CurrentStep, wovenBytes);
        }

        private void CommitInfo(RuntimeTemporalFaultOfferInfo info)
        {
            _nextOrdinal = info.Ordinal;
            _typeOrdinals[(info.Direction, info.MessageId)] = info.TypeOrdinal;
        }

        private void Reserve(int records, int bytes, int queuedPackets)
        {
            var recordBytes = checked((long)records * bytes);
            var queuedBytes = checked((long)queuedPackets * bytes);
            if (records > _maxRecordedPackets - _records.Count || recordBytes > _maxRecordedBytes - RetainedRecordBytes)
                throw new InvalidOperationException("Fault transport wire evidence retention is exhausted; increase the explicit fixture record budget.");
            if (queuedPackets > _maxQueuedPackets - _queue.Count || queuedBytes > _maxQueuedBytes - QueuedBytes)
                throw new InvalidOperationException("Fault transport queue is exhausted; no offer was admitted or silently dropped.");
        }

        private void AddRecord(RuntimeTemporalFaultRecord record)
        {
            _records.Add(record);
            RetainedRecordBytes += record.WovenBytes;
            if (record.IsDropped)
            {
                DroppedPackets++;
                DroppedWovenBytes += record.WovenBytes;
                DroppedBatchedBytes += record.BatchedBytes;
                return;
            }
            if (record.IsCorrupted)
                CorruptedPackets++;
            _queue.Add(record);
            QueuedBytes += record.WovenBytes;
            ScheduledPackets++;
            ScheduledWovenBytes += record.WovenBytes;
            ScheduledBatchedBytes += record.BatchedBytes;
            PeakQueuedPackets = Math.Max(PeakQueuedPackets, _queue.Count);
            PeakQueuedBytes = Math.Max(PeakQueuedBytes, QueuedBytes);
        }

        private void Deliver(RuntimeTemporalFaultRecord packet, long step)
        {
            RuntimeTemporalFaultRoute route;
            object value;
            try
            {
                using var reader = NetworkReaderPool.Get(packet.CopyWovenBytes());
                if (!NetworkMessages.UnpackId(reader, out var id) || !_routes.TryGetValue((packet.Info.Direction, id), out route))
                    throw new FormatException("The woven packet has no registered receiving route.");
                value = route.Read(reader);
                if (reader.Remaining != 0)
                    throw new FormatException("The woven reader left trailing bytes before endpoint dispatch.");
            }
            catch (Exception error) when (error is FormatException || error is EndOfStreamException || error is ArgumentException || error is OverflowException)
            {
                MalformedPackets++;
                throw;
            }
            // Endpoint failures must propagate as endpoint failures, never be mistaken for malformed wire data.
            _deliveries.Add(new RuntimeTemporalFaultDelivery(packet, step));
            DeliveredPackets++;
            DeliveredWovenBytes += packet.WovenBytes;
            DeliveredBatchedBytes += packet.BatchedBytes;
            route.Receive(value);
        }

        private static void ValidateDirection(RuntimeTemporalFaultDirection direction)
        {
            if (direction != RuntimeTemporalFaultDirection.ClientToServer && direction != RuntimeTemporalFaultDirection.ServerToClient)
                throw new ArgumentOutOfRangeException(nameof(direction));
        }

        private static void ValidateChannel(int channel)
        {
            if (channel != Channels.Reliable && channel != Channels.Unreliable)
                throw new ArgumentOutOfRangeException(nameof(channel));
        }
    }

    public static class RuntimeTemporalFaultWire
    {
        public static byte[] Pack<T>(T message) where T : struct, NetworkMessage
        {
            using var writer = NetworkWriterPool.Get();
            NetworkMessages.Pack(message, writer);
            return writer.ToArray();
        }

        public static int MeasureBatchedBytes(byte[] bytes, int packetBudgetBytes, long step)
        {
            var batcher = new Batcher(packetBudgetBytes);
            try
            {
                batcher.AddMessage(new ArraySegment<byte>(bytes), step);
                using var writer = NetworkWriterPool.Get();
                if (!batcher.GetBatch(writer))
                    throw new InvalidOperationException("The Mirror Batcher did not emit its single-message fixture batch.");
                return writer.Position;
            }
            finally
            {
                batcher.Clear();
            }
        }
    }
}
#endif
