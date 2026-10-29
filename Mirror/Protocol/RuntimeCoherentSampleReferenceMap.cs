using System;
using System.Collections.Generic;
using DingoGameObjectsCMS.RuntimeObjects;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;
using DingoGameObjectsCMS.RuntimeObjects.Temporal;
using Unity.Collections;

namespace DingoGameObjectsCMS.Mirror.Protocol
{
    /// <summary>Local epoch is a process-local interpretation of an exact wire Store generation, never a wire identity.</summary>
    public readonly struct RuntimeCoherentStoreEpoch
    {
        public readonly NetStoreRef Store;
        public readonly uint Epoch;

        public RuntimeCoherentStoreEpoch(NetStoreRef store, uint epoch)
        {
            if (!store.IsValid || epoch == 0)
                throw new ArgumentException("Coherent value references require an exact Store generation and non-zero local epoch.");
            Store = store;
            Epoch = epoch;
        }
    }

    /// <summary>Frozen reference interpretation for one immutable sample. Never consults live Stores or GROs.</summary>
    public class RuntimeCoherentSampleReferenceMap
    {
        private readonly Dictionary<FixedString32Bytes, RuntimeCoherentStoreEpoch> _stores = new();
        private readonly HashSet<(NetStoreRef Store, long Object)> _objects = new();
        public readonly IReadOnlyList<RuntimeCoherentStoreEpoch> StoreEpochs;
        public RuntimePatchCodecContext Context { get; }

        public RuntimeCoherentSampleReferenceMap(IReadOnlyList<RuntimeCoherentStoreEpoch> stores, IReadOnlyList<RuntimeCoherentObjectPresence> objects, IReadOnlyList<RuntimeCoherentDependency> dependencies)
        {
            if (stores == null || stores.Count == 0 || objects == null || dependencies == null)
                throw new ArgumentException("A frozen sample reference map requires explicit Store epochs, presence and dependencies.");
            var copy = new RuntimeCoherentStoreEpoch[stores.Count];
            for (var i = 0; i < copy.Length; i++)
            {
                var value = stores[i];
                if (!value.Store.IsValid || value.Epoch == 0 || !_stores.TryAdd(value.Store.StoreId, value))
                    throw new ArgumentException("A reference map requires unique valid Store slots and epochs.");
                copy[i] = value;
            }
            foreach (var value in objects)
            {
                if (!value.IsValid || !HasStore(value.Store))
                    throw new ArgumentException("Reference presence does not belong to the declared Store scope.");
                if (value.Presence == RuntimeCoherentPresence.Present && value.ObjectId > 0)
                    _objects.Add((value.Store, value.ObjectId));
            }
            foreach (var value in dependencies)
            {
                if (!value.IsValid || !HasStore(value.Store))
                    throw new ArgumentException("Reference dependency does not belong to the declared Store scope.");
                if (value.ObjectId > 0 && value.Stage is RuntimeCoherentDependencyStage.Decode or RuntimeCoherentDependencyStage.DecodeAndApply)
                    _objects.Add((value.Store, value.ObjectId));
            }
            Array.Sort(copy, (first, second) => RuntimeCoherentSampleCanonical.CompareStores(first.Store, second.Store));
            StoreEpochs = Array.AsReadOnly(copy);
            Context = new RuntimeNetworkPatchCodecContext(Encode, Decode, supportsIndependentCanonicalRemap: true);
        }

        public bool HasStore(NetStoreRef store) => _stores.TryGetValue(store.StoreId, out var value) && value.Store.Equals(store);
        public bool Allows(NetObjectRef reference) => reference.IsValid && HasStore(reference.Store) && _objects.Contains((reference.Store, reference.ObjectId));

        public bool TryEncode(RuntimeInstance value, out NetObjectRef reference)
        {
            reference = default;
            if (!_stores.TryGetValue(value.StoreId, out var store) || store.Epoch != value.Epoch)
                return false;
            reference = new NetObjectRef(store.Store, value.Id);
            return Allows(reference);
        }

        public NetObjectRef Encode(RuntimeInstance value)
        {
            if (!TryEncode(value, out var reference))
                throw new InvalidOperationException("A historical runtime reference is outside its exact captured Store epoch and object scope.");
            return reference;
        }

        public RuntimeInstance Decode(NetObjectRef reference)
        {
            if (!Allows(reference))
                throw new InvalidOperationException("A canonical reference is outside the sample's exact declared Store generation and object scope.");
            return reference.ToRuntimeInstance(_stores[reference.Store.StoreId].Epoch);
        }

        public void ValidateStores(IReadOnlyList<RuntimeCoherentStoreDependency> stores)
        {
            if (stores == null || stores.Count != StoreEpochs.Count)
                throw new ArgumentException("Sample reference epochs must cover exactly its declared Store generations.");
            foreach (var store in stores)
            {
                if (!HasStore(store.Store))
                    throw new ArgumentException("A sample reference epoch belongs to another Store generation.");
            }
        }

        public RuntimeCoherentSampleReferenceMap WithScope(IReadOnlyList<RuntimeCoherentObjectPresence> objects, IReadOnlyList<RuntimeCoherentDependency> dependencies) => new(StoreEpochs, objects, dependencies);

        public static RuntimeCoherentSampleReferenceMap FromCapture(IReadOnlyList<RuntimeTemporalCapturedStore> stores, IReadOnlyList<RuntimeCoherentObjectPresence> objects, IReadOnlyList<RuntimeCoherentDependency> dependencies)
        {
            if (stores == null)
                throw new ArgumentNullException(nameof(stores));
            var epochs = new RuntimeCoherentStoreEpoch[stores.Count];
            for (var i = 0; i < epochs.Length; i++)
            {
                epochs[i] = new RuntimeCoherentStoreEpoch(new NetStoreRef(stores[i].StoreId, stores[i].StoreGeneration), stores[i].Epoch);
            }
            return new RuntimeCoherentSampleReferenceMap(epochs, objects, dependencies);
        }

        /// <summary>Transient patch workspace: accepts both local epoch aliases and old/new reference presence, decoding into target epochs.</summary>
        public static RuntimePatchCodecContext CreateComparisonContext(RuntimeCoherentSampleReferenceMap baseline, RuntimeCoherentSampleReferenceMap current)
        {
            if (baseline == null || current == null || baseline.StoreEpochs.Count != current.StoreEpochs.Count)
                throw new ArgumentException("A delta comparison requires compatible exact Store scopes.");
            foreach (var store in baseline.StoreEpochs)
            {
                if (!current.HasStore(store.Store))
                    throw new ArgumentException("A delta cannot cross Store generation or domain scope changes.");
            }
            NetObjectRef EncodeEither(RuntimeInstance value)
            {
                if (current.TryEncode(value, out var reference) || baseline.TryEncode(value, out reference))
                    return reference;
                // Baseline references normalized to current local epochs remain valid only inside this comparison workspace.
                if (current._stores.TryGetValue(value.StoreId, out var store) && store.Epoch == value.Epoch)
                {
                    reference = new NetObjectRef(store.Store, value.Id);
                    if (baseline.Allows(reference))
                        return reference;
                }
                throw new InvalidOperationException("A delta value reference is outside both exact immutable sample scopes.");
            }
            RuntimeInstance DecodeEither(NetObjectRef reference)
            {
                if (!current.HasStore(reference.Store) || (!current.Allows(reference) && !baseline.Allows(reference)))
                    throw new InvalidOperationException("A delta reference is outside its immutable old/new scopes.");
                return reference.ToRuntimeInstance(current._stores[reference.Store.StoreId].Epoch);
            }
            return new RuntimeNetworkPatchCodecContext(EncodeEither, DecodeEither, supportsIndependentCanonicalRemap: true);
        }
    }
}
