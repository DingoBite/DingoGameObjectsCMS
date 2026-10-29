using System;
using System.Collections.Generic;
using DingoGameObjectsCMS.Mirror.Protocol;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;
using NUnit.Framework;

namespace DingoGameObjectsCMS.Tests.Editor
{
    public class RuntimeCoherentSampleProfileTests
    {
        private const string HASH_A = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        private const string HASH_B = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

        [Test]
        public void StoreOrderingKeepsOrdinalUnicodeAndGenerationSemantics()
        {
            var names = new[] { "same", "same", "a", "z", "\uE000", "\U00010000", "\u00E9", "e\u0301" };
            for (var i = 0; i < names.Length; i++)
            {
                for (var j = 0; j < names.Length; j++)
                {
                    var first = new NetStoreRef(names[i], (uint)(i % 2 + 1));
                    var second = new NetStoreRef(names[j], (uint)(j % 2 + 1));
                    var expected = string.Compare(names[i], names[j], StringComparison.Ordinal);
                    if (expected == 0)
                        expected = first.StoreGeneration.CompareTo(second.StoreGeneration);
                    Assert.That(Math.Sign(RuntimeCoherentSampleCanonical.CompareStores(first, second)), Is.EqualTo(Math.Sign(expected)));
                }
            }
        }

        [Test]
        public void ProfileOwnsSelectedExistingSchemaIdsAndHasCanonicalOrder()
        {
            var ids = new uint[] { 8, 7 };
            var profile = Profile(ids: ids);
            var hash = profile.ProfileHash;
            ids[0] = 99;
            CollectionAssert.AreEqual(new uint[] { 7, 8 }, profile.ComponentTypeIds);
            Assert.That(profile.ProfileHash, Is.EqualTo(hash));
            Assert.That(Profile(ids: new uint[] { 7, 8 }).ProfileHash, Is.EqualTo(hash));
            Assert.That(hash, Is.EqualTo("24d45ed2daf56e35af5912a0130c46882e5eaac42aa5233a49cef51a3ac3907e"), "Format version 1 must preserve its canonical compatibility identity.");
            Assert.Throws<NotSupportedException>(() => ((IList<uint>)profile.ComponentTypeIds)[0] = 99);
        }

        [Test]
        public void ProfileCompatibilityIncludesEncodingVersionHashAndComponentSelection()
        {
            var original = Profile().ProfileHash;
            Assert.That(Profile(version: 2).ProfileHash, Is.Not.EqualTo(original));
            Assert.That(Profile(schemaHash: HASH_B).ProfileHash, Is.Not.EqualTo(original));
            Assert.That(Profile(encodingKey: "other").ProfileHash, Is.Not.EqualTo(original));
            Assert.That(Profile(encodingVersion: 2).ProfileHash, Is.Not.EqualTo(original));
            Assert.That(Profile(encodingHash: HASH_A).ProfileHash, Is.Not.EqualTo(original));
            Assert.That(Profile(ids: new uint[] { 7 }).ProfileHash, Is.Not.EqualTo(original));
            Assert.That(Profile(schemaHash: HASH_A.ToUpperInvariant(), encodingHash: HASH_B.ToUpperInvariant()).ProfileHash, Is.EqualTo(original));
        }

        [Test]
        public void ProfileRejectsAmbiguousOrEmptySchemaSelectionsAndMalformedIdentity()
        {
            Assert.Throws<ArgumentException>(() => Profile(ids: Array.Empty<uint>()));
            Assert.Throws<ArgumentException>(() => Profile(ids: new uint[] { 7, 7 }));
            Assert.Throws<ArgumentException>(() => Profile(ids: new uint[] { 0 }));
            Assert.Throws<ArgumentException>(() => Profile(key: " padded"));
            Assert.Throws<ArgumentException>(() => Profile(encodingKey: ""));
            Assert.Throws<ArgumentException>(() => Profile(schemaHash: "invalid"));
            Assert.Throws<ArgumentException>(() => Profile(encodingHash: "invalid"));
            Assert.Throws<ArgumentOutOfRangeException>(() => Profile(version: 0));
            Assert.Throws<ArgumentOutOfRangeException>(() => Profile(encodingVersion: 0));
        }

        [Test]
        public void RegistryCatalogIsIndependentOfRegistrationOrderAndSealsOwnership()
        {
            var first = new RuntimeCoherentSampleProfileRegistry();
            var second = new RuntimeCoherentSampleProfileRegistry();
            var a = Profile(key: "a");
            var b = Profile(key: "b");
            first.Register(a);
            first.Register(b);
            second.Register(b);
            second.Register(a);
            Assert.That(first.Seal(), Is.EqualTo(second.Seal()));
            Assert.That(first.Count, Is.EqualTo(2));
            Assert.That(first.IsSealed, Is.True);
            Assert.That(first.TryGet("a", out var found), Is.True);
            Assert.That(found, Is.SameAs(a));
            Assert.That(first.TryGet("absent", out _), Is.False);
            Assert.That(first.Seal(), Is.EqualTo(first.CatalogHash));
            Assert.Throws<InvalidOperationException>(() => first.Register(Profile(key: "c")));
        }

        [Test]
        public void RegistryCannotSilentlyReplaceAProfileAndFailedRegistrationLeavesHashIntact()
        {
            var registry = new RuntimeCoherentSampleProfileRegistry();
            registry.Register(Profile());
            Assert.Throws<InvalidOperationException>(() => registry.Register(Profile(version: 2)));
            Assert.That(registry.Count, Is.EqualTo(1));
            var expected = new RuntimeCoherentSampleProfileRegistry();
            expected.Register(Profile());
            Assert.That(registry.Seal(), Is.EqualTo(expected.Seal()));
            var changed = new RuntimeCoherentSampleProfileRegistry();
            changed.Register(Profile(version: 2));
            Assert.That(changed.Seal(), Is.Not.EqualTo(registry.CatalogHash));
        }

        [Test]
        public void EmptyCatalogIsDeterministicAndSealedWithoutProfiles()
        {
            var first = RuntimeCoherentSampleProfileRegistry.CreateEmptySealed();
            var second = RuntimeCoherentSampleProfileRegistry.CreateEmptySealed();
            Assert.That(first.Count, Is.Zero);
            Assert.That(first.IsSealed, Is.True);
            Assert.That(first.CatalogHash, Is.EqualTo(second.CatalogHash));
            Assert.That(first.CatalogHash, Has.Length.EqualTo(64));
            Assert.That(first.TryGet("future", out _), Is.False);
        }

        [Test]
        public void ProfileSelectionResolvesOnlyExistingComponentSchemaRegistry()
        {
            var codecs = new RuntimePatchCodecRegistry(HASH_A);
            var codec = new CanonicalGoldenComponentPatchCodec();
            codecs.Register(codec);
            var profile = Profile(ids: new[] { codec.ComponentTypeId });
            Assert.DoesNotThrow(() => profile.ValidateComponentSchema(codecs));
            Assert.Throws<InvalidOperationException>(() => Profile().ValidateComponentSchema(codecs));
            Assert.Throws<InvalidOperationException>(() => profile.ValidateComponentSchema(new RuntimePatchCodecRegistry(HASH_B)));
            Assert.Throws<ArgumentNullException>(() => profile.ValidateComponentSchema(null));
            var registry = new RuntimeCoherentSampleProfileRegistry();
            registry.Register(profile);
            registry.Seal();
            Assert.DoesNotThrow(() => registry.ValidateComponentSchema(codecs));
        }

        private static RuntimeCoherentSampleProfile Profile(string key = "test/cohort", uint version = 1, string schemaHash = HASH_A, string encodingKey = "canonical", uint encodingVersion = 1, string encodingHash = HASH_B, uint[] ids = null) => new(key, version, schemaHash, encodingKey, encodingVersion, encodingHash, ids ?? new uint[] { 7, 8 });
    }
}
