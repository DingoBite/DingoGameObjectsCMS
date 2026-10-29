using System;
using System.Collections.Generic;
using DingoGameObjectsCMS.Mirror.Protocol;
using NUnit.Framework;
using Unity.Collections;

namespace DingoGameObjectsCMS.Tests.Editor
{
    public class RuntimeCoherentSampleContractTests
    {
        private const string HASH_A = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        private const string HASH_B = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

        [Test]
        public void DefaultIdentitiesCannotBeAdmittedButBoundaryAndRevisionZeroAreValid()
        {
            Assert.That(default(RuntimeCoherentStreamIdentity).IsValid, Is.False);
            Assert.That(default(RuntimeCoherentSampleIdentity).IsValid, Is.False);
            Assert.That(default(RuntimeCoherentSampleBoundary).IsValid, Is.False);
            Assert.That(default(RuntimeCoherentSampleBase).IsValid, Is.False);
            Assert.That(default(RuntimeCoherentStoreDependency).IsValid, Is.False);
            Assert.That(default(RuntimeCoherentObjectPresence).IsValid, Is.False);
            Assert.That(default(RuntimeCoherentComponentPresence).IsValid, Is.False);
            Assert.That(default(RuntimeCoherentDependency).IsValid, Is.False);
            Assert.That(default(RuntimeCoherentDecodedProof).IsValid, Is.False);
            Assert.That(default(RuntimeCoherentAppliedProof).IsValid, Is.False);
            var manifest = Manifest();
            Assert.That(manifest.Boundary.CompletedTick, Is.Zero);
            Assert.That(manifest.Stores[0].Revision, Is.Zero);
            Assert.Throws<ArgumentException>(() => Manifest(sample: default(RuntimeCoherentSampleIdentity)));
            Assert.Throws<ArgumentException>(() => new RuntimeCoherentSampleIdentity(default, 1));
            Assert.Throws<ArgumentException>(() => new RuntimeCoherentDecodedProof(default, HASH_A));
            Assert.Throws<ArgumentException>(() => new RuntimeCoherentAppliedProof(default, HASH_A));
        }

        [Test]
        public void EqualNumericSequenceDoesNotCrossStreamLifetimes()
        {
            var original = new RuntimeCoherentStreamIdentity(1, 2, 3, 4);
            var changes = new[] { new RuntimeCoherentStreamIdentity(2, 2, 3, 4), new RuntimeCoherentStreamIdentity(1, 3, 3, 4), new RuntimeCoherentStreamIdentity(1, 2, 4, 4), new RuntimeCoherentStreamIdentity(1, 2, 3, 5) };
            var sample = new RuntimeCoherentSampleIdentity(original, 10);
            foreach (var change in changes)
            {
                Assert.That(change, Is.Not.EqualTo(original));
                Assert.That(new RuntimeCoherentSampleIdentity(change, 10), Is.Not.EqualTo(sample));
            }
            Assert.That(new RuntimeCoherentSampleBoundary(1, 2, 3, 0), Is.Not.EqualTo(new RuntimeCoherentSampleBoundary(1, 2, 4, 0)));
            Assert.That(new RuntimeCoherentSampleBoundary(1, 2, 3, 0), Is.Not.EqualTo(new RuntimeCoherentSampleBoundary(1, 3, 3, 0)));
        }

        [Test]
        public void DeltaRequiresEarlierExactStreamBaseAndCannotMasqueradeAsAbsolute()
        {
            var stream = Stream();
            var earlier = new RuntimeCoherentSampleIdentity(stream, 1);
            var current = new RuntimeCoherentSampleIdentity(stream, 2);
            Assert.Throws<ArgumentException>(() => new RuntimeCoherentSampleBase(RuntimeCoherentSampleEncoding.Delta));
            Assert.Throws<ArgumentException>(() => new RuntimeCoherentSampleBase(RuntimeCoherentSampleEncoding.Absolute, earlier));
            Assert.Throws<ArgumentException>(() => new RuntimeCoherentSampleBase(RuntimeCoherentSampleEncoding.Absolute, manifestHash: HASH_A));
            Assert.Throws<ArgumentOutOfRangeException>(() => new RuntimeCoherentSampleBase((RuntimeCoherentSampleEncoding)7));
            Assert.Throws<ArgumentException>(() => Manifest(sample: current, sampleBase: new RuntimeCoherentSampleBase(RuntimeCoherentSampleEncoding.Delta, current, HASH_A)));
            var foreign = new RuntimeCoherentSampleIdentity(new RuntimeCoherentStreamIdentity(1, 2, 3, 5), 1);
            Assert.Throws<ArgumentException>(() => Manifest(sample: current, sampleBase: new RuntimeCoherentSampleBase(RuntimeCoherentSampleEncoding.Delta, foreign, HASH_A)));
            var admitted = Manifest(sample: current, sampleBase: new RuntimeCoherentSampleBase(RuntimeCoherentSampleEncoding.Delta, earlier, HASH_A));
            Assert.That(admitted.Base.Sample, Is.EqualTo(earlier));
            Assert.That(admitted.Base.ManifestHash, Is.EqualTo(HASH_A));
        }

        [Test]
        public void ManifestOwnsAllCollectionsAndPreservesReadOnlyViews()
        {
            var stores = new[] { new RuntimeCoherentStoreDependency(Store("domain"), 0) };
            var objects = new[] { new RuntimeCoherentObjectPresence(Store("domain"), 1, 1, RuntimeCoherentPresence.Present) };
            var components = new[] { new RuntimeCoherentComponentPresence(Store("domain"), 1, 7, 1, RuntimeCoherentPresence.Present) };
            var dependencies = new[] { new RuntimeCoherentDependency(Store("domain"), 1, 9, 0, HASH_A, RuntimeCoherentDependencyStage.Apply) };
            var manifest = Manifest(stores: stores, objects: objects, components: components, dependencies: dependencies);
            var hash = manifest.ManifestHash;
            stores[0] = default;
            objects[0] = default;
            components[0] = default;
            dependencies[0] = default;
            Assert.That(manifest.Stores[0].IsValid, Is.True);
            Assert.That(manifest.Objects[0].IsValid, Is.True);
            Assert.That(manifest.Components[0].IsValid, Is.True);
            Assert.That(manifest.Dependencies[0].IsValid, Is.True);
            Assert.That(manifest.ManifestHash, Is.EqualTo(hash));
            Assert.Throws<NotSupportedException>(() => ((IList<RuntimeCoherentComponentPresence>)manifest.Components)[0] = default);
        }

        [Test]
        public void CanonicalManifestHashIgnoresOnlyCollectionDeclarationOrder()
        {
            var firstStore = Store("a");
            var secondStore = Store("b");
            var stores = new[] { new RuntimeCoherentStoreDependency(secondStore, 2), new RuntimeCoherentStoreDependency(firstStore, 1) };
            var objects = new[] { new RuntimeCoherentObjectPresence(secondStore, 1, 1, RuntimeCoherentPresence.Present), new RuntimeCoherentObjectPresence(firstStore, 2, 1, RuntimeCoherentPresence.Present) };
            var components = new[] { new RuntimeCoherentComponentPresence(secondStore, 1, 7, 1, RuntimeCoherentPresence.Present), new RuntimeCoherentComponentPresence(firstStore, 2, 8, 1, RuntimeCoherentPresence.Present) };
            var dependencies = new[] { new RuntimeCoherentDependency(secondStore, 1, 9, 4, HASH_B, RuntimeCoherentDependencyStage.Apply), new RuntimeCoherentDependency(firstStore, 2, 10, 0, HASH_A, RuntimeCoherentDependencyStage.Decode) };
            var first = Manifest(stores: stores, objects: objects, components: components, dependencies: dependencies);
            Array.Reverse(stores);
            Array.Reverse(objects);
            Array.Reverse(components);
            Array.Reverse(dependencies);
            var second = Manifest(stores: stores, objects: objects, components: components, dependencies: dependencies);
            Assert.That(first.ManifestHash, Is.EqualTo(second.ManifestHash));
            Assert.That(first.Stores[0].Store, Is.EqualTo(firstStore));
            Assert.That(second.Components[0].Store, Is.EqualTo(firstStore));
            components[0] = new RuntimeCoherentComponentPresence(components[0].Store, components[0].ObjectId, components[0].ComponentTypeId, 2, RuntimeCoherentPresence.Present);
            Assert.That(Manifest(stores: stores, objects: objects, components: components, dependencies: dependencies).ManifestHash, Is.Not.EqualTo(first.ManifestHash));
        }

        [Test]
        public void SameSampleIdentityWithDifferentContentOrDependenciesHasDifferentManifest()
        {
            var first = Manifest();
            Assert.That(Manifest(canonicalStateHash: HASH_B).Sample, Is.EqualTo(first.Sample));
            Assert.That(Manifest(canonicalStateHash: HASH_B).ManifestHash, Is.Not.EqualTo(first.ManifestHash));
            Assert.That(Manifest(inputProofHash: HASH_B).ManifestHash, Is.Not.EqualTo(first.ManifestHash));
            Assert.That(Manifest(stores: new[] { new RuntimeCoherentStoreDependency(Store("domain"), 1) }).ManifestHash, Is.Not.EqualTo(first.ManifestHash));
            Assert.That(Manifest(dependencies: new[] { new RuntimeCoherentDependency(Store("domain"), 1, 9, 1, HASH_A, RuntimeCoherentDependencyStage.Decode) }).ManifestHash, Is.Not.EqualTo(first.ManifestHash));
            Assert.That(Manifest(boundary: new RuntimeCoherentSampleBoundary(1, 1, 1, 1)).ManifestHash, Is.Not.EqualTo(first.ManifestHash));
        }

        [Test]
        public void DuplicateStoreGenerationsAndUnboundReferencesAreRejected()
        {
            var store = Store("domain");
            Assert.Throws<ArgumentException>(() => Manifest(stores: Array.Empty<RuntimeCoherentStoreDependency>()));
            Assert.Throws<ArgumentException>(() => Manifest(stores: new[] { new RuntimeCoherentStoreDependency(store, 0), new RuntimeCoherentStoreDependency(store, 0) }));
            Assert.Throws<ArgumentException>(() => Manifest(stores: new[] { new RuntimeCoherentStoreDependency(store, 0), new RuntimeCoherentStoreDependency(Store("domain", 2), 0) }));
            Assert.Throws<ArgumentException>(() => Manifest(objects: new[] { new RuntimeCoherentObjectPresence(Store("foreign"), 1, 1, RuntimeCoherentPresence.Present) }));
            Assert.Throws<ArgumentException>(() => Manifest(dependencies: new[] { new RuntimeCoherentDependency(Store("foreign"), 1, 9, 0, HASH_A, RuntimeCoherentDependencyStage.Apply) }));
            Assert.Throws<ArgumentException>(() => Manifest(stores: new[] { default(RuntimeCoherentStoreDependency) }));
        }

        [Test]
        public void ExplicitTombstonesAndAbsentReservationsDoNotPermitPresentChildren()
        {
            var store = Store("domain");
            var absentObject = new RuntimeCoherentObjectPresence(store, 1, 3, RuntimeCoherentPresence.Absent);
            var absentComponent = new RuntimeCoherentComponentPresence(store, 1, 7, 4, RuntimeCoherentPresence.Absent);
            var tombstone = Manifest(objects: new[] { absentObject }, components: new[] { absentComponent });
            Assert.That(tombstone.Objects[0].Incarnation, Is.EqualTo(3));
            Assert.That(tombstone.Components[0].Incarnation, Is.EqualTo(4));
            Assert.Throws<ArgumentException>(() => Manifest(objects: new[] { absentObject }));
            var reservation = Manifest(objects: new[] { new RuntimeCoherentObjectPresence(store, 1, 0, RuntimeCoherentPresence.Absent) }, components: new[] { new RuntimeCoherentComponentPresence(store, 1, 7, 0, RuntimeCoherentPresence.Absent) });
            Assert.That(reservation.Objects[0].Presence, Is.EqualTo(RuntimeCoherentPresence.Absent));
            var noObject = Array.Empty<RuntimeCoherentObjectPresence>();
            Assert.Throws<ArgumentException>(() => Manifest(objects: noObject));
            Assert.That(Manifest(objects: noObject, components: Array.Empty<RuntimeCoherentComponentPresence>()).Objects.Count, Is.Zero);
        }

        [Test]
        public void DuplicateAndUnknownSelectedSlotsAreRejectedInsteadOfOverwritten()
        {
            var store = Store("domain");
            var first = new RuntimeCoherentComponentPresence(store, 1, 7, 1, RuntimeCoherentPresence.Present);
            var contradictory = new RuntimeCoherentComponentPresence(store, 1, 7, 1, RuntimeCoherentPresence.Absent);
            Assert.Throws<ArgumentException>(() => Manifest(components: new[] { first, contradictory }));
            Assert.Throws<ArgumentException>(() => Manifest(components: new[] { new RuntimeCoherentComponentPresence(store, 1, 99, 1, RuntimeCoherentPresence.Present) }));
            var objectPresence = new RuntimeCoherentObjectPresence(store, 1, 1, RuntimeCoherentPresence.Present);
            Assert.Throws<ArgumentException>(() => Manifest(objects: new[] { objectPresence, objectPresence }));
            var dependency = new RuntimeCoherentDependency(store, 1, 9, 0, HASH_A, RuntimeCoherentDependencyStage.Apply);
            Assert.Throws<ArgumentException>(() => Manifest(dependencies: new[] { dependency, new RuntimeCoherentDependency(store, 1, 9, 1, HASH_B, RuntimeCoherentDependencyStage.Decode) }));
        }

        [Test]
        public void StoreRootSlotsAreSupportedWithoutInventingNetObjectReferences()
        {
            var store = Store("domain");
            var manifest = Manifest(objects: new[] { new RuntimeCoherentObjectPresence(store, 0, 1, RuntimeCoherentPresence.Present) }, components: new[] { new RuntimeCoherentComponentPresence(store, 0, 7, 1, RuntimeCoherentPresence.Present) });
            Assert.That(manifest.Objects[0].ObjectId, Is.Zero);
            Assert.That(manifest.Components[0].ObjectId, Is.Zero);
        }

        [Test]
        public void InvalidPresenceStageAndIdentityCannotEnterManifestViaDefaultValues()
        {
            Assert.Throws<ArgumentException>(() => Manifest(objects: new[] { default(RuntimeCoherentObjectPresence) }));
            Assert.Throws<ArgumentException>(() => Manifest(components: new[] { default(RuntimeCoherentComponentPresence) }));
            Assert.Throws<ArgumentException>(() => Manifest(dependencies: new[] { default(RuntimeCoherentDependency) }));
            Assert.Throws<ArgumentException>(() => new RuntimeCoherentObjectPresence(Store("domain"), 1, 1, (RuntimeCoherentPresence)3));
            Assert.Throws<ArgumentException>(() => new RuntimeCoherentComponentPresence(Store("domain"), 1, 7, 1, (RuntimeCoherentPresence)3));
            Assert.Throws<ArgumentException>(() => new RuntimeCoherentDependency(Store("domain"), 1, 7, 0, HASH_A, (RuntimeCoherentDependencyStage)0));
        }

        [Test]
        public void DecodedAndAppliedProofsAreDistinctMetadataForExactManifest()
        {
            var manifest = Manifest();
            var decoded = new RuntimeCoherentDecodedProof(manifest.Sample, manifest.ManifestHash.ToUpperInvariant());
            var applied = new RuntimeCoherentAppliedProof(manifest.Sample, manifest.ManifestHash);
            Assert.That(decoded.IsValid, Is.True);
            Assert.That(applied.IsValid, Is.True);
            Assert.That(decoded.ManifestHash, Is.EqualTo(applied.ManifestHash));
            Assert.That(typeof(RuntimeCoherentDecodedProof), Is.Not.EqualTo(typeof(RuntimeCoherentAppliedProof)));
            Assert.Throws<ArgumentException>(() => new RuntimeCoherentDecodedProof(manifest.Sample, "short"));
            Assert.Throws<ArgumentException>(() => new RuntimeCoherentAppliedProof(manifest.Sample, "short"));
        }

        private static RuntimeCoherentStreamIdentity Stream() => new(1, 2, 3, 4);
        private static NetStoreRef Store(string id, uint generation = 1) => new(new FixedString32Bytes(id), generation);

        private static RuntimeCoherentSampleManifest Manifest(RuntimeCoherentSampleIdentity? sample = null, RuntimeCoherentSampleBoundary? boundary = null, RuntimeCoherentSampleBase? sampleBase = null, string canonicalStateHash = HASH_A, string inputProofHash = HASH_A, IReadOnlyList<RuntimeCoherentStoreDependency> stores = null, IReadOnlyList<RuntimeCoherentObjectPresence> objects = null, IReadOnlyList<RuntimeCoherentComponentPresence> components = null, IReadOnlyList<RuntimeCoherentDependency> dependencies = null)
        {
            var store = Store("domain");
            return new RuntimeCoherentSampleManifest(sample ?? new RuntimeCoherentSampleIdentity(Stream(), 1), boundary ?? new RuntimeCoherentSampleBoundary(1, 1, 1, 0), sampleBase ?? new RuntimeCoherentSampleBase(RuntimeCoherentSampleEncoding.Absolute), new RuntimeCoherentSampleProfile("test/cohort", 1, HASH_A, "canonical", 1, HASH_B, 7, 8), canonicalStateHash, inputProofHash, stores ?? new[] { new RuntimeCoherentStoreDependency(store, 0) }, objects ?? new[] { new RuntimeCoherentObjectPresence(store, 1, 1, RuntimeCoherentPresence.Present) }, components ?? new[] { new RuntimeCoherentComponentPresence(store, 1, 7, 1, RuntimeCoherentPresence.Present) }, dependencies ?? Array.Empty<RuntimeCoherentDependency>());
        }
    }
}
