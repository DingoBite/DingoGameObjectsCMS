#if UNITY_EDITOR
using System;
using System.IO;
using UnityEditor;
using UnityEditor.TestTools.TestRunner.Api;
using UnityEngine;
using Object = UnityEngine.Object;
using TestMode = UnityEditor.TestTools.TestRunner.Api.TestMode;

namespace DingoGameObjectsCMS.Tests.Editor
{
    [InitializeOnLoad]
    public static class RuntimeTemporalResourcePerformanceMenu
    {
        public const string MENU = "Technical Tests/Dingo CMS/Benchmarks/Measure Temporal Resource Selection";
        public const string TEST_NAME = "DingoGameObjectsCMS.Tests.Editor.RuntimeTemporalStructureTests.ResourceSelectionReferenceComparison";
        public const string RESULT_DIRECTORY = "Temp/K2Performance257Phase4/phase6";
        public const string REPORT_PATH = RESULT_DIRECTORY + "/resource-selection.json";
        public const string XML_PATH = RESULT_DIRECTORY + "/resource-selection.xml";
        private const string ACTIVE_KEY = "DingoCMS.TemporalResourcePerformance257.Active";
        private static RuntimeTemporalResourcePerformanceCallbacks _callbacks;

        static RuntimeTemporalResourcePerformanceMenu()
        {
            if (SessionState.GetBool(ACTIVE_KEY, false))
            {
                _callbacks = new RuntimeTemporalResourcePerformanceCallbacks();
                TestRunnerApi.RegisterTestCallback(_callbacks);
            }
        }

        [MenuItem(MENU, true)]
        public static bool CanRun() => !EditorApplication.isPlayingOrWillChangePlaymode && !EditorApplication.isCompiling && !EditorApplication.isUpdating && !SessionState.GetBool(ACTIVE_KEY, false);

        [MenuItem(MENU)]
        public static void Run()
        {
            if (!CanRun())
                return;
            var callbacks = new RuntimeTemporalResourcePerformanceCallbacks();
            var runner = ScriptableObject.CreateInstance<TestRunnerApi>();
            _callbacks = callbacks;
            RuntimeTemporalResourcePerformanceOwner.instance.Attach(runner);
            try
            {
                Directory.CreateDirectory(RESULT_DIRECTORY);
                if (File.Exists(REPORT_PATH))
                    File.Delete(REPORT_PATH);
                if (File.Exists(XML_PATH))
                    File.Delete(XML_PATH);
                SessionState.SetBool(ACTIVE_KEY, true);
                TestRunnerApi.RegisterTestCallback(callbacks);
                runner.Execute(new ExecutionSettings(new Filter { testMode = TestMode.EditMode, testNames = new[] { TEST_NAME } }));
            }
            catch (Exception exception)
            {
                Debug.LogException(exception);
                Release(callbacks);
            }
        }

        public static void Release(RuntimeTemporalResourcePerformanceCallbacks callbacks)
        {
            TestRunnerApi.UnregisterTestCallback(callbacks);
            if (!ReferenceEquals(_callbacks, callbacks))
                return;
            _callbacks = null;
            SessionState.SetBool(ACTIVE_KEY, false);
            RuntimeTemporalResourcePerformanceOwner.instance.Release();
        }
    }

    public class RuntimeTemporalResourcePerformanceOwner : ScriptableSingleton<RuntimeTemporalResourcePerformanceOwner>
    {
        [SerializeField] private TestRunnerApi _runner;
        public void Attach(TestRunnerApi runner) => _runner = runner;
        public void Release()
        {
            var runner = _runner;
            _runner = null;
            if (runner != null)
                Object.DestroyImmediate(runner);
        }
    }

    public class RuntimeTemporalResourcePerformanceCallbacks : IErrorCallbacks
    {
        public void RunStarted(ITestAdaptor testsToRun) { }
        public void TestStarted(ITestAdaptor test) { }
        public void TestFinished(ITestResultAdaptor result) { }
        public void OnError(string message) => RuntimeTemporalResourcePerformanceMenu.Release(this);
        public void RunFinished(ITestResultAdaptor result)
        {
            try
            {
                TestRunnerApi.SaveResultToFile(result, RuntimeTemporalResourcePerformanceMenu.XML_PATH);
                var report = File.Exists(RuntimeTemporalResourcePerformanceMenu.REPORT_PATH) ? RuntimeTemporalResourcePerformanceMenu.REPORT_PATH : "JSON not produced";
                Debug.Log($"Temporal resource selection finished: {result.ResultState}; {report}; XML {RuntimeTemporalResourcePerformanceMenu.XML_PATH}.");
            }
            finally
            {
                RuntimeTemporalResourcePerformanceMenu.Release(this);
            }
        }
    }
}
#endif
