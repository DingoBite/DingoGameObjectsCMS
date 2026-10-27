using System;
using System.Collections.Generic;
using DingoGameObjectsCMS.RuntimeObjects.Objects;
using DingoGameObjectsCMS.RuntimeObjects.Stores;
using DingoGameObjectsCMS.Stores;
using Unity.Collections;
using Unity.Entities;
using UnityEngine.Scripting;
using DingoECSUtils.DotsPrefabLibAccess;
using DingoGameObjectsCMS.AssetLibrary;
using DingoGameObjectsCMS.RuntimeObjects.DotsState;

namespace DingoGameObjectsCMS.RuntimeObjects
{
    [Serializable, Preserve]
    public struct RuntimeEntityFactoryTag : IComponentData
    {
    }

    [Serializable, Preserve]
    public struct RuntimeEntityFactoryOwner : IComponentData
    {
        public Entity FactoryRoot;
        public RuntimeInstance FactoryInstance;
    }

    [Serializable, Preserve]
    public struct RuntimeEntityFactoryProductIdentity : IComponentData
    {
        public ulong ProductId;
    }

    [RuntimeDotsDerived]
    [Serializable, Preserve]
    public struct RuntimeEntityFactoryProductDefinition : IComponentData
    {
        public GameAssetIndex AssetIndex;
    }

    public readonly struct RuntimeOwnedEntityPrefab
    {
        internal readonly ComponentTypeSet CleanupComponentTypes;

        public readonly Entity Entity;
        public readonly bool RequiresGraphClone;

        public RuntimeOwnedEntityPrefab(Entity entity)
        {
            Entity = entity;
            CleanupComponentTypes = default;
            RequiresGraphClone = false;
        }

        internal RuntimeOwnedEntityPrefab(
            Entity entity,
            in ComponentTypeSet cleanupComponentTypes, bool requiresGraphClone = false)
        {
            Entity = entity;
            CleanupComponentTypes = cleanupComponentTypes;
            RequiresGraphClone = requiresGraphClone;
        }
    }

    public static class RuntimeEntityFactoryEcbExtensions
    {
        public static Entity CreateOwnedPrefab(this EntityCommandBuffer ownerCommands, EntityManager entityManager, RuntimeStore store, Entity factoryRoot, RuntimeInstance factoryInstance, ulong productId, GameRuntimeObject productDefinition, BakedEntityPrefabLease template)
        {
            return RuntimeBakedEntityFactory.CreateOwnedPrefab(ownerCommands, entityManager, store, factoryRoot, factoryInstance, productId, productDefinition, template);
        }

        public static Entity InstantiateOwnedEntity(this EntityCommandBuffer ownerCommands, EntityManager entityManager, Entity factoryRoot, RuntimeInstance factoryInstance, ulong productId, in RuntimeOwnedEntityPrefab prefab)
        {
            if (!prefab.RequiresGraphClone)
                return ownerCommands.InstantiateOwnedEntity(factoryRoot, factoryInstance, productId, prefab);
            return RuntimeBakedEntityFactory.InstantiateOwnedEntity(ownerCommands, entityManager, factoryRoot, factoryInstance, productId, prefab);
        }

        public static Entity CreateOwnedPrefab(
            this EntityCommandBuffer ownerCommands,
            EntityManager entityManager,
            RuntimeStore store,
            Entity factoryRoot,
            RuntimeInstance factoryInstance,
            ulong productId,
            GameRuntimeObject productDefinition)
        {
            RequireProductId(productId);
            if (productDefinition == null)
            {
                throw new ArgumentNullException(nameof(productDefinition));
            }

            var prefab = entityManager.CreateEntity(
                typeof(Prefab),
                typeof(RuntimeEntityFactoryOwner),
                typeof(RuntimeEntityFactoryProductIdentity));
            entityManager.SetComponentData(
                prefab,
                CreateOwner(factoryRoot, factoryInstance));
            entityManager.SetComponentData(
                prefab,
                new RuntimeEntityFactoryProductIdentity
                {
                    ProductId = productId,
                });
            entityManager.AddComponentData(prefab, new RuntimeEntityFactoryProductDefinition { AssetIndex = productDefinition.RuntimeGameAssetIdentity.AssetIndex });
            try
            {
                using var projectionCommands =
                    new EntityCommandBuffer(Allocator.Temp);
                productDefinition.SetupOwnedEntityProjection(
                    store,
                    projectionCommands,
                    prefab);
                projectionCommands.Playback(entityManager);
            }
            catch
            {
                if (entityManager.Exists(prefab))
                    entityManager.DestroyEntity(prefab);
                throw;
            }

            ownerCommands.AppendToBuffer(
                factoryRoot,
                new LinkedEntityGroup { Value = prefab });
            return prefab;
        }

        public static Entity CreateOwnedEntity(
            this EntityCommandBuffer ecb,
            Entity factoryRoot,
            RuntimeInstance factoryInstance,
            ulong productId)
        {
            RequireProductId(productId);
            var entity = ecb.CreateEntity();
            ecb.AddComponent(
                entity,
                CreateOwner(factoryRoot, factoryInstance));
            ecb.AddComponent(
                entity,
                new RuntimeEntityFactoryProductIdentity
                {
                    ProductId = productId
                });
            ecb.AppendToBuffer(
                factoryRoot,
                new LinkedEntityGroup { Value = entity });
            return entity;
        }

        public static Entity CreateOwnedEntity(
            this EntityCommandBuffer ecb,
            Entity factoryRoot,
            RuntimeInstance factoryInstance,
            ulong productId,
            EntityArchetype archetype)
        {
            RequireProductId(productId);
            var entity = ecb.CreateEntity(archetype);
            ecb.SetComponent(
                entity,
                CreateOwner(factoryRoot, factoryInstance));
            ecb.SetComponent(
                entity,
                new RuntimeEntityFactoryProductIdentity
                {
                    ProductId = productId
                });
            ecb.AppendToBuffer(
                factoryRoot,
                new LinkedEntityGroup { Value = entity });
            return entity;
        }

        public static Entity InstantiateOwnedEntity(
            this EntityCommandBuffer ecb,
            Entity factoryRoot,
            RuntimeInstance factoryInstance,
            ulong productId,
            in RuntimeOwnedEntityPrefab prefab)
        {
            RequireProductId(productId);
            if (prefab.RequiresGraphClone)
                throw new InvalidOperationException("Baked technical graphs require the EntityManager overload during prewarming.");
            var entity = ecb.Instantiate(prefab.Entity);
            if (prefab.CleanupComponentTypes.Length > 0)
            {
                var cleanupComponentTypes =
                    prefab.CleanupComponentTypes;
                ecb.AddComponent(entity, in cleanupComponentTypes);
            }
            ecb.SetComponent(
                entity,
                CreateOwner(factoryRoot, factoryInstance));
            ecb.SetComponent(
                entity,
                new RuntimeEntityFactoryProductIdentity
                {
                    ProductId = productId
                });
            ecb.AppendToBuffer(
                factoryRoot,
                new LinkedEntityGroup { Value = entity });
            return entity;
        }

        public static RuntimeOwnedEntityPrefab CaptureOwnedPrefab(
            EntityManager entityManager,
            Entity prefab)
        {
            const int maxCapturedComponentTypes = 15;
            var cleanupComponentTypes =
                new FixedList128Bytes<ComponentType>();
            using var componentTypes = entityManager.GetComponentTypes(
                prefab,
                Allocator.Temp);
            for (var index = 0; index < componentTypes.Length; index++)
            {
                var componentType = componentTypes[index];
                if (componentType == ComponentType.ReadWrite<RuntimeBakedEntityGraphLease>())
                    continue;
                if (!componentType.IsCleanupComponent
                    && !componentType.IsCleanupBufferComponent
                    && !componentType.IsCleanupSharedComponent)
                {
                    continue;
                }

                if (cleanupComponentTypes.Length
                    == maxCapturedComponentTypes)
                {
                    throw new InvalidOperationException(
                        $"Owned prefab {prefab} projects more than "
                        + $"{maxCapturedComponentTypes} cleanup component "
                        + "types.");
                }
                cleanupComponentTypes.Add(componentType);
            }

            var cleanupSet = cleanupComponentTypes.Length > 0
                ? new ComponentTypeSet(in cleanupComponentTypes)
                : default;
            return new RuntimeOwnedEntityPrefab(prefab, cleanupSet, entityManager.HasComponent<RuntimeBakedEntityGraphLive>(prefab));
        }

        private static RuntimeEntityFactoryOwner CreateOwner(
            Entity factoryRoot,
            RuntimeInstance factoryInstance)
        {
            return new RuntimeEntityFactoryOwner
            {
                FactoryRoot = factoryRoot,
                FactoryInstance = factoryInstance
            };
        }

        private static void RequireProductId(ulong productId)
        {
            if (productId == 0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(productId),
                    "Product id 0 is reserved for the factory root.");
            }
        }
    }

    public class RuntimeEntityFactoryValidationReport
    {
        public readonly GameRuntimeObject RuntimeObject;
        public readonly bool IsFactory;
        public readonly bool HasEntityProjection;
        public readonly ulong MutationRevision;
        public readonly string Error;

        public bool IsValid => string.IsNullOrEmpty(Error);

        public RuntimeEntityFactoryValidationReport(
            GameRuntimeObject runtimeObject,
            bool isFactory,
            bool hasEntityProjection,
            ulong mutationRevision,
            string error)
        {
            RuntimeObject = runtimeObject;
            IsFactory = isFactory;
            HasEntityProjection = hasEntityProjection;
            MutationRevision = mutationRevision;
            Error = error;
        }
    }

    public static class RuntimeEntityFactoryValidator
    {
        public static RuntimeEntityFactoryValidationReport Validate(GameRuntimeObject runtimeObject)
        {
            if (runtimeObject == null)
            {
                return new RuntimeEntityFactoryValidationReport(
                    null,
                    false,
                    false,
                    0,
                    "Runtime entity factory validation requires a runtime object.");
            }

            var isFactory = runtimeObject.IsEntityFactory;
            var hasProjection = runtimeObject.HasEntityProjection;
            var mutationRevision = runtimeObject.EntityFactoryMutationRevision;
            string error = null;
            if (isFactory && hasProjection && mutationRevision != 0)
            {
                error =
                    $"Factory GRO {runtimeObject.InstanceId} in store '{runtimeObject.StoreId}' changed after entity projection (mutation revision {mutationRevision}).";
            }
            if (isFactory
                && hasProjection
                && !HasValidFactoryRoot(runtimeObject, out var rootError))
            {
                error = string.IsNullOrEmpty(error)
                    ? rootError
                    : error + " " + rootError;
            }

            return new RuntimeEntityFactoryValidationReport(
                runtimeObject,
                isFactory,
                hasProjection,
                mutationRevision,
                error);
        }

        private static bool HasValidFactoryRoot(
            GameRuntimeObject runtimeObject,
            out string error)
        {
            error = null;
            if (!RuntimeStores.TryGetRuntimeStore(
                    runtimeObject.StoreId,
                    runtimeObject.Realm,
                    out var store)
                || !store.TryGetEntity(
                    runtimeObject.InstanceId,
                    out var root)
                || store.World == null
                || !store.World.IsCreated)
            {
                error =
                    $"Factory GRO {runtimeObject.InstanceId} in store '{runtimeObject.StoreId}' has no active Entity projection.";
                return false;
            }

            var entityManager = store.World.EntityManager;
            if (!entityManager.Exists(root)
                || !entityManager.HasComponent<RuntimeEntityFactoryTag>(root)
                || !entityManager.HasComponent<
                    RuntimeEntityFactoryProductIdentity>(root)
                || !entityManager.HasBuffer<LinkedEntityGroup>(root))
            {
                error =
                    $"Factory GRO {runtimeObject.InstanceId} in store '{runtimeObject.StoreId}' root is missing its factory signature.";
                return false;
            }

            if (entityManager.GetComponentData<
                    RuntimeEntityFactoryProductIdentity>(root).ProductId != 0)
            {
                error =
                    $"Factory GRO {runtimeObject.InstanceId} in store '{runtimeObject.StoreId}' root must use reserved product id 0.";
                return false;
            }

            var linkedEntities =
                entityManager.GetBuffer<LinkedEntityGroup>(root);
            if (linkedEntities.Length == 0
                || linkedEntities[0].Value != root)
            {
                error =
                    $"Factory GRO {runtimeObject.InstanceId} in store '{runtimeObject.StoreId}' LinkedEntityGroup must contain the root first.";
                return false;
            }

            var expectedOwner = runtimeObject.RuntimeInstance;
            var linkedProducts = new HashSet<Entity>();
            var productIds = new HashSet<ulong>();
            var claimedGraphEntities = new HashSet<Entity> { root };
            for (var i = 1; i < linkedEntities.Length; i++)
            {
                var product = linkedEntities[i].Value;
                if (product == root
                    || !linkedProducts.Add(product))
                {
                    error =
                        $"Factory GRO {runtimeObject.InstanceId} in store '{runtimeObject.StoreId}' LinkedEntityGroup contains a duplicate product.";
                    return false;
                }
                if (!entityManager.Exists(product)
                    || !entityManager.HasComponent<
                        RuntimeEntityFactoryOwner>(product))
                {
                    error =
                        $"Factory GRO {runtimeObject.InstanceId} in store '{runtimeObject.StoreId}' has a linked product without RuntimeEntityFactoryOwner.";
                    return false;
                }

                var owner = entityManager.GetComponentData<
                    RuntimeEntityFactoryOwner>(product);
                if (owner.FactoryRoot != root
                    || !RuntimeInstancesEqual(
                        owner.FactoryInstance,
                        expectedOwner))
                {
                    error =
                        $"Factory GRO {runtimeObject.InstanceId} in store '{runtimeObject.StoreId}' has a linked product with mismatched ownership.";
                    return false;
                }

                if (!entityManager.HasComponent<
                        RuntimeEntityFactoryProductIdentity>(product))
                {
                    error =
                        $"Factory GRO {runtimeObject.InstanceId} in store '{runtimeObject.StoreId}' has a linked product without RuntimeEntityFactoryProductIdentity.";
                    return false;
                }

                var identity = entityManager.GetComponentData<
                    RuntimeEntityFactoryProductIdentity>(product);
                if (identity.ProductId == 0)
                {
                    error =
                        $"Factory GRO {runtimeObject.InstanceId} in store '{runtimeObject.StoreId}' has a product using reserved id 0.";
                    return false;
                }
                if (!productIds.Add(identity.ProductId))
                {
                    error =
                        $"Factory GRO {runtimeObject.InstanceId} in store '{runtimeObject.StoreId}' has duplicate product id {identity.ProductId}.";
                    return false;
                }
                if (entityManager.HasComponent<RuntimeBakedEntityGraphLive>(product))
                {
                    if (!RuntimeBakedEntityFactory.TryValidateGraph(entityManager, product, claimedGraphEntities, out error))
                        return false;
                }
                else if (!claimedGraphEntities.Add(product))
                {
                    error = "A factory product is also owned by another technical graph.";
                    return false;
                }
            }

            using var ownerQuery = entityManager.CreateEntityQuery(
                ComponentType.ReadOnly<RuntimeEntityFactoryOwner>());
            using var ownedProducts =
                ownerQuery.ToEntityArray(Allocator.Temp);
            for (var i = 0; i < ownedProducts.Length; i++)
            {
                var product = ownedProducts[i];
                var owner = entityManager.GetComponentData<
                    RuntimeEntityFactoryOwner>(product);
                if (owner.FactoryRoot == root
                    && !linkedProducts.Contains(product))
                {
                    error =
                        $"Factory GRO {runtimeObject.InstanceId} in store '{runtimeObject.StoreId}' has an owned product outside its LinkedEntityGroup.";
                    return false;
                }
            }

            return true;
        }

        private static bool RuntimeInstancesEqual(
            in RuntimeInstance left,
            in RuntimeInstance right)
        {
            return left.Id == right.Id
                   && left.StoreId.Equals(right.StoreId)
                   && left.Epoch == right.Epoch;
        }
    }
}
