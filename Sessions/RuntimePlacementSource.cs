using System;
using DingoGameObjectsCMS.RuntimeObjects.Stores;
using UnityEngine;
using UnityEngine.Scripting;

namespace DingoGameObjectsCMS.Sessions
{
    [AttributeUsage(AttributeTargets.Class, Inherited = true), Preserve]
    public class RuntimePlacementPolicyAttribute : Attribute
    {
        public readonly string Role;

        public RuntimePlacementPolicyAttribute(string role) => Role = role;

        internal static string GetRole(Type spawnerType) => (GetCustomAttribute(spawnerType, typeof(RuntimePlacementPolicyAttribute)) as RuntimePlacementPolicyAttribute)?.Role;
    }

    public enum RuntimePlacementOwnership : byte
    {
        Unspecified,
        Pending,
        Local,
        Created,
        Borrowed
    }

    public readonly struct RuntimePlacementSource
    {
        public readonly RuntimeStore Store;
        public readonly long ObjectId;
        public readonly string ElementId;
        public readonly RuntimePlacementOwnership Ownership;
        internal readonly Action Release;

        public static RuntimePlacementSource Local => new(null, 0, RuntimePlacementOwnership.Local);
        public static RuntimePlacementSource Pending => new(null, 0, RuntimePlacementOwnership.Pending);
        public bool HasObject => Ownership == RuntimePlacementOwnership.Created || Ownership == RuntimePlacementOwnership.Borrowed;

        /// <param name="release">Optional cleanup of resources owned by this registration. A borrowing spawner releases only its own projection or subscription.</param>
        public RuntimePlacementSource(RuntimeStore store, long objectId, RuntimePlacementOwnership ownership, string elementId = null, Action release = null)
        {
            Store = store;
            ObjectId = objectId;
            Ownership = ownership;
            ElementId = elementId;
            Release = release;
        }

        internal bool Matches(RuntimePlacementSource other) => ReferenceEquals(Store, other.Store) && ObjectId == other.ObjectId && Ownership == other.Ownership && ElementId == other.ElementId;
    }

    public readonly struct RuntimePlacementAddress : IEquatable<RuntimePlacementAddress>
    {
        public readonly ulong SessionId;
        public readonly ulong LifeGeneration;
        public readonly ulong ScopeId;
        public readonly ulong BindingId;
        public readonly string AuthoredId;
        public readonly string Role;

        public RuntimePlacementAddress(ulong sessionId, ulong lifeGeneration, ulong scopeId, ulong bindingId, string authoredId, string role)
        {
            SessionId = sessionId;
            LifeGeneration = lifeGeneration;
            ScopeId = scopeId;
            BindingId = bindingId;
            AuthoredId = authoredId;
            Role = role;
        }

        public bool Equals(RuntimePlacementAddress other) => SessionId == other.SessionId && LifeGeneration == other.LifeGeneration && ScopeId == other.ScopeId && BindingId == other.BindingId && AuthoredId == other.AuthoredId && Role == other.Role;
        public override bool Equals(object obj) => obj is RuntimePlacementAddress other && Equals(other);
        public override int GetHashCode() => (SessionId, LifeGeneration, ScopeId, BindingId, AuthoredId, Role).GetHashCode();
    }

    public readonly struct RuntimePlacementRequest
    {
        public readonly RuntimePlacementScope Scope;
        public readonly RuntimePlacementAddress Address;
        public readonly GameObject View;
        public RuntimeSessionLife Life => Scope.Registry.Life;

        internal RuntimePlacementRequest(RuntimePlacementScope scope, RuntimePlacementAddress address, GameObject view)
        {
            Scope = scope;
            Address = address;
            View = view;
        }
    }

    public interface IRuntimePlacementSpawner
    {
        /// <summary>On success the registry takes the returned release callback. On failure the domain rolls back its own incomplete work.</summary>
        bool TryPrepare(RuntimePlacementRequest request, out RuntimePlacementSource source, out string reason);
    }
}
