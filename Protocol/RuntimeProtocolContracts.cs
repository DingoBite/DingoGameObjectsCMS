using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using DingoGameObjectsCMS.RuntimeObjects.Commands;
using DingoGameObjectsCMS.RuntimeObjects.Replay;
using Unity.Collections;
using UnityEngine.Scripting;

namespace DingoGameObjectsCMS.Protocol
{
    public static class RuntimeProtocol
    {
        public const ushort VERSION = 10;
        public const int BASELINE_CHUNK_BYTES = 32 * 1024;
        public const int MAX_BASELINE_BYTES = 16 * 1024 * 1024;
        public const int MAX_BASELINE_CHUNKS = ushort.MaxValue;
        public const double BASELINE_TIMEOUT_SECONDS = 10d;
        public const int MAX_PENDING_ENVELOPES = 256;
        public const int MAX_PENDING_ENVELOPE_BYTES = 4 * 1024 * 1024;
        public const int MAX_JOURNAL_BATCH_ENTRIES = 1_024;
        public const int MAX_JOURNAL_BATCH_BYTES = 1024 * 1024;
        public const int MAX_PENDING_JOURNAL_ENTRIES = 16 * 1_024;
        public const int MAX_PENDING_JOURNAL_BYTES = 16 * 1024 * 1024;
        public const int MAX_RELIABLE_DELTA_BATCH_BYTES = 32 * 1024;
        public const int MAX_INPUT_RECEIPT_STORES = 1_024;
        public const int MAX_SERVER_COMMAND_BYTES = RuntimeCommandSchemaRegistry.MAX_COMMAND_PAYLOAD_BYTES;
    }

    [Flags]
    public enum RuntimeProtocolFeatures : uint { None = 0, TickInput = 1, CoherentSamples = 2 }

    public static class RuntimeProtocolCapabilities
    {
        public const RuntimeProtocolFeatures KNOWN_FEATURES = RuntimeProtocolFeatures.TickInput | RuntimeProtocolFeatures.CoherentSamples;
        public const RuntimeProtocolFeatures IMPLEMENTED_FEATURES = RuntimeProtocolFeatures.TickInput | RuntimeProtocolFeatures.CoherentSamples;

        public static bool IsDeclarationValid(in RuntimeSessionDescriptor descriptor)
        {
            if (((descriptor.SupportedFeatures | descriptor.RequiredFeatures) & ~KNOWN_FEATURES) != 0 || (descriptor.RequiredFeatures & ~descriptor.SupportedFeatures) != 0)
                return false;
            if (!IsCatalogHash(descriptor.InputConsumptionCatalogHash) || !IsCatalogHash(descriptor.CoherentSampleCatalogHash))
                return false;
            if ((descriptor.SupportedFeatures & RuntimeProtocolFeatures.TickInput) != 0 && (string.IsNullOrEmpty(descriptor.InputCatalogHash) || string.IsNullOrEmpty(descriptor.InputConsumptionCatalogHash)))
                return false;
            if ((descriptor.RequiredFeatures & RuntimeProtocolFeatures.CoherentSamples) != 0 && string.IsNullOrEmpty(descriptor.CoherentSampleCatalogHash))
                return false;
            return true;
        }

        public static void RequireImplemented(in RuntimeSessionDescriptor descriptor)
        {
            if (!IsDeclarationValid(descriptor) || (descriptor.SupportedFeatures & ~IMPLEMENTED_FEATURES) != 0)
                throw new InvalidOperationException("Local protocol descriptor advertises invalid or unimplemented capabilities.");
        }

        private static bool IsCatalogHash(string value) => string.IsNullOrEmpty(value) || RuntimeReplayHash.IsSha256Hex(value);
    }

    public readonly struct RuntimeReliableDeltaTransportEnvelope
    {
        public readonly ulong SessionId;
        public readonly NetStoreRef Store;
        public readonly ulong BaselineId;
        public readonly ulong DeliverySequence;
        public readonly ulong FromRevision;
        public readonly ulong ToRevision;
        public readonly RuntimeStoreDeltaKind Kind;

        internal readonly byte[] PayloadBuffer;
        public int PayloadBytes => PayloadBuffer?.Length ?? 0;

        public RuntimeReliableDeltaTransportEnvelope(
            ulong sessionId,
            in NetStoreRef store,
            ulong baselineId,
            ulong deliverySequence,
            ulong fromRevision,
            ulong toRevision,
            byte[] payload,
            RuntimeStoreDeltaKind kind = RuntimeStoreDeltaKind.Mutation)
        {
            SessionId = sessionId;
            Store = store;
            BaselineId = baselineId;
            DeliverySequence = deliverySequence;
            FromRevision = fromRevision;
            ToRevision = toRevision;
            Kind = kind;
            PayloadBuffer = payload ?? Array.Empty<byte>();
        }
    }

    public delegate bool RuntimeReliableDeltaTransportBudgetCheck(
        in RuntimeReliableDeltaTransportEnvelope envelope);

    public delegate int RuntimeBaselineChunkPayloadBudget(
        in RuntimeBaselineChunk header);

    public delegate bool RuntimeCommandTransportBudgetCheck(ulong sessionId, in RuntimeCommandEnvelope envelope);

    [Serializable, Preserve]
    public struct RuntimeSessionDescriptor
    {
        public ushort ProtocolVersion;
        public string BuildId;
        public string RuntimeSchemaHash;
        public string AssetCatalogHash;
        public string ResourceCatalogHash;
        public string StateStreamCatalogHash;
        public string InputCatalogHash;
        public string CommandCatalogHash;
        public string ServerCommandCatalogHash;
        public string InputConsumptionCatalogHash;
        public string CoherentSampleCatalogHash;
        public RuntimeProtocolFeatures SupportedFeatures;
        public RuntimeProtocolFeatures RequiredFeatures;
        public string ContentTypeCatalogHash;
        // Set by profiles that prepare a mandatory dependency set before opening a session.
        public string RequiredContentHash;
    }

    [Serializable, Preserve]
    public struct RuntimeAssetCatalogEntry
    {
        public uint AssetNetId;
        public string ExactKey;
        public string AssetGuid;
        public string MaterializedContentHash;
    }

    [Serializable, Preserve]
    public struct RuntimeStoreCatalogEntry
    {
        public FixedString32Bytes StoreId;
        public uint StoreGeneration;
    }

    public enum RuntimeProtocolRejectCode : byte
    {
        None = 0,
        ProtocolVersionMismatch = 1,
        BuildMismatch = 2,
        RuntimeSchemaMismatch = 3,
        AssetCatalogMismatch = 4,
        StateStreamCatalogMismatch = 5,
        InvalidManifest = 6,
        SessionNotReady = 7,
        InvalidStore = 8,
        InvalidEnvelope = 9,
        CommandRejected = 10,
        InputCatalogMismatch = 11,
        CommandCatalogMismatch = 12,
        FeatureMismatch = 13,
        InputConsumptionCatalogMismatch = 14,
        CoherentSampleCatalogMismatch = 15,
        ContentTypeCatalogMismatch = 16,
        RequiredContentMismatch = 17,
    }

    public static class RuntimeSessionDescriptorValidator
    {
        public static RuntimeProtocolRejectCode Validate(in RuntimeSessionDescriptor expected, in RuntimeSessionDescriptor actual)
        {
            if (actual.ProtocolVersion != RuntimeProtocol.VERSION || actual.ProtocolVersion != expected.ProtocolVersion)
                return RuntimeProtocolRejectCode.ProtocolVersionMismatch;
            if (!RuntimeProtocolCapabilities.IsDeclarationValid(expected) || !RuntimeProtocolCapabilities.IsDeclarationValid(actual) || (expected.RequiredFeatures & ~actual.SupportedFeatures) != 0 || (actual.RequiredFeatures & ~expected.SupportedFeatures) != 0)
                return RuntimeProtocolRejectCode.FeatureMismatch;
            if (!EqualsRequired(expected.BuildId, actual.BuildId))
                return RuntimeProtocolRejectCode.BuildMismatch;
            if (!EqualsRequired(expected.RuntimeSchemaHash, actual.RuntimeSchemaHash))
                return RuntimeProtocolRejectCode.RuntimeSchemaMismatch;
            if (!RuntimeReplayHash.IsSha256Hex(expected.ContentTypeCatalogHash)
                || !string.Equals(expected.ContentTypeCatalogHash, actual.ContentTypeCatalogHash, StringComparison.Ordinal))
                return RuntimeProtocolRejectCode.ContentTypeCatalogMismatch;
            if (!RequiredContentMatches(expected.RequiredContentHash, actual.RequiredContentHash))
                return RuntimeProtocolRejectCode.RequiredContentMismatch;
            if (!EqualsRequired(expected.AssetCatalogHash, actual.AssetCatalogHash))
                return RuntimeProtocolRejectCode.AssetCatalogMismatch;
            if (!EqualsOptionalExact(expected.ResourceCatalogHash, actual.ResourceCatalogHash))
                return RuntimeProtocolRejectCode.AssetCatalogMismatch;
            if (!EqualsRequired(expected.StateStreamCatalogHash, actual.StateStreamCatalogHash))
                return RuntimeProtocolRejectCode.StateStreamCatalogMismatch;
            if (!EqualsOptionalExact(expected.InputCatalogHash, actual.InputCatalogHash))
                return RuntimeProtocolRejectCode.InputCatalogMismatch;
            if (!EqualsOptionalExact(expected.CommandCatalogHash, actual.CommandCatalogHash) || !EqualsOptionalExact(expected.ServerCommandCatalogHash, actual.ServerCommandCatalogHash))
                return RuntimeProtocolRejectCode.CommandCatalogMismatch;
            if (!EqualsOptionalExact(expected.InputConsumptionCatalogHash, actual.InputConsumptionCatalogHash))
                return RuntimeProtocolRejectCode.InputConsumptionCatalogMismatch;
            if (!EqualsOptionalExact(expected.CoherentSampleCatalogHash, actual.CoherentSampleCatalogHash))
                return RuntimeProtocolRejectCode.CoherentSampleCatalogMismatch;
            return RuntimeProtocolRejectCode.None;
        }

        private static bool RequiredContentMatches(string expected, string actual)
        {
            if (string.IsNullOrEmpty(expected) && string.IsNullOrEmpty(actual))
                return true;
            return RuntimeReplayHash.IsSha256Hex(expected) && string.Equals(expected, actual, StringComparison.Ordinal);
        }

        private static bool EqualsRequired(string expected, string actual)
        {
            return !string.IsNullOrWhiteSpace(expected)
                   && !string.IsNullOrWhiteSpace(actual)
                   && string.Equals(expected, actual, StringComparison.Ordinal);
        }

        private static bool EqualsOptionalExact(string expected, string actual)
        {
            if (string.IsNullOrWhiteSpace(expected) && string.IsNullOrWhiteSpace(actual))
                return true;
            return !string.IsNullOrWhiteSpace(expected)
                   && !string.IsNullOrWhiteSpace(actual)
                   && string.Equals(expected, actual, StringComparison.Ordinal);
        }
    }

    public static class RuntimeSessionCatalogHasher
    {
        public static string Calculate(
            IEnumerable<RuntimeAssetCatalogEntry> assets,
            IEnumerable<RuntimeStoreCatalogEntry> stores)
        {
            var assetArray = assets?.OrderBy(value => value.AssetNetId).ToArray()
                             ?? throw new ArgumentNullException(nameof(assets));
            var storeArray = stores?.OrderBy(value => value.StoreId.ToString(), StringComparer.Ordinal).ToArray()
                             ?? throw new ArgumentNullException(nameof(stores));

            Validate(assetArray, storeArray);
            return CalculateValidatedAssets(assetArray);
        }

        public static string CalculateAssets(IEnumerable<RuntimeAssetCatalogEntry> assets)
        {
            var assetArray = assets?.OrderBy(value => value.AssetNetId).ToArray()
                             ?? throw new ArgumentNullException(nameof(assets));
            ValidateAssets(assetArray);
            return CalculateValidatedAssets(assetArray);
        }

        private static string CalculateValidatedAssets(RuntimeAssetCatalogEntry[] assetArray)
        {

            var builder = new StringBuilder();
            foreach (var asset in assetArray)
            {
                builder.Append("asset|")
                    .Append(asset.AssetNetId).Append('|')
                    .Append(asset.ExactKey).Append('|')
                    .Append(asset.AssetGuid).Append('|')
                    .Append(asset.MaterializedContentHash).Append('\n');
            }

            using var sha = SHA256.Create();
            var hash = sha.ComputeHash(Encoding.UTF8.GetBytes(builder.ToString()));
            return ToHex(hash);
        }

        private static void Validate(RuntimeAssetCatalogEntry[] assets, RuntimeStoreCatalogEntry[] stores)
        {
            ValidateAssets(assets);
            var storeIds = new HashSet<FixedString32Bytes>();
            foreach (var store in stores)
            {
                if (store.StoreId.Length == 0 || store.StoreGeneration == 0 || !storeIds.Add(store.StoreId))
                    throw new InvalidOperationException($"Store catalog contains invalid or duplicate store '{store.StoreId}'.");
            }
        }

        private static void ValidateAssets(RuntimeAssetCatalogEntry[] assets)
        {
            var assetIds = new HashSet<uint>();
            foreach (var asset in assets)
            {
                if (asset.AssetNetId == 0 || !assetIds.Add(asset.AssetNetId))
                    throw new InvalidOperationException($"Asset catalog contains invalid or duplicate net id '{asset.AssetNetId}'.");
                if (string.IsNullOrWhiteSpace(asset.ExactKey)
                    || string.IsNullOrWhiteSpace(asset.AssetGuid)
                    || string.IsNullOrWhiteSpace(asset.MaterializedContentHash))
                    throw new InvalidOperationException($"Asset catalog entry '{asset.AssetNetId}' is incomplete.");
            }

        }

        internal static string ToHex(byte[] value)
        {
            var builder = new StringBuilder(value.Length * 2);
            for (var i = 0; i < value.Length; i++)
                builder.Append(value[i].ToString("x2"));
            return builder.ToString();
        }
    }
}
