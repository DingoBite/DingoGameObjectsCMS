using System;
using System.Collections.Generic;

namespace DingoGameObjectsCMS.Sessions
{
    public interface IRuntimeSessionDomain : IDisposable
    {
    }

    public sealed class RuntimeSessionDomains
    {
        private readonly Action _requireOwner;
        private readonly List<IRuntimeSessionDomain> _domains = new();

        internal RuntimeSessionDomains(Action requireOwner)
        {
            _requireOwner = requireOwner;
        }

        // Composition declares order through successive calls. The owner closes domains in reverse order.
        public void Attach(IRuntimeSessionDomain domain)
        {
            _requireOwner();
            if (domain == null)
                throw new ArgumentNullException(nameof(domain));
            foreach (var attached in _domains)
            {
                if (ReferenceEquals(attached, domain))
                    throw new InvalidOperationException("This domain is already attached to the owner.");
            }

            _domains.Add(domain);
        }

        internal void Close(List<Exception> failures)
        {
            for (var index = _domains.Count - 1; index >= 0; index--)
            {
                RuntimeSessionCleanup.Run(failures, _domains[index].Dispose);
            }
            _domains.Clear();
        }
    }

    internal static class RuntimeSessionCleanup
    {
        internal static void Run(List<Exception> failures, Action action)
        {
            try
            {
                action();
            }
            catch (Exception exception)
            {
                failures.Add(exception);
            }
        }

        internal static void ThrowIfFailed(List<Exception> failures)
        {
            if (failures.Count != 0)
                throw new AggregateException("Runtime session cleanup failed.", failures);
        }
    }
}
