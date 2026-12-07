#if UNITY_EDITOR
using System;
using DingoGameObjectsCMS.Protocol;
using NUnit.Framework;

namespace DingoGameObjectsCMS.Tests.Editor
{
    public class RuntimeTemporalProtocolNegotiationTests
    {
        [Test]
        public void CurrentReliableOnlyPeersKeepK2FeaturesDisabledThroughHandshake()
        {
            var descriptor = Descriptor();
            var template = Template(descriptor);
            var server = new RuntimeSessionServerHandshake(17, template);
            var client = new RuntimeSessionClientHandshake(23, template);
            client.BeginHello();
            Assert.That(server.ReceiveHello(descriptor, 23).Accepted, Is.True);
            Assert.That(client.ReceiveManifest(server.Manifest.SessionId, server.Manifest.Descriptor, server.Manifest.Assets, server.Manifest.Stores).Accepted, Is.True);
            Assert.That(server.Manifest.Descriptor.SupportedFeatures, Is.EqualTo(RuntimeProtocolFeatures.None));
            Assert.That(RuntimeProtocolCapabilities.IMPLEMENTED_FEATURES, Is.EqualTo(RuntimeProtocolFeatures.TickInput | RuntimeProtocolFeatures.CoherentSamples));
        }

        [Test]
        public void OldDescriptorWireVersionIsRejectedBeforeSessionReadiness()
        {
            var descriptor = Descriptor();
            var other = descriptor;
            other.ProtocolVersion = 6;
            var server = new RuntimeSessionServerHandshake(17, Template(descriptor));
            Assert.That(server.ReceiveHello(other, 23).RejectCode, Is.EqualTo(RuntimeProtocolRejectCode.ProtocolVersionMismatch));
            Assert.That(server.CanCreateReplica, Is.False);
        }

        [TestCase(RuntimeProtocolFeatures.TickInput)]
        [TestCase(RuntimeProtocolFeatures.CoherentSamples)]
        public void RequirementsMustBeSupportedByBothPeers(RuntimeProtocolFeatures feature)
        {
            var requiring = Descriptor();
            requiring.SupportedFeatures = feature;
            requiring.RequiredFeatures = feature;
            var unsupported = requiring;
            unsupported.SupportedFeatures = RuntimeProtocolFeatures.None;
            unsupported.RequiredFeatures = RuntimeProtocolFeatures.None;
            Assert.That(RuntimeSessionDescriptorValidator.Validate(requiring, unsupported), Is.EqualTo(RuntimeProtocolRejectCode.FeatureMismatch));
            Assert.That(RuntimeSessionDescriptorValidator.Validate(unsupported, requiring), Is.EqualTo(RuntimeProtocolRejectCode.FeatureMismatch));
            var supporting = requiring;
            supporting.RequiredFeatures = RuntimeProtocolFeatures.None;
            Assert.That(RuntimeSessionDescriptorValidator.Validate(requiring, supporting), Is.EqualTo(RuntimeProtocolRejectCode.None));
            Assert.That(RuntimeSessionDescriptorValidator.Validate(supporting, requiring), Is.EqualTo(RuntimeProtocolRejectCode.None));
        }

        [TestCase(RuntimeProtocolFeatures.TickInput)]
        [TestCase(RuntimeProtocolFeatures.CoherentSamples)]
        public void ImplementedDeliveryCanBeAdvertisedWithoutEnablingItForOtherPeers(RuntimeProtocolFeatures feature)
        {
            var descriptor = Descriptor();
            descriptor.SupportedFeatures = feature;
            Assert.DoesNotThrow(() => Template(descriptor));
            Assert.DoesNotThrow(() => new RuntimeSessionClientExpectation(descriptor, Array.Empty<RuntimeAssetCatalogEntry>(), new[] { "test" }));
        }

        [Test]
        public void ImplementedTickDeliveryCanBeNegotiatedWithoutAdvertisingCoherentSamples()
        {
            var descriptor = Descriptor();
            descriptor.SupportedFeatures = RuntimeProtocolFeatures.TickInput;
            var server = new RuntimeSessionServerHandshake(17, Template(descriptor));
            Assert.That(server.ReceiveHello(descriptor, 23).Accepted, Is.True);
            Assert.That(server.PeerFeatures, Is.EqualTo(RuntimeProtocolFeatures.TickInput));
            Assert.That((server.PeerFeatures & RuntimeProtocolFeatures.CoherentSamples), Is.EqualTo(RuntimeProtocolFeatures.None));
        }

        [Test]
        public void UnknownFlagsAndRequirementsOutsideOwnSupportAreRejected()
        {
            var descriptor = Descriptor();
            var invalid = descriptor;
            invalid.SupportedFeatures = (RuntimeProtocolFeatures)8;
            Assert.That(RuntimeSessionDescriptorValidator.Validate(descriptor, invalid), Is.EqualTo(RuntimeProtocolRejectCode.FeatureMismatch));
            invalid = descriptor;
            invalid.RequiredFeatures = RuntimeProtocolFeatures.TickInput;
            Assert.That(RuntimeSessionDescriptorValidator.Validate(descriptor, invalid), Is.EqualTo(RuntimeProtocolRejectCode.FeatureMismatch));
        }

        [Test]
        public void RequiredDeliveryCannotOmitItsNegotiatedCatalog()
        {
            var descriptor = Descriptor();
            descriptor.RequiredFeatures = descriptor.SupportedFeatures = RuntimeProtocolFeatures.TickInput;
            descriptor.InputConsumptionCatalogHash = null;
            Assert.That(RuntimeProtocolCapabilities.IsDeclarationValid(descriptor), Is.False);
            descriptor = Descriptor();
            descriptor.RequiredFeatures = descriptor.SupportedFeatures = RuntimeProtocolFeatures.CoherentSamples;
            descriptor.CoherentSampleCatalogHash = null;
            Assert.That(RuntimeProtocolCapabilities.IsDeclarationValid(descriptor), Is.False);
        }

        [Test]
        public void SemanticAndCoherentCatalogsRejectIndependentlyInBothHandshakeDirections()
        {
            var descriptor = Descriptor();
            var other = descriptor;
            other.InputConsumptionCatalogHash = new string('c', 64);
            AssertMismatch(descriptor, other, RuntimeProtocolRejectCode.InputConsumptionCatalogMismatch);
            other = descriptor;
            other.CoherentSampleCatalogHash = new string('d', 64);
            AssertMismatch(descriptor, other, RuntimeProtocolRejectCode.CoherentSampleCatalogMismatch);
        }

        [Test]
        public void IdenticalMalformedNewCatalogHashesAreNotACompatibilityProof()
        {
            var descriptor = Descriptor();
            descriptor.InputConsumptionCatalogHash = "not-a-hash";
            Assert.That(RuntimeSessionDescriptorValidator.Validate(descriptor, descriptor), Is.EqualTo(RuntimeProtocolRejectCode.FeatureMismatch));
            descriptor = Descriptor();
            descriptor.CoherentSampleCatalogHash = " ";
            Assert.That(RuntimeSessionDescriptorValidator.Validate(descriptor, descriptor), Is.EqualTo(RuntimeProtocolRejectCode.FeatureMismatch));
        }

        [Test]
        public void ContentTypeCatalogRejectsDifferentPeersInBothHandshakeDirections()
        {
            var descriptor = Descriptor();
            var other = descriptor;
            other.ContentTypeCatalogHash = new string('f', 64);
            AssertMismatch(descriptor, other, RuntimeProtocolRejectCode.ContentTypeCatalogMismatch);
        }

        [TestCase(null)]
        [TestCase("")]
        [TestCase("not-a-hash")]
        public void ContentTypeCatalogRejectsMissingOrMalformedHashes(string hash)
        {
            var descriptor = Descriptor();
            descriptor.ContentTypeCatalogHash = hash;
            Assert.That(RuntimeSessionDescriptorValidator.Validate(descriptor, descriptor),
                Is.EqualTo(RuntimeProtocolRejectCode.ContentTypeCatalogMismatch));
        }

        [Test]
        public void VersionNineCannotJoinVersionTen()
        {
            var descriptor = Descriptor();
            Assert.That(descriptor.ProtocolVersion, Is.EqualTo(10));
            var other = descriptor;
            other.ProtocolVersion = 9;
            other.RequiredContentHash = null;
            AssertMismatch(descriptor, other, RuntimeProtocolRejectCode.ProtocolVersionMismatch);
        }

        [Test]
        public void DifferentRequiredContentIsRejectedInBothHandshakeDirections()
        {
            var descriptor = Descriptor();
            var other = descriptor;
            other.RequiredContentHash = new string('b', 64);
            AssertMismatch(descriptor, other, RuntimeProtocolRejectCode.RequiredContentMismatch);
        }

        [TestCase(null)]
        [TestCase("")]
        [TestCase("invalid")]
        public void OmittedOrMalformedRequiredContentCannotMatchAPreparedDigest(string digest)
        {
            var descriptor = Descriptor();
            var other = descriptor;
            other.RequiredContentHash = digest;
            AssertMismatch(descriptor, other, RuntimeProtocolRejectCode.RequiredContentMismatch);
        }

        [Test]
        public void CmsHelloAndManifestPreserveNewDescriptorFields()
        {
            var descriptor = Descriptor();
            descriptor.SupportedFeatures = RuntimeProtocolFeatures.TickInput | RuntimeProtocolFeatures.CoherentSamples;
            descriptor.RequiredFeatures = RuntimeProtocolFeatures.TickInput;
            using var writer = new RuntimeWireWriter();
            RuntimeWireCodec.Pack(new RtSessionHello { Descriptor = descriptor, ClientNonce = 23 }, writer);
            var helloReader = new RuntimeWireReader(writer.ToArray());
            Assert.That(RuntimeWireCodec.UnpackId(helloReader, out _), Is.True);
            var hello = helloReader.Read<RtSessionHello>();
            AssertDescriptor(descriptor, hello.Descriptor);
            Assert.That(hello.ClientNonce, Is.EqualTo(23));
            using var manifestWriter = new RuntimeWireWriter();
            RuntimeWireCodec.Pack(new RtSessionManifest { Descriptor = descriptor, SessionId = 17, AssignedConnectionId = 3, Assets = Array.Empty<RuntimeAssetCatalogEntry>(), Stores = Array.Empty<RuntimeStoreCatalogEntry>() }, manifestWriter);
            var manifestReader = new RuntimeWireReader(manifestWriter.ToArray());
            Assert.That(RuntimeWireCodec.UnpackId(manifestReader, out _), Is.True);
            var manifest = manifestReader.Read<RtSessionManifest>();
            AssertDescriptor(descriptor, manifest.Descriptor);
            Assert.That(manifest.SessionId, Is.EqualTo(17));
        }

        private void AssertMismatch(RuntimeSessionDescriptor expected, RuntimeSessionDescriptor actual, RuntimeProtocolRejectCode reject)
        {
            var template = Template(expected);
            var server = new RuntimeSessionServerHandshake(17, template);
            Assert.That(server.ReceiveHello(actual, 23).RejectCode, Is.EqualTo(reject));
            var client = new RuntimeSessionClientHandshake(23, template);
            client.BeginHello();
            Assert.That(RuntimeSessionManifestSnapshot.TryCreate(17, actual, template.Assets, template.Stores, out var manifest, out var error), Is.True, error.Detail);
            Assert.That(client.ReceiveManifest(manifest.SessionId, manifest.Descriptor, manifest.Assets, manifest.Stores).RejectCode, Is.EqualTo(reject));
        }

        private void AssertDescriptor(RuntimeSessionDescriptor expected, RuntimeSessionDescriptor actual)
        {
            Assert.That(actual.ProtocolVersion, Is.EqualTo(RuntimeProtocol.VERSION));
            Assert.That(actual.ContentTypeCatalogHash, Is.EqualTo(expected.ContentTypeCatalogHash));
            Assert.That(actual.RequiredContentHash, Is.EqualTo(expected.RequiredContentHash));
            Assert.That(actual.InputConsumptionCatalogHash, Is.EqualTo(expected.InputConsumptionCatalogHash));
            Assert.That(actual.CoherentSampleCatalogHash, Is.EqualTo(expected.CoherentSampleCatalogHash));
            Assert.That(actual.SupportedFeatures, Is.EqualTo(expected.SupportedFeatures));
            Assert.That(actual.RequiredFeatures, Is.EqualTo(expected.RequiredFeatures));
            Assert.That(RuntimeSessionDescriptorValidator.Validate(expected, actual), Is.EqualTo(RuntimeProtocolRejectCode.None));
        }

        private RuntimeSessionDescriptor Descriptor() => new() { ContentTypeCatalogHash = RuntimeSessionDescriptorTestData.ContentTypeCatalogHash, ProtocolVersion = RuntimeProtocol.VERSION, BuildId = "temporal-protocol-tests", RuntimeSchemaHash = "schema", AssetCatalogHash = RuntimeSessionCatalogHasher.CalculateAssets(Array.Empty<RuntimeAssetCatalogEntry>()), StateStreamCatalogHash = "streams", RequiredContentHash = new string('a', 64), InputCatalogHash = "commands", InputConsumptionCatalogHash = new string('a', 64), CoherentSampleCatalogHash = new string('b', 64) };
        private RuntimeSessionManifestTemplate Template(RuntimeSessionDescriptor descriptor) => new(descriptor, Array.Empty<RuntimeAssetCatalogEntry>(), new[] { new RuntimeStoreCatalogEntry { StoreId = "test", StoreGeneration = 1 } });
    }
}
#endif
