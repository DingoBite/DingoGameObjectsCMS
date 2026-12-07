using System;
using System.Collections.Generic;
using UnityEngine;

namespace DingoGameObjectsCMS.Sessions
{
    /// <summary>Rolls back just the bindings acquired by a failed group of domain preparations.</summary>
    public class RuntimePlacementPreparation : IDisposable
    {
        private readonly RuntimePlacementScope _scope;
        private readonly List<RuntimePlacementBinding> _acquired = new();
        private bool _finished;

        internal RuntimePlacementPreparation(RuntimePlacementScope scope) => _scope = scope;

        public bool TryPrepare(string authoredId, GameObject view, IRuntimePlacementSpawner spawner, out RuntimePlacementBinding binding, out string reason)
        {
            if (_finished)
            {
                binding = null;
                reason = "This placement preparation is closed.";
                return false;
            }
            try
            {
                if (!_scope.TryPrepare(authoredId, view, spawner, out binding, out reason, out var added))
                {
                    Dispose();
                    return false;
                }
                if (_finished)
                {
                    if (added)
                        binding.Dispose();
                    binding = null;
                    reason = $"Preparation of '{authoredId}' was cancelled while its spawner was running.";
                    return false;
                }
                if (added)
                    _acquired.Add(binding);
                return true;
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public bool Commit()
        {
            if (_finished)
                return false;
            if (!_scope.IsCurrent || _acquired.Exists(binding => !binding.IsCurrent))
            {
                Dispose();
                return false;
            }
            _finished = true;
            _acquired.Clear();
            return true;
        }

        public void Dispose()
        {
            if (_finished)
                return;
            _finished = true;
            var failures = new List<Exception>();
            for (var i = _acquired.Count - 1; i >= 0; i--)
            {
                RuntimeSessionCleanup.Run(failures, _acquired[i].Dispose);
            }
            _acquired.Clear();
            RuntimeSessionCleanup.ThrowIfFailed(failures);
        }
    }
}
