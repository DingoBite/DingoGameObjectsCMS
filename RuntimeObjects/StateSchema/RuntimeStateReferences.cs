using System;
using DingoGameObjectsCMS.RuntimeObjects.Objects;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;
using DingoGameObjectsCMS.RuntimeObjects.Stores;
using Unity.Collections;

namespace DingoGameObjectsCMS.RuntimeObjects.StateSchema
{
    public class RuntimeStateReferences
    {
        private readonly RuntimeStore _ownerStore;
        private readonly GameRuntimeObject _owner;
        private readonly Func<FixedString32Bytes, RuntimeStore> _findStore;
        private readonly Func<RuntimeStore, GameRuntimeObject, bool> _includes;

        public RuntimeStateReferences(RuntimeStore ownerStore, GameRuntimeObject owner, Func<FixedString32Bytes, RuntimeStore> findStore, Func<RuntimeStore, GameRuntimeObject, bool> includes)
        {
            _ownerStore = ownerStore ?? throw new ArgumentNullException(nameof(ownerStore));
            _owner = owner ?? throw new ArgumentNullException(nameof(owner));
            _findStore = findStore ?? throw new ArgumentNullException(nameof(findStore));
            _includes = includes ?? throw new ArgumentNullException(nameof(includes));
        }

        public RuntimePatchCodecContext ForField<T>(RuntimeStateReferenceScope scope, bool allowEmpty) where T : GameRuntimeComponent
        {
            if (scope is not (RuntimeStateReferenceScope.SameStore or RuntimeStateReferenceScope.SameOwner))
                throw new ArgumentOutOfRangeException(nameof(scope));

            var context = new RuntimePersistentPatchCodecContext(
                value =>
                {
                    var store = _findStore(value.StoreId);
                    if (store == null || !store.IsRuntimeInstanceActive(value) || !store.TryTakeRO(value.Id, out var target))
                        throw new InvalidOperationException($"Reference {value.StoreId}/{value.Id} of object {_owner.GUID} is inactive or outside the checkpoint.");

                    Validate<T>(store, target, scope);
                    return new RuntimePatchObjectReference(store.Id, target.GUID);
                },
                reference =>
                {
                    var store = _findStore(reference.StoreId);
                    if (store == null || !store.TryTakeRO(reference.ObjectGuid, out var target))
                        throw new InvalidOperationException($"Checkpoint reference {reference.StoreId}/{reference.ObjectGuid} of object {_owner.GUID} has no prepared target.");

                    Validate<T>(store, target, scope);
                    return target.RuntimeInstance;
                });
            return new RuntimeStateFieldReferenceContext(context, allowEmpty);
        }

        private void Validate<T>(RuntimeStore store, GameRuntimeObject target, RuntimeStateReferenceScope scope) where T : GameRuntimeComponent
        {
            if (!ReferenceEquals(store, _ownerStore) || !_includes(store, target) || !target.GUID.isValid)
                throw new InvalidOperationException($"Reference target {store.Id}/{target.GUID} is outside the checkpoint scope of object {_owner.GUID}.");
            if (target.TakeRO<T>() == null)
                throw new InvalidOperationException($"Reference target {store.Id}/{target.GUID} lacks required component '{typeof(T).FullName}'.");
            if (scope == RuntimeStateReferenceScope.SameOwner && (!store.TryTakeParentRO(target.InstanceId, out var parent) || !ReferenceEquals(parent, _owner)))
                throw new InvalidOperationException($"Reference target {store.Id}/{target.GUID} does not belong to owner {_owner.GUID}.");
        }
    }

    public class RuntimeStateFieldReferenceContext : RuntimePatchCodecContext
    {
        private readonly RuntimePersistentPatchCodecContext _persistent;
        private readonly bool _allowEmpty;

        public override bool SupportsIndependentCanonicalRemap => true;

        public RuntimeStateFieldReferenceContext(RuntimePersistentPatchCodecContext persistent, bool allowEmpty)
        {
            _persistent = persistent;
            _allowEmpty = allowEmpty;
        }

        public override void WriteRuntimeInstance(CanonicalPatchBinaryWriter writer, in RuntimeInstance value)
        {
            RequirePresent(value);
            _persistent.WriteRuntimeInstance(writer, value);
        }

        public override RuntimeInstance ReadRuntimeInstance(CanonicalPatchBinaryReader reader)
        {
            var value = _persistent.ReadRuntimeInstance(reader);
            RequirePresent(value);
            return value;
        }

        public override bool RuntimeInstancesEqual(in RuntimeInstance first, in RuntimeInstance second) => _persistent.RuntimeInstancesEqual(first, second);

        private void RequirePresent(in RuntimeInstance value)
        {
            if (!_allowEmpty && RuntimePersistentPatchCodecContext.IsDefaultRuntimeInstance(value))
                throw new InvalidOperationException("Checkpoint reference requires a target.");
        }
    }
}
