using System;
using System.Collections.Generic;
using DingoGameObjectsCMS.RuntimeObjects.Objects;

namespace DingoGameObjectsCMS.Mirror.Protocol
{
    /// <summary>Original typed command data with only units still eligible for replay. Reading never executes or resubmits input.</summary>
    public class RuntimeTickInputReplayOrigin<T> where T : GameRuntimeComponent
    {
        public readonly RuntimeTickInputOriginIdentity Origin;
        public readonly ulong ClientTick;
        public readonly double CapturedAtSeconds;
        public readonly T Component;
        public readonly IReadOnlyList<RuntimeTickInputUnitDescriptor> Units;

        public RuntimeTickInputReplayOrigin(RuntimeTickInputOriginIdentity origin, ulong clientTick, double capturedAtSeconds, T component, RuntimeTickInputUnitDescriptor[] units)
        {
            Origin = origin;
            ClientTick = clientTick;
            CapturedAtSeconds = capturedAtSeconds;
            Component = component;
            Units = Array.AsReadOnly((RuntimeTickInputUnitDescriptor[])units.Clone());
        }
    }

    /// <summary>Prepared exact unit retirement. The owner must validate every held transaction at its guarded publication boundary.</summary>
    public class RuntimeTickInputAppliedRelease : IDisposable
    {
        private RuntimeTickInputOutbox _owner;
        public readonly RuntimeTickInputConsumptionProof Proof;
        public bool IsCurrent => _owner != null && _owner.IsPreparedCurrent(this);

        public RuntimeTickInputAppliedRelease(RuntimeTickInputOutbox owner, RuntimeTickInputConsumptionProof proof)
        {
            _owner = owner;
            Proof = proof;
        }

        public bool Validate() => IsCurrent;

        /// <summary>After successful common head commit only. Does not allocate, invoke observers or apply state a second time.</summary>
        public void Commit()
        {
            var owner = _owner;
            if (owner == null)
                return;
            _owner = null;
            owner.CommitPrepared(this);
        }

        public void Dispose()
        {
            var owner = _owner;
            if (owner == null)
                return;
            _owner = null;
            owner.ReleasePrepared(this);
        }
    }
}
