using System;
using System.Collections.Generic;
using UnityEngine;

namespace DingoGameObjectsCMS.AssetObjects.Authoring
{
    [DisallowMultipleComponent, AddComponentMenu("Dingo CMS/Game Asset Authoring")]
    public class GameAssetAuthoring : MonoBehaviour
    {
        [SerializeReference, SubclassSelector] private List<GameAssetComponent> _components = new();
        [SerializeField] private List<GameAssetAuthoringConverterBinding> _converters = new();
        [SerializeField] private string _assetType;
        [SerializeField] private string _readablePrefabKey;
        [SerializeField, HideInInspector] private string _sourceDefinitionGuid;
        [SerializeField, HideInInspector] private string _runtimeOverrideId;
        [SerializeField, HideInInspector] private string _runtimePlacementId;

        public IReadOnlyList<GameAssetComponent> Components => _components;
        public IReadOnlyList<GameAssetAuthoringConverterBinding> Converters => _converters;
        public string AssetType => _assetType;
        public string ReadablePrefabKey => _readablePrefabKey;
        public string SourceDefinitionGuid => _sourceDefinitionGuid;
        public string RuntimeOverrideId => _runtimeOverrideId;
        public string PlacementId => _runtimePlacementId;

#if UNITY_EDITOR
        public static event Action<GameAssetAuthoring> ValidationRequested;
        public static event Action<GameAssetAuthoring> ResetRequested;

        private void Reset() => ResetRequested?.Invoke(this);

        private void OnValidate() => ValidationRequested?.Invoke(this);
#endif

        public bool SetRuntimeDefinitionSource(string guid, string overrideId = null)
        {
            guid ??= string.Empty;
            overrideId ??= string.Empty;
            if ((_sourceDefinitionGuid ?? string.Empty) == guid && (_runtimeOverrideId ?? string.Empty) == overrideId)
                return false;
            _sourceDefinitionGuid = guid;
            _runtimeOverrideId = overrideId;
            return true;
        }

        public void SetAssetType(string assetType) => _assetType = assetType;

        public bool SetRuntimePlacementId(string placementId)
        {
            placementId ??= string.Empty;
            if ((_runtimePlacementId ?? string.Empty) == placementId)
                return false;
            _runtimePlacementId = placementId;
            return true;
        }

        public void SetComponents(IEnumerable<GameAssetComponent> components)
        {
            _components = components != null ? new List<GameAssetComponent>(components) : new List<GameAssetComponent>();
        }

        public void SetConverters(IEnumerable<GameAssetAuthoringConverterBinding> converters)
        {
            _converters = converters != null ? new List<GameAssetAuthoringConverterBinding>(converters) : new List<GameAssetAuthoringConverterBinding>();
        }
    }
}
