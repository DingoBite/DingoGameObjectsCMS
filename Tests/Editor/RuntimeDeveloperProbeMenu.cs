using System;
using System.IO;
using DingoGameObjectsCMS.Protocol;
using DingoGameObjectsCMS.Sessions;
using DingoGameObjectsCMS.Tests.Fixtures;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;

namespace DingoGameObjectsCMS.Tests.Editor
{
    public static class RuntimeDeveloperProbeMenu
    {
        private const string MENU = "Technical Tests/Dingo CMS/Inspector/Developer Probe/";
        private const string REPORT_PATH = "Temp/DingoCMS/DeveloperProbe.json";
        private const int OWNER = 71;
        private const int GUEST = 72;
        // static: editor technical fixture — survives independent, user-directed requests until close or reload.
        private static RuntimeSessionTestScope _world;
        private static IDisposable _registration;
        private static int _participant;

        [MenuItem(MENU + "Open Test Scene")]
        public static void Open()
        {
            if (_world != null)
                return;
            if (RuntimeSessionDirectory.Capture().Count != 0)
                throw new InvalidOperationException("Open the isolated technical fixture in an Editor without a running CMS session, or install the probe explicitly in the existing technical session.");
            _world = new RuntimeSessionTestScope();
            try
            {
                var store = _world.Session.Stores.GetOrAddRuntimeStore("developer-probe");
                var target = store.Create();
                store.FlushToQuiescence();
                _participant = GUEST;
                _registration = RuntimeDeveloperProbeFixture.Install(_world.Life, store, target.InstanceId, () => _participant, sender => sender == OWNER);
                if (_registration == null)
                    throw new InvalidOperationException("Developer probe registration failed.");
                var address = RuntimeInspectionResult.Address(_world.Life, store, target);
                address["sequence"] = 1;
                Write(new JObject { ["operation"] = RuntimeDeveloperProbeFixture.OPERATION, ["request"] = address, ["initialParticipant"] = "guest" });
                AssemblyReloadEvents.beforeAssemblyReload += Close;
                EditorApplication.playModeStateChanged += OnPlayModeChanged;
            }
            catch
            {
                Close();
                throw;
            }
        }

        [MenuItem(MENU + "Select Authorized Participant")]
        public static void UseOwner() => _participant = OWNER;

        [MenuItem(MENU + "Select Guest Participant")]
        public static void UseGuest() => _participant = GUEST;

        [MenuItem(MENU + "Close Test Scene")]
        public static void Close()
        {
            EditorApplication.playModeStateChanged -= OnPlayModeChanged;
            AssemblyReloadEvents.beforeAssemblyReload -= Close;
            var world = _world;
            _world = null;
            try
            {
                _registration?.Dispose();
            }
            finally
            {
                _registration = null;
                world?.Dispose();
            }
        }

        private static void OnPlayModeChanged(PlayModeStateChange change)
        {
            if (change == PlayModeStateChange.ExitingEditMode || change == PlayModeStateChange.ExitingPlayMode)
                Close();
        }

        private static void Write(JObject report)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(REPORT_PATH));
            File.WriteAllText(REPORT_PATH, report.ToString());
            Debug.Log($"Developer probe fixture address: {Path.GetFullPath(REPORT_PATH)}");
        }
    }
}
