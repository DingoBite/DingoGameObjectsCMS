using System;
using System.Collections.Generic;

namespace DingoGameObjectsCMS.Mirror.Protocol
{
    public enum RuntimeTickInputOutboxState : byte { Active, RepairUnavailable, Retired }
    public enum RuntimeTickInputOutboxCode : byte { Invalid, Success, NoPacket, InvalidCommand, InvalidSelection, InvalidTime, BudgetExceeded, PayloadTooLarge, SequenceExhausted, RepairExpired, Retired, Busy, TransportUnavailable }

    /// <summary>Explicit SDK resource policy, not a simulation frequency or gameplay timeout.</summary>
    public class RuntimeTickInputOutboxLimits
    {
        public readonly int MaxRetainedUnits;
        public readonly int MaxRetainedOrigins;
        public readonly long MaxRetainedBytes;
        public readonly int MaxUnitsPerPacket;
        public readonly int MaxPacketBytes;
        public readonly double MaxRepairAgeSeconds;

        public RuntimeTickInputOutboxLimits(int maxRetainedUnits, int maxRetainedOrigins, long maxRetainedBytes, int maxUnitsPerPacket, int maxPacketBytes, double maxRepairAgeSeconds)
        {
            if (maxRetainedUnits <= 0 || maxRetainedOrigins <= 0 || maxRetainedBytes <= 0 || maxUnitsPerPacket <= 0 || maxUnitsPerPacket > RuntimeTickInputPacketCodec.MAX_UNITS || maxPacketBytes <= 0 || maxPacketBytes > RuntimeTickInputPacketCodec.MAX_BYTES || double.IsNaN(maxRepairAgeSeconds) || double.IsInfinity(maxRepairAgeSeconds) || maxRepairAgeSeconds <= 0)
                throw new ArgumentOutOfRangeException(nameof(maxRetainedUnits), "Tick input retention, packet and repair budgets must be bounded and positive.");
            MaxRetainedUnits = maxRetainedUnits;
            MaxRetainedOrigins = maxRetainedOrigins;
            MaxRetainedBytes = maxRetainedBytes;
            MaxUnitsPerPacket = maxUnitsPerPacket;
            MaxPacketBytes = maxPacketBytes;
            MaxRepairAgeSeconds = maxRepairAgeSeconds;
        }
    }

    public class RuntimeTickInputSubmission
    {
        public readonly RuntimeTickInputOutboxCode Code;
        public readonly RuntimeTickInputOriginIdentity Origin;
        public readonly IReadOnlyList<RuntimeTickInputUnitDescriptor> Units;
        public bool Accepted => Code == RuntimeTickInputOutboxCode.Success;

        public RuntimeTickInputSubmission(RuntimeTickInputOutboxCode code, RuntimeTickInputOriginIdentity origin = default, IReadOnlyList<RuntimeTickInputUnitDescriptor> units = null)
        {
            Code = code;
            Origin = origin;
            var copy = new RuntimeTickInputUnitDescriptor[units?.Count ?? 0];
            for (var i = 0; i < copy.Length; i++)
            {
                copy[i] = units[i];
            }
            Units = Array.AsReadOnly(copy);
        }
    }

    public readonly struct RuntimeTickInputPacketBuild
    {
        public readonly RuntimeTickInputOutboxCode Code;
        public readonly RuntimeTickInputPacket Packet;
        public bool Ready => Code == RuntimeTickInputOutboxCode.Success && Packet != null;
        public RuntimeTickInputPacketBuild(RuntimeTickInputOutboxCode code, RuntimeTickInputPacket packet = null) { Code = code; Packet = packet; }
    }
}
