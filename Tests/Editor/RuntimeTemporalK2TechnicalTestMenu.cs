#if UNITY_EDITOR && MIRROR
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
    public static class RuntimeTemporalK2TechnicalTestMenu
    {
        public const string MENU = "DingoCMS/Technical Tests/Run Temporal Protocol Harness";
        public const string ACTIVE_KEY = "DingoCMS.TemporalK2TechnicalTests.Active";
        public const string RESULT_DIRECTORY = "Temp/K2Phase6";
        public const string RESULT_PATH = RESULT_DIRECTORY + "/temporal-k2-technical-tests.xml";
        public const string MEASUREMENT_PATH = RESULT_DIRECTORY + "/temporal-k2-measurements.json";
        public const string MEASUREMENT_TEST = "DingoGameObjectsCMS.Tests.Editor.RuntimeTemporalK2MeasurementTests.MeasureJoinedProtocolTraceAndRecovery";
        public const string HARNESS_TESTS = "DingoGameObjectsCMS.Tests.Editor.RuntimeTemporalK2HarnessTests";
        public const string FAULT_TESTS = "DingoGameObjectsCMS.Tests.Editor.RuntimeTemporalK2FaultTraceTests";
        public const string TRANSPORT_TESTS = "DingoGameObjectsCMS.Tests.Editor.RuntimeTemporalFaultTransportTests";
        private static RuntimeTemporalK2TechnicalTestCallbacks _callbacks;

        static RuntimeTemporalK2TechnicalTestMenu()
        {
            if (SessionState.GetBool(ACTIVE_KEY, false))
            {
                _callbacks = new RuntimeTemporalK2TechnicalTestCallbacks();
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
            var callbacks = new RuntimeTemporalK2TechnicalTestCallbacks();
            var runner = ScriptableObject.CreateInstance<TestRunnerApi>();
            try
            {
                Directory.CreateDirectory(RESULT_DIRECTORY);
                SessionState.SetBool(ACTIVE_KEY, true);
                _callbacks = callbacks;
                RuntimeTemporalK2TechnicalTestOwner.instance.Attach(runner);
                TestRunnerApi.RegisterTestCallback(callbacks);
                var measurementType = typeof(RuntimeTemporalK2MeasurementTests).FullName;
                var tests = new[] { HARNESS_TESTS, FAULT_TESTS, TRANSPORT_TESTS, MEASUREMENT_TEST, measurementType + "." + nameof(RuntimeTemporalK2MeasurementTests.LifetimeBudgetHighWaterIncludesReleasedWorkspaceAndLeaseCharges), measurementType + "." + nameof(RuntimeTemporalK2MeasurementTests.RefusedByteReservationCannotInventALeaseOrHighWater), measurementType + "." + nameof(RuntimeTemporalK2MeasurementTests.ReportPercentilesUseNearestRankAndDoNotTurnUnavailableAllocationsIntoZero) };
                runner.Execute(new ExecutionSettings(new Filter { testMode = TestMode.EditMode, testNames = tests }));
            }
            catch (Exception error)
            {
                Debug.LogException(error);
                Release(callbacks);
            }
        }

        public static void Release(RuntimeTemporalK2TechnicalTestCallbacks callbacks)
        {
            TestRunnerApi.UnregisterTestCallback(callbacks);
            if (!ReferenceEquals(_callbacks, callbacks))
                return;
            _callbacks = null;
            SessionState.SetBool(ACTIVE_KEY, false);
            RuntimeTemporalK2TechnicalTestOwner.instance.Release();
        }
    }

    // Session-only serialization keeps this exact runner alive across Unity domain reload.
    public class RuntimeTemporalK2TechnicalTestOwner : ScriptableSingleton<RuntimeTemporalK2TechnicalTestOwner>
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

    public class RuntimeTemporalK2TechnicalTestCallbacks : IErrorCallbacks
    {
        public void RunStarted(ITestAdaptor testsToRun) { }
        public void TestStarted(ITestAdaptor test) { }
        public void TestFinished(ITestResultAdaptor result) { }

        public void RunFinished(ITestResultAdaptor result)
        {
            try
            {
                Directory.CreateDirectory(RuntimeTemporalK2TechnicalTestMenu.RESULT_DIRECTORY);
                TestRunnerApi.SaveResultToFile(result, RuntimeTemporalK2TechnicalTestMenu.RESULT_PATH);
                Debug.Log($"K2 technical tests finished: {result.ResultState}; XML {RuntimeTemporalK2TechnicalTestMenu.RESULT_PATH}; measurements {RuntimeTemporalK2TechnicalTestMenu.MEASUREMENT_PATH}.");
            }
            finally
            {
                RuntimeTemporalK2TechnicalTestMenu.Release(this);
            }
        }

        public void OnError(string message) => RuntimeTemporalK2TechnicalTestMenu.Release(this);
    }
}
#endif
