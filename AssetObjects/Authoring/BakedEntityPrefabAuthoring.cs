using System;
using System.Collections.Generic;
using Unity.Entities.Serialization;
using UnityEngine;
using UnityEngine.Scripting;
using UnityEngine.Scripting.APIUpdating;
using EntityHash128 = Unity.Entities.Hash128;
using DingoGameObjectsCMS.Serialization;

namespace DingoGameObjectsCMS.AssetObjects.Authoring
{
    [DisallowMultipleComponent, RequireComponent(typeof(GameAssetAuthoring)), AddComponentMenu("Dingo CMS/Baked Entity Prefab")]
    public class BakedEntityPrefabAuthoring : MonoBehaviour
    {
    }

    [ContentTypeName("cms.baked-entity-prefab-converter", FormerNames = new[] { "BakedEntityPrefabConverter" })]
    [Serializable, Preserve]
    [MovedFrom(true, sourceAssembly: "Assembly-CSharp")]
    public class BakedEntityPrefabConverter : GameAssetAuthoringConverter
    {
        [SerializeField, HideInInspector] private EntityPrefabReference _prefab;

        public override Type SourceComponentType => typeof(BakedEntityPrefabAuthoring);

        public override bool Prepare(Component source, Func<UnityEngine.Object, string> resourceGuid)
        {
            var previous = _prefab;
            _prefab = default;
            var guid = resourceGuid(source.gameObject);
            if (Guid.TryParseExact(guid, "N", out _))
                _prefab = new EntityPrefabReference(new EntityHash128(guid));
            return previous != _prefab;
        }

        public override IReadOnlyList<GameAssetComponent> Convert(Component source)
        {
            return new GameAssetComponent[] { new BakedEntityPrefab_GAC { Prefab = _prefab } };
        }
    }
}
