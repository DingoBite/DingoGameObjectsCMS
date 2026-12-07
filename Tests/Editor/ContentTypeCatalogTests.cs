using System;
using DingoGameObjectsCMS.AssetObjects;
using DingoGameObjectsCMS.Editor;
using DingoGameObjectsCMS.Serialization;
using NUnit.Framework;
using UnityEngine.Scripting.APIUpdating;

namespace DingoGameObjectsCMS.Tests.Editor
{
    public class ContentTypeCatalogTests
    {
        private const string PreviousLedger =
            "// Content type CLR ledger v1, SHA-256: 8c3f6fd321492dcf906edbb227aa598b16275375a350287a03dd8ba318165976\n"
            + "// CLR identity: [\"catalog.alpha\",\"Legacy.Content.PreviousLegacyComponent\",\"Legacy.Content.Assembly\"]\n"
            + "// End content type CLR ledger\n";

        [ContentTypeName("catalog.alpha", FormerNames = new[] { "Zeta", "Alpha" })]
        public class AlphaComponent : GameAssetComponent { }

        [ContentTypeName("catalog.alpha", FormerNames = new[] { "Alpha", "Zeta" })]
        public class RenamedAlphaComponent : GameAssetComponent { }

        [ContentTypeName("catalog.beta", FormerNames = new[] { "Beta" })]
        public class BetaComponent : GameAssetComponent { }

        [ContentTypeName("catalog.gamma", FormerNames = new[] { "Zeta", "Alpha" })]
        public class GammaComponent : GameAssetComponent { }

        [ContentTypeName("catalog.delta", FormerNames = new[] { "Alpha" })]
        public class DeltaComponent : GameAssetComponent { }

        [ContentTypeName("Catalog.Invalid")]
        public class InvalidNameComponent : GameAssetComponent { }

        public class MissingNameComponent : GameAssetComponent { }

        [ContentTypeName("catalog.alpha", FormerNames = new[] { "Alpha", "Zeta" })]
        [MovedFrom(true, "Legacy.Content", "Wrong.Assembly", "PreviousLegacyComponent")]
        public class WronglyMovedAlphaComponent : GameAssetComponent { }

        [ContentTypeName("catalog.alpha", FormerNames = new[] { "Alpha", "Zeta" })]
        [MovedFrom(true, "Legacy.Content", "Legacy.Content.Assembly", "PreviousLegacyComponent")]
        public class MovedAlphaComponent : GameAssetComponent { }

        [Test]
        public void HashUsesOrdinalRowsAndAliasesWithoutClrIdentity()
        {
            var original = new[]
            {
                Entry("catalog.beta", typeof(BetaComponent), "Beta"),
                Entry("catalog.alpha", typeof(AlphaComponent), "Zeta", "Alpha")
            };
            var renamedAndReordered = new[]
            {
                Entry("catalog.alpha", typeof(RenamedAlphaComponent), "Alpha", "Zeta"),
                Entry("catalog.beta", typeof(BetaComponent), "Beta")
            };
            var differentStableName = new[]
            {
                Entry("catalog.gamma", typeof(GammaComponent), "Zeta", "Alpha"),
                Entry("catalog.beta", typeof(BetaComponent), "Beta")
            };

            const string expectedHash =
                "61350bcdcd433403a89b0884ec987884af88f89cf8c74c9501c219f585eea3c6";
            Assert.That(ContentTypeCatalog.CalculateHash(original), Is.EqualTo(expectedHash));
            Assert.That(ContentTypeCatalog.CalculateHash(renamedAndReordered), Is.EqualTo(expectedHash));
            Assert.That(ContentTypeCatalog.CalculateHash(differentStableName), Is.Not.EqualTo(expectedHash));
        }

        [Test]
        public void InstallRejectsAHashThatDisagreesWithValidEntries()
        {
            var entries = new[] { Entry("catalog.beta", typeof(BetaComponent), "Beta") };
            const string wrongHash =
                "0000000000000000000000000000000000000000000000000000000000000000";

            var error = Assert.Throws<InvalidOperationException>(
                () => ContentTypeCatalog.Install(entries, wrongHash));

            Assert.That(error.Message, Does.Contain("hash mismatch"));
            Assert.That(error.Message, Does.Contain(wrongHash));
            Assert.That(error.Message, Does.Contain(ContentTypeCatalog.CalculateHash(entries)));
        }

        [Test]
        public void ValidationAcceptsEntriesMatchingTheirAttributes()
        {
            Assert.That(ContentTypeCatalog.GetKind(typeof(AlphaComponent)), Is.EqualTo(ContentTypeKind.Component));
            Assert.DoesNotThrow(() => ContentTypeCatalog.ValidateEntries(new[]
            {
                Entry("catalog.alpha", typeof(AlphaComponent), "Alpha", "Zeta"),
                Entry("catalog.beta", typeof(BetaComponent), "Beta")
            }));
        }

        [Test]
        public void ValidationRejectsDuplicateActiveNames()
        {
            var entries = new[]
            {
                Entry("catalog.alpha", typeof(AlphaComponent), "Zeta", "Alpha"),
                Entry("catalog.alpha", typeof(RenamedAlphaComponent), "Alpha", "Zeta")
            };

            Assert.That(
                Assert.Throws<InvalidOperationException>(() => ContentTypeCatalog.ValidateEntries(entries)).Message,
                Does.Contain("catalog.alpha"));
        }

        [Test]
        public void ValidationRejectsAliasesSharedByDifferentEntries()
        {
            var entries = new[]
            {
                Entry("catalog.alpha", typeof(AlphaComponent), "Zeta", "Alpha"),
                Entry("catalog.delta", typeof(DeltaComponent), "Alpha")
            };

            Assert.That(
                Assert.Throws<InvalidOperationException>(() => ContentTypeCatalog.ValidateEntries(entries)).Message,
                Does.Contain("Alpha"));
        }

        [Test]
        public void ValidationNamesTheTypeWithMissingAttribute()
        {
            var entries = new[] { Entry("catalog.missing", typeof(MissingNameComponent)) };

            Assert.That(
                Assert.Throws<InvalidOperationException>(() => ContentTypeCatalog.ValidateEntries(entries)).Message,
                Does.Contain(nameof(MissingNameComponent)));
        }

        [Test]
        public void ValidationRejectsInvalidActiveName()
        {
            var entries = new[] { Entry("Catalog.Invalid", typeof(InvalidNameComponent)) };

            Assert.That(
                Assert.Throws<InvalidOperationException>(() => ContentTypeCatalog.ValidateEntries(entries)).Message,
                Does.Contain("Catalog.Invalid"));
        }

        [Test]
        public void ValidationNamesTheTypeWhenTheTableDisagreesWithItsAttribute()
        {
            var entries = new[] { Entry("catalog.alpha", typeof(AlphaComponent), "Alpha") };

            Assert.That(
                Assert.Throws<InvalidOperationException>(() => ContentTypeCatalog.ValidateEntries(entries)).Message,
                Does.Contain(nameof(AlphaComponent)));
        }

        [Test]
        public void GeneratorRequiresExplicitFirstSeedAndProducesIdenticalSourceAfterward()
        {
            var types = new[] { typeof(BetaComponent), typeof(AlphaComponent) };
            var missing = Assert.Throws<InvalidOperationException>(
                () => GenerateSource(types, previousSource: null));
            Assert.That(missing.Message, Does.Contain("explicit first seed"));

            var seeded = GenerateSource(types, previousSource: null, seedLedger: true);
            var regenerated = GenerateSource(
                new[] { typeof(AlphaComponent), typeof(BetaComponent) }, seeded);
            Assert.That(regenerated, Is.EqualTo(seeded));
        }

        [Test]
        public void GeneratorRequiresMovedFromMatchingPreviousClrIdentity()
        {
            foreach (var type in new[] { typeof(AlphaComponent), typeof(WronglyMovedAlphaComponent) })
            {
                var mismatch = Assert.Throws<InvalidOperationException>(
                    () => GenerateSource(new[] { type }, PreviousLedger));
                Assert.That(mismatch.Message, Does.Contain(type.FullName));
                Assert.That(mismatch.Message, Does.Contain(
                    "[MovedFrom(true, sourceNamespace: \"Legacy.Content\", sourceAssembly: \"Legacy.Content.Assembly\", sourceClassName: \"PreviousLegacyComponent\")]"));
            }

            var types = new[] { typeof(MovedAlphaComponent) };
            var moved = GenerateSource(types, PreviousLedger);
            Assert.That(moved, Does.Contain(typeof(MovedAlphaComponent).FullName));
            Assert.That(GenerateSource(types, moved), Is.EqualTo(moved));
        }

        [Test]
        public void GeneratorRejectsCorruptExistingLedgerEvenWithSeedRequested()
        {
            var corrupted = PreviousLedger.Replace("PreviousLegacyComponent", "AlteredLegacyComponent");
            var invalid = Assert.Throws<InvalidOperationException>(
                () => GenerateSource(new[] { typeof(AlphaComponent) }, corrupted, seedLedger: true));
            Assert.That(invalid.Message, Does.Contain("checksum mismatch"));
        }

        private static ContentTypeCatalogEntry Entry(string name, Type type, params string[] formerNames)
        {
            return new ContentTypeCatalogEntry(name, ContentTypeKind.Component, type, formerNames);
        }

        private static string GenerateSource(Type[] types, string previousSource, bool seedLedger = false)
        {
            return ContentTypeNamesGenerator.GenerateSource(
                types, "DingoGameObjectsCMS.Tests.Generated", "GeneratedContentTypes", previousSource, seedLedger);
        }
    }
}
