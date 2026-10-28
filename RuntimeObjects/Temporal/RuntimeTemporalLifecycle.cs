using System;
using System.Collections.Generic;
using DingoGameObjectsCMS.RuntimeObjects.Objects;
using DingoGameObjectsCMS.RuntimeObjects.Stores;

namespace DingoGameObjectsCMS.RuntimeObjects.Temporal
{
    /// <summary>Domain-owned resources retained by an immutable history root. Dispose must release only this lease.</summary>
    public abstract class RuntimeTemporalResourceLease : IDisposable
    {
        public abstract long EstimatedBytes { get; }
        public abstract void Dispose();
    }

    /// <summary>Explicit opt-in. Ordinary component Destroy/Dispose is never used as a reversible structural operation.</summary>
    public abstract class RuntimeTemporalLifecycleOwner
    {
        public virtual RuntimeTemporalResourceLease Retain(RuntimeTemporalCapturedObject definition, IReadOnlyList<RuntimeTemporalCapturedComponent> components) => null;
        public abstract RuntimeTemporalPreparedLifecycle Prepare(RuntimeTemporalLifecycleRequest request);
    }

    /// <summary>Immutable input to preparation. Values are schema-owned snapshots; CurrentObject is an identity, not write permission.</summary>
    public class RuntimeTemporalLifecycleRequest
    {
        private readonly RuntimeTemporalCapturedComponent[] _before;
        private readonly RuntimeTemporalCapturedComponent[] _after;
        public readonly RuntimeStore Store;
        public readonly long ObjectId;
        public readonly GameRuntimeObject CurrentObject;
        public readonly RuntimeTemporalCapturedObject Before;
        public readonly RuntimeTemporalCapturedObject After;
        public readonly bool OwnsStructure;
        public int ComponentCount => _after.Length;

        public RuntimeTemporalLifecycleRequest(RuntimeStore store, long objectId, GameRuntimeObject currentObject, RuntimeTemporalCapturedObject before, RuntimeTemporalCapturedObject after, bool ownsStructure, RuntimeTemporalCapturedComponent[] beforeComponents, RuntimeTemporalCapturedComponent[] afterComponents)
        {
            Store = store;
            ObjectId = objectId;
            CurrentObject = currentObject;
            Before = before;
            After = after;
            OwnsStructure = ownsStructure;
            _before = (RuntimeTemporalCapturedComponent[])beforeComponents.Clone();
            _after = (RuntimeTemporalCapturedComponent[])afterComponents.Clone();
        }

        public RuntimeTemporalCapturedComponent BeforeComponent(int index) => _before[index];
        public RuntimeTemporalCapturedComponent AfterComponent(int index) => _after[index];
    }

    /// <summary>
    /// Prepared native/binding participation. Preparation cannot mutate the live scene. Apply and Undo run under
    /// the closed Store guard; Undo must support a retry after failure. Complete retires old resources only after
    /// the cohort has committed. Dispose releases preparation, never an active replacement or an unresolved undo.
    /// </summary>
    public abstract class RuntimeTemporalPreparedLifecycle : IDisposable
    {
        public abstract GameRuntimeObject TargetObject { get; }
        public abstract long EstimatedBytes { get; }
        public abstract GameRuntimeComponent Component(uint typeId);
        public abstract void Apply();
        public abstract void Undo();
        public abstract void Complete();
        public abstract void Dispose();
    }
}
