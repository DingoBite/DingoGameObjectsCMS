using System;

namespace DingoGameObjectsCMS.RuntimeObjects.Temporal
{
    /// <summary>Private derived lookup. Sorted enrolment keys never reorder canonical records or replace exact handle equality.</summary>
    public readonly struct RuntimeTemporalHandleIndex
    {
        public const long ARRAY_BYTES = 128;
        public const long SLOT_BYTES = 16;
        private readonly ulong[] _enrolments;
        private readonly int[] _rows;
        public int Count => _enrolments?.Length ?? 0;

        private RuntimeTemporalHandleIndex(ulong[] enrolments, int[] rows)
        {
            _enrolments = enrolments;
            _rows = rows;
        }

        /// <summary>Conservative two-array headers/alignment plus ulong key and int original row. The owner accounts its inline index fields.</summary>
        public static long EstimatedBytes(int count)
        {
            if (count < 0)
                throw new ArgumentOutOfRangeException(nameof(count));
            return count == 0 ? 0 : checked(ARRAY_BYTES + count * SLOT_BYTES);
        }

        public static RuntimeTemporalHandleIndex CreateComponents(RuntimeTemporalCapturedComponent[] records)
        {
            if (records.Length == 0)
                return default;
            var keys = new ulong[records.Length];
            for (var i = 0; i < keys.Length; i++)
            {
                keys[i] = records[i].Handle.EnrolmentId;
            }
            return CreateSorted(keys);
        }

        public static RuntimeTemporalHandleIndex CreateObjects(RuntimeTemporalCapturedObject[] records)
        {
            if (records.Length == 0)
                return default;
            var keys = new ulong[records.Length];
            for (var i = 0; i < keys.Length; i++)
            {
                keys[i] = records[i].Handle.EnrolmentId;
            }
            return CreateSorted(keys);
        }

        public static RuntimeTemporalHandleIndex CreateComponentBindings(RuntimeTemporalComponentBinding[] bindings)
        {
            if (bindings.Length == 0)
                return default;
            var keys = new ulong[bindings.Length];
            for (var i = 0; i < keys.Length; i++)
            {
                keys[i] = bindings[i].Handle.EnrolmentId;
            }
            return CreateSorted(keys);
        }

        public static RuntimeTemporalHandleIndex CreateObjectBindings(RuntimeTemporalObjectBinding[] bindings)
        {
            if (bindings.Length == 0)
                return default;
            var keys = new ulong[bindings.Length];
            for (var i = 0; i < keys.Length; i++)
            {
                keys[i] = bindings[i].Handle.EnrolmentId;
            }
            return CreateSorted(keys);
        }

        public int Find(RuntimeTemporalComponentHandle handle, RuntimeTemporalCapturedComponent[] records)
        {
            var result = -1;
            for (var i = FindFirst(handle.EnrolmentId); i >= 0 && i < Count && _enrolments[i] == handle.EnrolmentId; i++)
            {
                var row = _rows[i];
                if ((result < 0 || row < result) && records[row].Handle.Equals(handle))
                    result = row;
            }
            return result;
        }

        public int Find(RuntimeTemporalObjectHandle handle, RuntimeTemporalCapturedObject[] records)
        {
            var result = -1;
            for (var i = FindFirst(handle.EnrolmentId); i >= 0 && i < Count && _enrolments[i] == handle.EnrolmentId; i++)
            {
                var row = _rows[i];
                if ((result < 0 || row < result) && records[row].Handle.Equals(handle))
                    result = row;
            }
            return result;
        }

        public int Find(RuntimeTemporalComponentHandle handle, RuntimeTemporalComponentBinding[] bindings)
        {
            var result = -1;
            for (var i = FindFirst(handle.EnrolmentId); i >= 0 && i < Count && _enrolments[i] == handle.EnrolmentId; i++)
            {
                var row = _rows[i];
                if ((result < 0 || row < result) && bindings[row].Handle.Equals(handle))
                    result = row;
            }
            return result;
        }

        public int Find(RuntimeTemporalObjectHandle handle, RuntimeTemporalObjectBinding[] bindings)
        {
            var result = -1;
            for (var i = FindFirst(handle.EnrolmentId); i >= 0 && i < Count && _enrolments[i] == handle.EnrolmentId; i++)
            {
                var row = _rows[i];
                if ((result < 0 || row < result) && bindings[row].Handle.Equals(handle))
                    result = row;
            }
            return result;
        }

        private int FindFirst(ulong enrolmentId)
        {
            var first = 0;
            var end = Count;
            while (first < end)
            {
                var middle = first + (end - first) / 2;
                if (_enrolments[middle] < enrolmentId)
                    first = middle + 1;
                else
                    end = middle;
            }
            return first < Count && _enrolments[first] == enrolmentId ? first : -1;
        }

        private static RuntimeTemporalHandleIndex CreateSorted(ulong[] keys)
        {
            var rows = new int[keys.Length];
            for (var i = 0; i < rows.Length; i++)
            {
                rows[i] = i;
            }
            Array.Sort(keys, rows);
            return new RuntimeTemporalHandleIndex(keys, rows);
        }
    }
}
