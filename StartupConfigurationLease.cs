using System;

namespace DingoGameObjectsCMS
{
    internal sealed class StartupConfigurationLease : IDisposable
    {
        // Startup registries accept configuration until a live session starts using them.
        private static readonly object GATE = new();
        private static int _activeUsers;
        private bool _disposed;

        internal static StartupConfigurationLease Acquire(Action validateAndSeal)
        {
            lock (GATE)
            {
                validateAndSeal();
                var lease = new StartupConfigurationLease();
                _activeUsers = checked(_activeUsers + 1);
                return lease;
            }
        }

        internal static void UpdateConfiguration(Action update)
        {
            lock (GATE)
            {
                if (_activeUsers != 0)
                    throw new InvalidOperationException("Startup configuration cannot be installed while runtime sessions are active.");
                update();
            }
        }

        public void Dispose()
        {
            lock (GATE)
            {
                if (_disposed)
                    return;
                _disposed = true;
                _activeUsers--;
            }
        }
    }
}
