using System;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;
using DingoGameObjectsCMS.Stores;
using Unity.Entities;

namespace DingoGameObjectsCMS.Sessions
{
    public sealed class RuntimeSessionOptions
    {
        public RuntimeExecutionRole Role { get; }
        public World World { get; }
        public GameAssetRuntimeEnvironment Content { get; }
        public RuntimeDeterministicIdentityState? DeterministicIdentity { get; }
        public string Label { get; }

        // Pass null identity state to use the existing GUID-based allocator.
        public RuntimeSessionOptions(RuntimeExecutionRole role, World world, GameAssetRuntimeEnvironment content, RuntimeDeterministicIdentityState? deterministicIdentity, string label = null)
        {
            Role = role;
            World = world ?? throw new ArgumentNullException(nameof(world));
            Content = content ?? throw new ArgumentNullException(nameof(content));
            DeterministicIdentity = deterministicIdentity;
            Label = label;
        }
    }
}
