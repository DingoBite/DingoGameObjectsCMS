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
    public static class RuntimeTickInputPerformanceMenu
    {
        public const string MENU = "Technical Tests/Dingo CMS/Benchmarks/Tick Input/Measure Tick Input and Replay Performance";
        public const string TEST_NAME = "DingoGameObjectsCMS.Tests.Editor.RuntimeTickInputPerformanceTests.MeasureInputWindowsAndPreparedReplayDepths";
        public const string XML_PATH = RuntimeTickInputPerformanceTests.RESULT_DIRECTORY + "/input-replay.xml";
        private const string ACTIVE_KEY = "DingoCMS.TickInputPerformance257.Active";
        private static RuntimeTickInputPerformanceCallbacks _callbacks;

        static RuntimeTickInputPerformanceMenu()
        {
            if (SessionState.GetBool(ACTIVE_KEY, false))
            {
                _callbacks = new RuntimeTickInputPerformanceCallbacks();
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
            var callbacks = new RuntimeTickInputPerformanceCallbacks();
            var runner = ScriptableObject.CreateInstance<TestRunnerApi>();
            try
            {
                Directory.CreateDirectory(RuntimeTickInputPerformanceTests.RESULT_DIRECTORY);
                if (File.Exists(RuntimeTickInputPerformanceTests.REPORT_PATH))
                    File.Delete(RuntimeTickInputPerformanceTests.REPORT_PATH);
                if (File.Exists(XML_PATH))
                    File.Delete(XML_PATH);
                SessionState.SetBool(ACTIVE_KEY, true);
                _callbacks = callbacks;
                RuntimeTickInputPerformanceOwner.instance.Attach(runner);
                TestRunnerApi.RegisterTestCallback(callbacks);
                runner.Execute(new ExecutionSettings(new Filter { testMode = TestMode.EditMode, testNames = new[] { TEST_NAME } }));
            }
            catch (Exception exception)
            {
                Debug.LogException(exception);
                Release(callbacks);
            }
        }

        public static void Release(RuntimeTickInputPerformanceCallbacks callbacks)
        {
            TestRunnerApi.UnregisterTestCallback(callbacks);
            if (!ReferenceEquals(_callbacks, callbacks))
                return;
            _callbacks = null;
            SessionState.SetBool(ACTIVE_KEY, false);
            RuntimeTickInputPerformanceOwner.instance.Release();
        }
    }

    public class RuntimeTickInputPerformanceOwner : ScriptableSingleton<RuntimeTickInputPerformanceOwner>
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

    public class RuntimeTickInputPerformanceCallbacks : IErrorCallbacks
    {
        public void RunStarted(ITestAdaptor testsToRun) { }
        public void TestStarted(ITestAdaptor test) { }
        public void TestFinished(ITestResultAdaptor result) { }
        public void OnError(string message) => RuntimeTickInputPerformanceMenu.Release(this);
        public void RunFinished(ITestResultAdaptor result)
        {
            try
            {
                TestRunnerApi.SaveResultToFile(result, RuntimeTickInputPerformanceMenu.XML_PATH);
                Debug.Log($"Tick input/replay performance finished: {result.ResultState}; {RuntimeTickInputPerformanceTests.REPORT_PATH}; XML {RuntimeTickInputPerformanceMenu.XML_PATH}.");
            }
            finally { RuntimeTickInputPerformanceMenu.Release(this); }
        }
    }
}
#endif
