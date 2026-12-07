using System;
using DingoGameObjectsCMS.RuntimeObjects;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;
using DingoGameObjectsCMS.Sessions;
using DingoGameObjectsCMS.Stores;
using Unity.Collections;

namespace DingoGameObjectsCMS.Protocol
{
    public sealed class RuntimeNetworkPatchCodecContext : RuntimePatchCodecContext
    {
        // static: 1 — immutable codec for messages with no runtime object references.
        internal static readonly RuntimeNetworkPatchCodecContext PayloadOnly = new(
            _ => throw new InvalidOperationException("Encoding a runtime object reference requires a session life."),
            _ => throw new InvalidOperationException("Decoding a runtime object reference requires a session life."));

        private readonly Func<RuntimeInstance, NetObjectRef> _encode;
        private readonly Func<NetObjectRef, RuntimeInstance> _decode;
        private readonly bool _supportsIndependentCanonicalRemap;

        public override bool SupportsIndependentCanonicalRemap => _supportsIndependentCanonicalRemap;

        /// <summary>Opt into independent remapping only when both callbacks use immutable mappings and do not depend on callback order.</summary>
        public RuntimeNetworkPatchCodecContext(Func<RuntimeInstance, NetObjectRef> encode, Func<NetObjectRef, RuntimeInstance> decode, bool supportsIndependentCanonicalRemap = false)
        {
            _encode = encode ?? throw new ArgumentNullException(nameof(encode));
            _decode = decode ?? throw new ArgumentNullException(nameof(decode));
            _supportsIndependentCanonicalRemap = supportsIndependentCanonicalRemap;
        }

        public static RuntimeNetworkPatchCodecContext ForActiveRealm(RuntimeSessionContext context, StoreRealm realm)
        {
            if (context == null)
                throw new ArgumentNullException(nameof(context));
            if (context.IsDisposed)
                throw new ObjectDisposedException(nameof(RuntimeSessionContext));
            if (realm != StoreRealm.Server && realm != StoreRealm.Client)
                throw new ArgumentOutOfRangeException(nameof(realm), realm, "Unknown Store realm.");
            return CreateRealmContext(context.Stores, realm);
        }

        public static RuntimeNetworkPatchCodecContext ForLife(RuntimeSessionLife life, StoreRealm realm)
        {
            if (life == null)
                throw new ArgumentNullException(nameof(life));
            if (realm != StoreRealm.Server && realm != StoreRealm.Client)
                throw new ArgumentOutOfRangeException(nameof(realm));
            var registry = life.Context.Stores;
            void RequireCurrentLife()
            {
                if (!life.IsCurrent)
                    throw new InvalidOperationException("Cannot resolve a wire reference from an inactive runtime life.");
            }

            return new RuntimeNetworkPatchCodecContext(value =>
            {
                RequireCurrentLife();
                return EncodeActiveRealm(registry, value, realm);
            }, value =>
            {
                RequireCurrentLife();
                return DecodeActiveRealm(registry, value, realm);
            });
        }

        private static RuntimeNetworkPatchCodecContext CreateRealmContext(RuntimeStoreRegistry registry, StoreRealm realm) => new(value => EncodeActiveRealm(registry, value, realm), value => DecodeActiveRealm(registry, value, realm));

        private static NetObjectRef EncodeActiveRealm(RuntimeStoreRegistry registry, RuntimeInstance value, StoreRealm realm)
        {
            if (!registry.TryGetRuntimeStore(value.StoreId, realm, out var store)
                || !store.IsRuntimeInstanceActive(value)
                || !(realm == StoreRealm.Server ? store.IsAuthoritativeObjectPresent(value.Id) : store.TryTakeRO(value.Id, out _)))
            {
                throw new InvalidOperationException($"Runtime reference '{value.StoreId}/{value.Id}' epoch {value.Epoch} is not active in realm {realm}.");
            }
            return NetObjectRef.FromRuntimeInstance(value, store.StoreGeneration);
        }

        private static RuntimeInstance DecodeActiveRealm(RuntimeStoreRegistry registry, NetObjectRef value, StoreRealm realm)
        {
            if (!registry.TryGetRuntimeStore(value.Store.StoreId, value.Store.StoreGeneration, realm, out var store)
                || !(realm == StoreRealm.Server ? store.IsAuthoritativeObjectPresent(value.ObjectId) : store.TryTakeRO(value.ObjectId, out _)))
            {
                throw new InvalidOperationException($"Network object reference '{value}' is not active in realm {realm}.");
            }
            return value.ToRuntimeInstance(store.Epoch);
        }

        public override void WriteRuntimeInstance(CanonicalPatchBinaryWriter writer, in RuntimeInstance value)
        {
            if (writer == null)
                throw new ArgumentNullException(nameof(writer));
            if (IsDefault(value))
            {
                writer.WriteBoolean(false);
                return;
            }

            var reference = _encode(value);
            if (!reference.IsValid)
                throw new InvalidOperationException($"Runtime reference encoder returned invalid NetObjectRef '{reference}'.");
            writer.WriteBoolean(true);
            writer.WriteString(reference.Store.StoreId.ToString());
            writer.WriteUInt32(reference.Store.StoreGeneration);
            writer.WriteInt64(reference.ObjectId);
        }

        public override RuntimeInstance ReadRuntimeInstance(CanonicalPatchBinaryReader reader)
        {
            if (reader == null)
                throw new ArgumentNullException(nameof(reader));
            if (!reader.ReadBoolean())
                return default;
            var storeId = reader.ReadString();
            if (string.IsNullOrWhiteSpace(storeId))
                throw new FormatException("Network RuntimeInstance reference has an empty StoreId.");
            var reference = new NetObjectRef(
                new NetStoreRef(new Unity.Collections.FixedString32Bytes(storeId), reader.ReadUInt32()),
                reader.ReadInt64());
            if (!reference.IsValid)
                throw new FormatException($"Network RuntimeInstance reference '{reference}' is invalid.");
            return _decode(reference);
        }

        public override bool RuntimeInstancesEqual(in RuntimeInstance first, in RuntimeInstance second)
        {
            var firstDefault = IsDefault(first);
            var secondDefault = IsDefault(second);
            if (firstDefault || secondDefault)
                return firstDefault == secondDefault;
            return _encode(first).Equals(_encode(second));
        }

        public override RuntimeInstance RemapRuntimeInstance(in RuntimeInstance value, RuntimePatchCodecContext targetContext)
        {
            if (targetContext is not RuntimeNetworkPatchCodecContext target)
                return base.RemapRuntimeInstance(value, targetContext);
            if (IsDefault(value))
                return default;
            var reference = _encode(value);
            if (!reference.IsValid)
                throw new InvalidOperationException($"Runtime reference encoder returned invalid NetObjectRef '{reference}'.");
            // Preserve the exact string round trip and validation performed by Write/ReadRuntimeInstance.
            var storeId = reference.Store.StoreId.ToString();
            if (string.IsNullOrWhiteSpace(storeId))
                throw new FormatException("Network RuntimeInstance reference has an empty StoreId.");
            var decoded = new NetObjectRef(new NetStoreRef(new FixedString32Bytes(storeId), reference.Store.StoreGeneration), reference.ObjectId);
            if (!decoded.IsValid)
                throw new FormatException($"Network RuntimeInstance reference '{decoded}' is invalid.");
            return target._decode(decoded);
        }

        private static bool IsDefault(in RuntimeInstance value)
        {
            return value.StoreId.Length == 0 && value.Id == 0 && value.Epoch == 0;
        }
    }
}
