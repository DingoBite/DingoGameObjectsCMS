using System;
using System.Collections.Generic;
using DingoGameObjectsCMS.Stores;
using Unity.Entities;
using UnityEngine;

namespace DingoGameObjectsCMS.Sessions
{
    public readonly struct RuntimeSessionInfo
    {
        public readonly ulong SessionId;
        public readonly string InspectionSessionId;
        public readonly RuntimeExecutionRole Role;
        public readonly RuntimeExecutionPhase Phase;
        public readonly string Label;
        public readonly World World;
        public readonly ulong LifeGeneration;

        internal RuntimeSessionInfo(RuntimeSessionContext context)
        {
            SessionId = context.SessionId;
            InspectionSessionId = context.InspectionSessionId;
            Role = context.Role;
            Phase = context.Execution.Current.Phase;
            Label = context.Label;
            World = context.World;
            LifeGeneration = context.CurrentLife?.LifeGeneration ?? 0;
        }
    }

    public static class RuntimeSessionDirectory
    {
        // static: 5 — live sessions for diagnostics and Editor tools.
        private static readonly List<RuntimeSessionContext> _sessions = new();

        // static: 5 — diagnostics can capture the directory independently of context updates.
        private static readonly object _gate = new();

        // static: 5 — diagnostic observers receive read-only session information.
        public static event Action<RuntimeSessionInfo> Opened;

        // static: 5 — diagnostic observers receive read-only session information.
        public static event Action<RuntimeSessionInfo> Closed;

        public static IReadOnlyList<RuntimeSessionInfo> Capture()
        {
            lock (_gate)
            {
                var sessions = new RuntimeSessionInfo[_sessions.Count];
                for (var i = 0; i < sessions.Length; i++)
                {
                    sessions[i] = new RuntimeSessionInfo(_sessions[i]);
                }
                return Array.AsReadOnly(sessions);
            }
        }

        internal static bool TryFind(ulong sessionId, out RuntimeSessionContext context)
        {
            lock (_gate)
            {
                context = _sessions.Find(session => session.SessionId == sessionId);
                return context != null && !context.IsDisposed;
            }
        }

        internal static void Register(RuntimeSessionContext context)
        {
            lock (_gate)
            {
                _sessions.Add(context);
            }
            Notify(Opened, new RuntimeSessionInfo(context));
        }

        internal static void Unregister(RuntimeSessionContext context)
        {
            lock (_gate)
            {
                if (!_sessions.Remove(context))
                    return;
            }
            Notify(Closed, new RuntimeSessionInfo(context));
        }

        private static void Notify(Action<RuntimeSessionInfo> observers, RuntimeSessionInfo session)
        {
            if (observers == null)
                return;

            foreach (Action<RuntimeSessionInfo> observer in observers.GetInvocationList())
            {
                try
                {
                    observer(session);
                }
                catch (Exception exception)
                {
                    Debug.LogException(exception);
                }
            }
        }
    }
}
