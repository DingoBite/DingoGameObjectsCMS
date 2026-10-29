using System;
using System.Collections.Generic;
using DingoGameObjectsCMS.RuntimeObjects.Temporal;

namespace DingoGameObjectsCMS.Mirror.Protocol
{
    /// <summary>Imports a complete decoded cohort into an explicitly enrolled K1 owner. Does not publish a head or issue network proofs.</summary>
    public class RuntimeCoherentTemporalBinding : IDisposable
    {
        public const long OWNER_BYTES = 256;
        private Func<RuntimeCoherentSampleFrame, RuntimeTemporalObjectHandle, RuntimeTemporalCapturedObject?> _resolveExactTopology;
        private RuntimeTemporalConfirmedHandle _confirmed;
        private string _acceptedManifestHash;
        private bool _disposed;
        private bool _busy;
        public readonly RuntimeTemporalState State;
        public readonly RuntimeCoherentSampleProfile Profile;
        public readonly RuntimeCoherentStreamIdentity Stream;
        public RuntimeCoherentSampleIdentity AcceptedSample { get; private set; }
        public RuntimeCoherentSampleBoundary AcceptedBoundary { get; private set; }
        public RuntimeTemporalConfirmedHandle AcceptedConfirmed => _confirmed;
        public bool IsDisposed => _disposed;

        /// <summary>The domain resolver owns exact topology resources for declared dependencies; null means unavailable, never use the latest live object as a fallback.</summary>
        public RuntimeCoherentTemporalBinding(RuntimeTemporalState state, RuntimeCoherentSampleProfile profile, RuntimeCoherentStreamIdentity stream, Func<RuntimeCoherentSampleFrame, RuntimeTemporalObjectHandle, RuntimeTemporalCapturedObject?> resolveExactTopology)
        {
            State = state ?? throw new ArgumentNullException(nameof(state));
            Profile = profile ?? throw new ArgumentNullException(nameof(profile));
            _resolveExactTopology = resolveExactTopology ?? throw new ArgumentNullException(nameof(resolveExactTopology));
            if (state.IsDisposed || !stream.IsValid)
                throw new ArgumentException("A temporal binding requires a live explicit state and stream lifetime.");
            profile.ValidateComponentSchema(state.Codecs);
            if (!state.Budget.TryReserve(OWNER_BYTES))
                throw new InvalidOperationException("The temporal budget cannot retain the coherent binding owner.");
            Stream = stream;
            _confirmed = state.Confirmed;
        }

        public RuntimeTemporalHistoryResult TryCommitConfirmed(RuntimeCoherentSampleLease sample, out RuntimeTemporalConfirmedHandle confirmed, Func<RuntimeTemporalHistoryResult> validateCommit = null, Func<RuntimeTemporalHistoryResult> validateFinalCommit = null)
        {
            confirmed = default;
            var result = Current();
            if (result != RuntimeTemporalHistoryResult.Success)
                return result;
            if (_busy)
                return RuntimeTemporalHistoryResult.Busy;
            if (sample == null || sample.IsReleased)
                return RuntimeTemporalHistoryResult.HistoryUnavailable;
            result = sample.TryRetain(out var retained);
            if (result != RuntimeTemporalHistoryResult.Success)
                return result;
            _busy = true;
            long workspaceBytes = 0;
            RuntimeTemporalHistoryResult ValidateCommit()
            {
                var current = Current();
                if (current != RuntimeTemporalHistoryResult.Success)
                    return current;
                current = validateCommit?.Invoke() ?? RuntimeTemporalHistoryResult.Success;
                return current == RuntimeTemporalHistoryResult.Success ? Current() : current;
            }
            RuntimeTemporalHistoryResult ValidateFinalCommit()
            {
                var current = ValidateCommit();
                if (current != RuntimeTemporalHistoryResult.Success)
                    return current;
                current = validateFinalCommit?.Invoke() ?? RuntimeTemporalHistoryResult.Success;
                return current == RuntimeTemporalHistoryResult.Success ? ValidateCommit() : current;
            }
            try
            {
                result = ValidateCommit();
                if (result != RuntimeTemporalHistoryResult.Success)
                    return result;
                var frame = retained.Frame;
                var manifest = frame.Manifest;
                if (!manifest.Sample.Stream.Equals(Stream))
                    return RuntimeTemporalHistoryResult.StaleBinding;
                if (manifest.Profile.ProfileHash != Profile.ProfileHash)
                    return RuntimeTemporalHistoryResult.SchemaMismatch;
                var older = AcceptedSample.IsValid && manifest.Sample.Sequence <= AcceptedSample.Sequence;
                if (AcceptedSample.IsValid)
                {
                    if (manifest.Boundary.ClockId != AcceptedBoundary.ClockId || manifest.Boundary.ClockIncarnation != AcceptedBoundary.ClockIncarnation || manifest.Boundary.ConfigurationVersion != AcceptedBoundary.ConfigurationVersion || (older ? manifest.Boundary.CompletedTick > AcceptedBoundary.CompletedTick : manifest.Boundary.CompletedTick < AcceptedBoundary.CompletedTick))
                        return RuntimeTemporalHistoryResult.BaselineMismatch;
                    if (manifest.Sample.Equals(AcceptedSample) && manifest.ManifestHash != _acceptedManifestHash)
                        return RuntimeTemporalHistoryResult.BaselineMismatch;
                }
                if (manifest.Stores.Count != State.StoreCount || manifest.Objects.Count != State.ObjectCount || manifest.Components.Count != State.ComponentCount || frame.Count != State.ComponentCount)
                    return RuntimeTemporalHistoryResult.IncompleteState;
                workspaceBytes = checked(256L + State.StoreCount * 256L + State.ObjectCount * 256L + State.ComponentCount * 192L);
                if (!State.Budget.TryReserve(workspaceBytes))
                {
                    workspaceBytes = 0;
                    return RuntimeTemporalHistoryResult.BudgetExceeded;
                }
                var selections = new Dictionary<NetStoreRef, RuntimeTemporalStoreSelection>();
                var profileTypes = new HashSet<uint>(Profile.ComponentTypeIds);
                for (var i = 0; i < State.StoreCount; i++)
                {
                    var selection = State.StoreAt(i);
                    if (!selection.IsCurrent)
                        return RuntimeTemporalHistoryResult.StaleBinding;
                    if (selection.Count != profileTypes.Count)
                        return RuntimeTemporalHistoryResult.SchemaMismatch;
                    for (var type = 0; type < selection.Count; type++)
                    {
                        if (!profileTypes.Contains(State.Codecs.Get(selection.TakeType(type)).ComponentTypeId))
                            return RuntimeTemporalHistoryResult.SchemaMismatch;
                    }
                    selections.Add(new NetStoreRef(selection.Store.Id, selection.StoreGeneration), selection);
                }
                var revisions = new RuntimeTemporalStoreRevision[manifest.Stores.Count];
                for (var i = 0; i < revisions.Length; i++)
                {
                    var dependency = manifest.Stores[i];
                    if (!selections.TryGetValue(dependency.Store, out var selection))
                        return RuntimeTemporalHistoryResult.StaleBinding;
                    revisions[i] = new RuntimeTemporalStoreRevision(selection.Store, dependency.Revision);
                }
                if (frame.ReferenceMap.StoreEpochs.Count != selections.Count)
                    return RuntimeTemporalHistoryResult.StaleBinding;
                foreach (var epoch in frame.ReferenceMap.StoreEpochs)
                {
                    if (!selections.TryGetValue(epoch.Store, out var selection) || epoch.Epoch != selection.Epoch)
                        return RuntimeTemporalHistoryResult.StaleBinding;
                }
                var objectBindings = new Dictionary<(NetStoreRef, long), RuntimeTemporalObjectBinding>();
                for (var i = 0; i < State.ObjectCount; i++)
                {
                    var binding = State.ObjectBindingAt(i);
                    objectBindings.Add((new NetStoreRef(binding.Handle.StoreId, binding.Handle.StoreGeneration), binding.Handle.ObjectId), binding);
                }
                var objects = new RuntimeTemporalCapturedObject[manifest.Objects.Count];
                for (var i = 0; i < objects.Length; i++)
                {
                    var slot = manifest.Objects[i];
                    if (!objectBindings.TryGetValue((slot.Store, slot.ObjectId), out var binding))
                        return RuntimeTemporalHistoryResult.StaleBinding;
                    if (slot.Presence == RuntimeCoherentPresence.Absent)
                    {
                        objects[i] = RuntimeTemporalCapturedObject.Absent(binding.Handle);
                        continue;
                    }
                    var definition = _resolveExactTopology(frame, binding.Handle);
                    result = ValidateCommit();
                    if (result != RuntimeTemporalHistoryResult.Success)
                        return result;
                    if (State.ObjectCount != objectBindings.Count || State.ComponentCount != frame.Count || State.StoreCount != selections.Count)
                        return RuntimeTemporalHistoryResult.StaleBinding;
                    if (!definition.HasValue)
                        return RuntimeTemporalHistoryResult.HistoryUnavailable;
                    var exact = definition.Value;
                    if (!exact.Handle.Equals(binding.Handle) || !exact.IsPresent || exact.Incarnation != slot.Incarnation)
                        return RuntimeTemporalHistoryResult.SchemaMismatch;
                    objects[i] = exact;
                }
                var components = new RuntimeTemporalCapturedComponent[State.ComponentCount];
                for (var i = 0; i < components.Length; i++)
                {
                    var handle = State.BindingAt(i).Handle;
                    var store = new NetStoreRef(handle.StoreId, handle.StoreGeneration);
                    if (!frame.TryGet(store, handle.ObjectId, handle.ComponentTypeId, out var value))
                        return RuntimeTemporalHistoryResult.IncompleteState;
                    if (value.Values != null && !value.Values.IsOwnedBy(State.Codecs))
                        return RuntimeTemporalHistoryResult.SchemaMismatch;
                    // Wire tombstones may retain historical incarnation metadata; K1 absence always carries zero.
                    components[i] = new RuntimeTemporalCapturedComponent(handle, value.Values, value.Values == null ? 0ul : value.Slot.Incarnation);
                }
                result = ValidateCommit();
                if (result != RuntimeTemporalHistoryResult.Success)
                    return result;
                if (older)
                {
                    result = ValidateFinalCommit();
                    if (result != RuntimeTemporalHistoryResult.Success)
                        return result;
                    confirmed = _confirmed;
                    return RuntimeTemporalHistoryResult.Success;
                }
                result = State.BeginConfirmed(_confirmed, manifest.Boundary.CompletedTick, revisions, out var workspace);
                if (result != RuntimeTemporalHistoryResult.Success)
                    return result;
                using (workspace)
                {
                    foreach (var definition in objects)
                    {
                        result = workspace.SetObject(definition.Handle, definition);
                        if (result != RuntimeTemporalHistoryResult.Success)
                            return result;
                        result = ValidateCommit();
                        if (result != RuntimeTemporalHistoryResult.Success)
                            return result;
                    }
                    foreach (var component in components)
                    {
                        result = workspace.ImportComponent(component);
                        if (result != RuntimeTemporalHistoryResult.Success)
                            return result;
                        result = ValidateCommit();
                        if (result != RuntimeTemporalHistoryResult.Success)
                            return result;
                    }
                    result = workspace.CommitConfirmed(out var accepted, ValidateFinalCommit);
                    if (result != RuntimeTemporalHistoryResult.Success)
                        return result;
                    _confirmed = accepted;
                    _acceptedManifestHash = manifest.ManifestHash;
                    AcceptedSample = manifest.Sample;
                    AcceptedBoundary = manifest.Boundary;
                    confirmed = accepted;
                    return RuntimeTemporalHistoryResult.Success;
                }
            }
            finally
            {
                if (workspaceBytes != 0)
                    State.Budget.Release(workspaceBytes);
                _busy = false;
                retained.Dispose();
            }
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            _resolveExactTopology = null;
            State.Budget.Release(OWNER_BYTES);
        }

        private RuntimeTemporalHistoryResult Current()
        {
            if (_disposed || State.IsDisposed)
                return RuntimeTemporalHistoryResult.StaleOwner;
            return State.Confirmed.Equals(_confirmed) ? RuntimeTemporalHistoryResult.Success : RuntimeTemporalHistoryResult.BaselineMismatch;
        }
    }
}
