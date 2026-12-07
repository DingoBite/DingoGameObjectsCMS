using System;
using Unity.Entities;

namespace DingoGameObjectsCMS.Sessions
{
    [DisableAutoCreation]
    internal partial class RuntimeSessionWorldBinding : SystemBase
    {
        private RuntimeSessionContext _context;

        internal static void Attach(World world, RuntimeSessionContext context)
        {
            if (world == null || !world.IsCreated)
                throw new ArgumentException("A runtime session requires an active ECS World.", nameof(world));

            var binding = world.GetOrCreateSystemManaged<RuntimeSessionWorldBinding>();
            if (binding._context != null)
                throw new InvalidOperationException($"ECS World '{world.Name}' is already bound to a runtime session.");

            binding._context = context;
        }

        internal static void Detach(World world, RuntimeSessionContext context)
        {
            var binding = GetBinding(world);
            if (binding != null && ReferenceEquals(binding._context, context))
                binding._context = null;
        }

        internal static bool TryGet(World world, out RuntimeSessionContext context)
        {
            var current = GetBinding(world)?._context;
            if (current == null || current.IsDisposed || current.IsWorldClosing || !ReferenceEquals(current.World, world))
            {
                context = null;
                return false;
            }

            context = current;
            return true;
        }

        internal static bool TryGetStores(World world, out RuntimeStoreRegistry stores) =>
            TryGetStores(world, out stores, out _);

        internal static bool TryGetStores(World world, out RuntimeStoreRegistry stores, out ulong sessionId)
        {
            if (TryGet(world, out var context) && context.CurrentLife?.IsCurrent == true)
            {
                stores = context.Stores;
                sessionId = context.SessionId;
                return true;
            }

            stores = null;
            sessionId = 0;
            return false;
        }

#if UNITY_EDITOR
        internal static RuntimeSessionContext GetAttachedContextForTests(World world) => GetBinding(world)?._context;
#endif

        private static RuntimeSessionWorldBinding GetBinding(World world) =>
            world is { IsCreated: true } ? world.GetExistingSystemManaged<RuntimeSessionWorldBinding>() : null;

        protected override void OnUpdate()
        {
        }

        protected override void OnDestroy()
        {
            var context = _context;
            _context = null;
            // Entities disallows World system lookup during OnDestroy. The binding is already detached.
            context?.CloseFromWorld(World);
        }
    }
}
