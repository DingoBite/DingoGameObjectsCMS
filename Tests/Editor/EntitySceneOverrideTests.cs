using System;
using DingoGameObjectsCMS.Editor;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace DingoGameObjectsCMS.Tests.Editor
{
    public class EntitySceneOverrideTests
    {
        [Test]
        public void ApplyingASceneOverrideChangesOnlyTheAddressedPrefabInstance()
        {
            var name = "EntitySceneOverrideTests_" + Guid.NewGuid().ToString("N");
            var directory = "Assets/" + name;
            var active = SceneManager.GetActiveScene();
            var replaceUntitledBatchScene = Application.isBatchMode && string.IsNullOrEmpty(active.path);
            var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, replaceUntitledBatchScene ? NewSceneMode.Single : NewSceneMode.Additive);
            try
            {
                AssetDatabase.CreateFolder("Assets", name);
                var root = new GameObject("Source", typeof(BoxCollider));
                SceneManager.MoveGameObjectToScene(root, scene);
                var prefab = PrefabUtility.SaveAsPrefabAsset(root, directory + "/Source.prefab");
                Object.DestroyImmediate(root);
                var first = ((GameObject)PrefabUtility.InstantiatePrefab(prefab, scene)).GetComponent<BoxCollider>();
                var second = ((GameObject)PrefabUtility.InstantiatePrefab(prefab, scene)).GetComponent<BoxCollider>();
                Assert.That(EditorSceneManager.SaveScene(scene, directory + "/Scene.unity"), Is.True);

                var id = GlobalObjectId.GetGlobalObjectIdSlow(first).ToString();
                Assert.That(EntitySceneOverride.Apply(id, "m_IsTrigger", typeof(BoxCollider).AssemblyQualifiedName, true), Is.True);
                Assert.That(first.isTrigger, Is.True);
                Assert.That(second.isTrigger, Is.False);
                Assert.That(prefab.GetComponent<BoxCollider>().isTrigger, Is.False);
                Assert.That(scene.isDirty, Is.True);
            }
            finally
            {
                if (replaceUntitledBatchScene)
                    EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                else
                {
                    EditorSceneManager.CloseScene(scene, true);
                    if (active.IsValid() && active.isLoaded)
                        SceneManager.SetActiveScene(active);
                }
                AssetDatabase.DeleteAsset(directory);
            }
        }
    }
}
