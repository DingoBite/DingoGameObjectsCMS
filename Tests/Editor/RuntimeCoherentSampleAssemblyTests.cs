using System;
using System.Collections.Generic;
using DingoGameObjectsCMS.Mirror.Protocol;
using DingoGameObjectsCMS.RuntimeObjects.Temporal;
using NUnit.Framework;

namespace DingoGameObjectsCMS.Tests.Editor
{
    public class RuntimeCoherentSampleAssemblyTests
    {
        private const string MANIFEST_HASH = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        private const string OTHER_HASH = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

        [Test]
        public void FragmenterOwnsExactPartitionsAndDoesNotExposeMutablePayload()
        {
            var encoded = new byte[] { 1, 2, 3, 4, 5, 6, 7 };
            var fragments = RuntimeCoherentSampleFragmenter.Split(Sample(), MANIFEST_HASH, encoded, 3);
            encoded[0] = 99;
            Assert.That(fragments.Count, Is.EqualTo(3));
            Assert.That(fragments[0].Count, Is.EqualTo(3));
            Assert.That(fragments[2].Offset, Is.EqualTo(6));
            Assert.That(fragments[2].CopyPayload(), Is.EqualTo(new byte[] { 7 }));
            var copy = fragments[0].CopyPayload();
            copy[0] = 90;
            Assert.That(fragments[0].CopyPayload(), Is.EqualTo(new byte[] { 1, 2, 3 }));
            Assert.Throws<NotSupportedException>(() => ((IList<RuntimeCoherentSampleFragment>)fragments)[0] = null);
            var one = RuntimeCoherentSampleFragmenter.Split(Sample(), MANIFEST_HASH, new byte[] { 8 }, int.MaxValue);
            Assert.That(one.Count, Is.EqualTo(1));
            Assert.That(one[0].FragmentBytes, Is.EqualTo(1));
        }

        [Test]
        public void InvalidPartitionsAndDefaultLifetimesAreRejectedBeforeAssembly()
        {
            Assert.Throws<ArgumentException>(() => RuntimeCoherentSampleFragmenter.Split(Sample(), MANIFEST_HASH, Array.Empty<byte>(), 1));
            Assert.Throws<ArgumentException>(() => RuntimeCoherentSampleFragmenter.Split(Sample(), MANIFEST_HASH, new byte[] { 1 }, 0));
            Assert.Throws<ArgumentException>(() => RuntimeCoherentSampleFragmenter.Split(Sample(), MANIFEST_HASH, new byte[RuntimeCoherentSampleFragment.MAX_FRAGMENTS + 1], 1));
            Assert.Throws<ArgumentException>(() => new RuntimeCoherentSampleFragment(default, MANIFEST_HASH, OTHER_HASH, 1, 1, 0, new byte[] { 1 }));
            Assert.Throws<ArgumentException>(() => new RuntimeCoherentSampleFragment(Sample(), MANIFEST_HASH, OTHER_HASH, RuntimeCoherentSampleFragment.MAX_SAMPLE_BYTES + 1, 1, 0, new byte[] { 1 }));
            Assert.Throws<ArgumentException>(() => new RuntimeCoherentSampleFragment(Sample(), MANIFEST_HASH, OTHER_HASH, 3, 2, 2, new byte[] { 1 }));
            Assert.Throws<ArgumentException>(() => new RuntimeCoherentSampleFragment(Sample(), MANIFEST_HASH, OTHER_HASH, 3, 2, 1, new byte[] { 1, 2 }));
            Assert.Throws<ArgumentException>(() => new RuntimeCoherentSampleFragment(Sample(), "invalid", OTHER_HASH, 1, 1, 0, new byte[] { 1 }));
            Assert.Throws<ArgumentException>(() => new RuntimeCoherentSampleAssembler(default, Budget(), Limits()));
            Assert.Throws<ArgumentException>(() => new RuntimeCoherentSampleAssembler(Stream(), Budget(), default));
        }

        [Test]
        public void WholeEncodedCohortHasOneCompletionBarrierAcrossReorderedFragments()
        {
            var encoded = new byte[] { 10, 11, 12, 20, 21, 22, 30, 31 };
            var fragments = RuntimeCoherentSampleFragmenter.Split(Sample(), MANIFEST_HASH, encoded, 3);
            var budget = Budget();
            using var assembler = Assembler(budget);
            Assert.That(assembler.Receive(fragments[2], 0, out var incomplete), Is.EqualTo(RuntimeCoherentSampleAssemblyResult.Staged));
            Assert.That(incomplete, Is.Null);
            Assert.That(assembler.Receive(fragments[0], 1, out incomplete), Is.EqualTo(RuntimeCoherentSampleAssemblyResult.Staged));
            Assert.That(incomplete, Is.Null);
            Assert.That(assembler.Receive(fragments[0], 2, out incomplete), Is.EqualTo(RuntimeCoherentSampleAssemblyResult.Duplicate));
            Assert.That(incomplete, Is.Null);
            Assert.That(assembler.PendingCount, Is.EqualTo(1));
            Assert.That(assembler.Receive(fragments[1], 3, out var complete), Is.EqualTo(RuntimeCoherentSampleAssemblyResult.Complete));
            using (complete)
            {
                Assert.That(complete.Sample, Is.EqualTo(Sample()));
                Assert.That(complete.ManifestHash, Is.EqualTo(MANIFEST_HASH));
                Assert.That(complete.EncodedHash, Is.EqualTo(fragments[0].EncodedHash));
                Assert.That(complete.CopyPayload(), Is.EqualTo(encoded));
                Assert.That(assembler.PendingCount, Is.Zero);
                Assert.That(budget.ActiveReadLeases, Is.EqualTo(1));
                var alteredCopy = complete.CopyPayload();
                alteredCopy[0] = 99;
                Assert.That(complete.CopyPayload()[0], Is.EqualTo(10));
            }
        }

        [Test]
        public void InterleavedSamplesNeverCombineTheirStorePartsOrReemitCompletedBytes()
        {
            var first = Fragments(1, new byte[] { 1, 2, 3, 4 });
            var second = Fragments(2, new byte[] { 5, 6, 7, 8 });
            var budget = Budget();
            using var assembler = Assembler(budget);
            Assert.That(assembler.Receive(first[0], 0, out _), Is.EqualTo(RuntimeCoherentSampleAssemblyResult.Staged));
            Assert.That(assembler.Receive(second[1], 0, out _), Is.EqualTo(RuntimeCoherentSampleAssemblyResult.Staged));
            Assert.That(assembler.Receive(second[0], 1, out var newer), Is.EqualTo(RuntimeCoherentSampleAssemblyResult.Complete));
            using (newer)
            {
                Assert.That(newer.CopyPayload(), Is.EqualTo(new byte[] { 5, 6, 7, 8 }));
                Assert.That(assembler.Receive(second[0], 1, out var duplicate), Is.EqualTo(RuntimeCoherentSampleAssemblyResult.Duplicate));
                Assert.That(duplicate, Is.Null);
            }
            Assert.That(assembler.Receive(first[1], 2, out var older), Is.EqualTo(RuntimeCoherentSampleAssemblyResult.Complete));
            using (older)
            {
                Assert.That(older.CopyPayload(), Is.EqualTo(new byte[] { 1, 2, 3, 4 }));
            }
            Assert.That(assembler.TrackedCount, Is.EqualTo(2));
        }

        [Test]
        public void SameSampleConflictingManifestOrPartitionCannotReplacePendingAssembly()
        {
            var fragments = Fragments();
            var budget = Budget();
            using var assembler = Assembler(budget);
            Assert.That(assembler.Receive(fragments[0], 0, out _), Is.EqualTo(RuntimeCoherentSampleAssemblyResult.Staged));
            var conflict = new RuntimeCoherentSampleFragment(Sample(), OTHER_HASH, fragments[0].EncodedHash, 4, 2, 1, fragments[1].CopyPayload());
            Assert.That(assembler.Receive(conflict, 1, out var complete), Is.EqualTo(RuntimeCoherentSampleAssemblyResult.Conflict));
            Assert.That(complete, Is.Null);
            Assert.That(assembler.PendingCount, Is.Zero);
            Assert.That(assembler.Receive(fragments[1], 2, out _), Is.EqualTo(RuntimeCoherentSampleAssemblyResult.Conflict));
            Assert.That(budget.RetainedBytes, Is.EqualTo(RuntimeCoherentSampleAssembler.OWNER_BYTES + RuntimeCoherentSampleAssemblyEntry.MeasureCertificate(2)));
        }

        [Test]
        public void ChangedDuplicatePayloadIsAConflictBeforeAndAfterCompletion()
        {
            var fragments = Fragments();
            var changed = new RuntimeCoherentSampleFragment(Sample(), MANIFEST_HASH, fragments[0].EncodedHash, 4, 2, 0, new byte[] { 9, 2 });
            using (var pending = Assembler(Budget()))
            {
                Assert.That(pending.Receive(fragments[0], 0, out _), Is.EqualTo(RuntimeCoherentSampleAssemblyResult.Staged));
                Assert.That(pending.Receive(changed, 0, out _), Is.EqualTo(RuntimeCoherentSampleAssemblyResult.Conflict));
            }
            var budget = Budget();
            using var completed = Assembler(budget);
            completed.Receive(fragments[0], 0, out _);
            Assert.That(completed.Receive(fragments[1], 0, out var lease), Is.EqualTo(RuntimeCoherentSampleAssemblyResult.Complete));
            using (lease)
            {
                Assert.That(completed.Receive(changed, 1, out var duplicate), Is.EqualTo(RuntimeCoherentSampleAssemblyResult.Conflict));
                Assert.That(duplicate, Is.Null);
                Assert.That(lease.CopyPayload(), Is.EqualTo(new byte[] { 1, 2, 3, 4 }));
            }
        }

        [Test]
        public void CompleteBytesMustMatchCommonIntegrityHash()
        {
            var fragments = Fragments();
            using var assembler = Assembler(Budget());
            assembler.Receive(fragments[0], 0, out _);
            var corrupt = new RuntimeCoherentSampleFragment(Sample(), MANIFEST_HASH, fragments[1].EncodedHash, 4, 2, 1, new byte[] { 8, 9 });
            Assert.That(assembler.Receive(corrupt, 0, out var result), Is.EqualTo(RuntimeCoherentSampleAssemblyResult.Conflict));
            Assert.That(result, Is.Null);
            Assert.That(assembler.PendingCount, Is.Zero);
        }

        [Test]
        public void PartitionAndEncodedCommitmentCannotChangeForAnExistingSampleIdentity()
        {
            var fragments = Fragments();
            using (var partition = Assembler(Budget()))
            {
                partition.Receive(fragments[0], 0, out _);
                var widened = new RuntimeCoherentSampleFragment(Sample(), MANIFEST_HASH, fragments[0].EncodedHash, 4, 1, 1, new byte[] { 2 });
                Assert.That(partition.Receive(widened, 0, out _), Is.EqualTo(RuntimeCoherentSampleAssemblyResult.Conflict));
            }
            using (var commitment = Assembler(Budget()))
            {
                commitment.Receive(fragments[0], 0, out _);
                var altered = new RuntimeCoherentSampleFragment(Sample(), MANIFEST_HASH, OTHER_HASH, 4, 2, 1, fragments[1].CopyPayload());
                Assert.That(commitment.Receive(altered, 0, out _), Is.EqualTo(RuntimeCoherentSampleAssemblyResult.Conflict));
            }
        }

        [Test]
        public void DuplicatesAndRepairsDoNotRefreshAbsoluteAssemblyLifetime()
        {
            var fragments = Fragments();
            var budget = Budget();
            using var assembler = Assembler(budget);
            assembler.Receive(fragments[0], 0, out _);
            Assert.That(assembler.Receive(fragments[0], 9, out _), Is.EqualTo(RuntimeCoherentSampleAssemblyResult.Duplicate));
            Assert.That(assembler.Receive(fragments[1], 10, out var complete), Is.EqualTo(RuntimeCoherentSampleAssemblyResult.Expired));
            Assert.That(complete, Is.Null);
            Assert.That(assembler.Receive(fragments[0], 11, out _), Is.EqualTo(RuntimeCoherentSampleAssemblyResult.Expired));
            Assert.That(assembler.Expire(20), Is.Zero);
            Assert.That(assembler.PendingCount, Is.Zero);
            Assert.That(assembler.TrackedCount, Is.EqualTo(1));
            Assert.That(budget.RetainedBytes, Is.EqualTo(RuntimeCoherentSampleAssembler.OWNER_BYTES + RuntimeCoherentSampleAssemblyEntry.MeasureCertificate(2)));
            var changedExpiredDuplicate = new RuntimeCoherentSampleFragment(Sample(), MANIFEST_HASH, fragments[0].EncodedHash, 4, 2, 0, new byte[] { 7, 8 });
            Assert.That(assembler.Receive(changedExpiredDuplicate, 20, out _), Is.EqualTo(RuntimeCoherentSampleAssemblyResult.Conflict));
        }

        [Test]
        public void CompletedAndExpiredCertificatesConsumeBoundedSlotsUntilExplicitFloor()
        {
            var budget = Budget();
            using var assembler = new RuntimeCoherentSampleAssembler(Stream(), budget, Limits(tracked: 1, pending: 1));
            var first = Fragments();
            assembler.Receive(first[0], 0, out _);
            Assert.That(assembler.Expire(10), Is.EqualTo(1));
            Assert.That(assembler.Receive(Fragments(2)[0], 10, out _), Is.EqualTo(RuntimeCoherentSampleAssemblyResult.BudgetExceeded));
            Assert.That(assembler.RetireThrough(1), Is.EqualTo(1));
            Assert.That(assembler.Receive(first[0], 10, out _), Is.EqualTo(RuntimeCoherentSampleAssemblyResult.RetiredSample));
            var second = Fragments(2);
            assembler.Receive(second[0], 10, out _);
            Assert.That(assembler.Receive(second[1], 10, out var lease), Is.EqualTo(RuntimeCoherentSampleAssemblyResult.Complete));
            lease.Dispose();
            Assert.That(assembler.Receive(Fragments(3)[0], 10, out _), Is.EqualTo(RuntimeCoherentSampleAssemblyResult.BudgetExceeded));
            Assert.That(assembler.RetireThrough(2), Is.EqualTo(1));
            Assert.That(budget.RetainedBytes, Is.EqualTo(RuntimeCoherentSampleAssembler.OWNER_BYTES));
        }

        [Test]
        public void AdmissionBudgetsRejectBeforeAllocatingNewPendingStorage()
        {
            var first = Fragments();
            var insufficientOwner = new RuntimeTemporalHistoryBudget(RuntimeCoherentSampleAssembler.OWNER_BYTES - 1, 1);
            Assert.Throws<InvalidOperationException>(() => Assembler(insufficientOwner));
            Assert.That(insufficientOwner.RetainedBytes, Is.Zero);
            var tooSmall = new RuntimeTemporalHistoryBudget(RuntimeCoherentSampleAssembler.OWNER_BYTES + 1, 1);
            using (var assembler = Assembler(tooSmall))
            {
                Assert.That(assembler.Receive(first[0], 0, out _), Is.EqualTo(RuntimeCoherentSampleAssemblyResult.BudgetExceeded));
                Assert.That(assembler.TrackedCount, Is.Zero);
                Assert.That(tooSmall.RetainedBytes, Is.EqualTo(RuntimeCoherentSampleAssembler.OWNER_BYTES));
            }
            using (var assembler = new RuntimeCoherentSampleAssembler(Stream(), Budget(), Limits(tracked: 2, pending: 1)))
            {
                assembler.Receive(first[0], 0, out _);
                Assert.That(assembler.Receive(Fragments(2)[0], 0, out _), Is.EqualTo(RuntimeCoherentSampleAssemblyResult.BudgetExceeded));
                Assert.That(assembler.TrackedCount, Is.EqualTo(1));
            }
            using (var assembler = new RuntimeCoherentSampleAssembler(Stream(), Budget(), Limits(sampleBytes: 3)))
            {
                Assert.That(assembler.Receive(first[0], 0, out _), Is.EqualTo(RuntimeCoherentSampleAssemblyResult.BudgetExceeded));
                Assert.That(assembler.TrackedCount, Is.Zero);
            }
            using (var assembler = new RuntimeCoherentSampleAssembler(Stream(), Budget(), Limits(fragments: 1)))
            {
                Assert.That(assembler.Receive(first[0], 0, out _), Is.EqualTo(RuntimeCoherentSampleAssemblyResult.BudgetExceeded));
                Assert.That(assembler.TrackedCount, Is.Zero);
            }
        }

        [Test]
        public void ExhaustedPinCanRetryCompleteAssemblyWithoutLosingOrDuplicatingParts()
        {
            var budget = new RuntimeTemporalHistoryBudget(100_000, 1);
            Assert.That(budget.TryAcquireLease(), Is.EqualTo(RuntimeTemporalHistoryResult.Success));
            using var assembler = Assembler(budget);
            var fragments = Fragments();
            assembler.Receive(fragments[1], 0, out _);
            Assert.That(assembler.Receive(fragments[0], 0, out var blocked), Is.EqualTo(RuntimeCoherentSampleAssemblyResult.LeaseLimitExceeded));
            Assert.That(blocked, Is.Null);
            Assert.That(assembler.PendingCount, Is.EqualTo(1));
            budget.ReleaseLease();
            Assert.That(assembler.Receive(fragments[1], 1, out var complete), Is.EqualTo(RuntimeCoherentSampleAssemblyResult.Complete));
            using (complete)
            {
                Assert.That(complete.CopyPayload(), Is.EqualTo(new byte[] { 1, 2, 3, 4 }));
            }
            Assert.That(assembler.Receive(fragments[0], 1, out _), Is.EqualTo(RuntimeCoherentSampleAssemblyResult.Duplicate));
        }

        [Test]
        public void PinByteBudgetFailureIsNotReportedAsCompletion()
        {
            var fullStagingCharge = RuntimeCoherentSampleAssembler.OWNER_BYTES + RuntimeCoherentSampleAssemblyEntry.MeasureCertificate(2) + RuntimeCoherentSampleAssemblyEntry.MeasureBuffer(4);
            var budget = new RuntimeTemporalHistoryBudget(fullStagingCharge, 1);
            using var assembler = Assembler(budget);
            var fragments = Fragments();
            assembler.Receive(fragments[0], 0, out _);
            Assert.That(assembler.Receive(fragments[1], 0, out var complete), Is.EqualTo(RuntimeCoherentSampleAssemblyResult.BudgetExceeded));
            Assert.That(complete, Is.Null);
            Assert.That(budget.ActiveReadLeases, Is.Zero);
            Assert.That(assembler.PendingCount, Is.EqualTo(1));
            assembler.RetireThrough(1);
            Assert.That(budget.RetainedBytes, Is.EqualTo(RuntimeCoherentSampleAssembler.OWNER_BYTES));
        }

        [Test]
        public void ACallerCannotForgeAnAssemblyPinFromAnUnregisteredPreparedEntry()
        {
            var budget = Budget();
            using var assembler = Assembler(budget);
            var forged = new RuntimeCoherentSampleAssemblyEntry(Fragments()[0], 0) { IntegrityChecked = true, ReceivedCount = 2 };
            Assert.That(assembler.OwnsPreparedEntry(forged, budget), Is.False);
            Assert.Throws<ArgumentException>(() => RuntimeCoherentSampleAssemblyLease.TryAcquirePrepared(assembler, budget, forged, out _));
            Assert.That(budget.RetainedBytes, Is.EqualTo(RuntimeCoherentSampleAssembler.OWNER_BYTES));
            Assert.That(budget.ActiveReadLeases, Is.Zero);
        }

        [Test]
        public void AssemblyPinSurvivesFloorAndRetirementAndContinuesToBoundReplacementOwner()
        {
            var maximum = RuntimeCoherentSampleAssembler.OWNER_BYTES + RuntimeCoherentSampleAssemblyEntry.MeasureCertificate(2) + RuntimeCoherentSampleAssemblyEntry.MeasureBuffer(4) + RuntimeTemporalHistoryBudget.LEASE_BYTES;
            var budget = new RuntimeTemporalHistoryBudget(maximum, 1);
            var fragments = Fragments();
            using var oldOwner = Assembler(budget);
            oldOwner.Receive(fragments[0], 0, out _);
            Assert.That(oldOwner.Receive(fragments[1], 0, out var held), Is.EqualTo(RuntimeCoherentSampleAssemblyResult.Complete));
            oldOwner.RetireThrough(1);
            oldOwner.Retire();
            Assert.That(oldOwner.Receive(fragments[0], 0, out _), Is.EqualTo(RuntimeCoherentSampleAssemblyResult.Retired));
            Assert.That(budget.RetainedBytes, Is.EqualTo(RuntimeCoherentSampleAssemblyEntry.MeasureBuffer(4) + RuntimeTemporalHistoryBudget.LEASE_BYTES));
            Assert.That(budget.RetainedBytes, Is.GreaterThan(held.EncodedBytes + RuntimeTemporalHistoryBudget.LEASE_BYTES + 2L * MANIFEST_HASH.Length * sizeof(char)), "Releasing a certificate cannot free the two hash strings still retained by its complete lease.");
            using var replacement = Assembler(budget);
            Assert.That(replacement.Receive(fragments[0], 0, out _), Is.EqualTo(RuntimeCoherentSampleAssemblyResult.BudgetExceeded));
            Assert.That(held.CopyPayload(), Is.EqualTo(new byte[] { 1, 2, 3, 4 }));
            held.Dispose();
            held.Dispose();
            Assert.That(budget.RetainedBytes, Is.EqualTo(RuntimeCoherentSampleAssembler.OWNER_BYTES));
            Assert.Throws<ObjectDisposedException>(() => held.CopyPayload());
            replacement.Receive(fragments[0], 0, out _);
            Assert.That(replacement.Receive(fragments[1], 0, out var next), Is.EqualTo(RuntimeCoherentSampleAssemblyResult.Complete));
            next.Dispose();
        }

        [Test]
        public void DisposeReleasesIncompleteResourcesAndFencesLateFragments()
        {
            var budget = Budget();
            var assembler = Assembler(budget);
            assembler.Receive(Fragments()[0], 0, out _);
            Assert.That(budget.RetainedBytes, Is.GreaterThan(0));
            assembler.Dispose();
            assembler.Dispose();
            Assert.That(assembler.State, Is.EqualTo(RuntimeCoherentSampleAssemblerState.Disposed));
            Assert.That(assembler.PendingCount, Is.Zero);
            Assert.That(assembler.TrackedCount, Is.Zero);
            Assert.That(budget.RetainedBytes, Is.Zero);
            Assert.That(assembler.Receive(Fragments()[1], 1, out _), Is.EqualTo(RuntimeCoherentSampleAssemblyResult.Retired));
            Assert.That(assembler.Expire(1), Is.Zero);
        }

        [Test]
        public void OtherStreamLifetimesAndInvalidOwnerTimesCannotEnterCurrentAssembly()
        {
            var budget = Budget();
            using var assembler = Assembler(budget);
            var other = RuntimeCoherentSampleFragmenter.Split(new RuntimeCoherentSampleIdentity(new RuntimeCoherentStreamIdentity(1, 2, 3, 5), 1), MANIFEST_HASH, new byte[] { 1 }, 1);
            Assert.That(assembler.Receive(other[0], 0, out _), Is.EqualTo(RuntimeCoherentSampleAssemblyResult.StaleStream));
            Assert.That(assembler.TrackedCount, Is.Zero);
            Assert.That(budget.RetainedBytes, Is.EqualTo(RuntimeCoherentSampleAssembler.OWNER_BYTES));
            assembler.Expire(2);
            Assert.Throws<ArgumentOutOfRangeException>(() => assembler.Expire(1));
            Assert.Throws<ArgumentOutOfRangeException>(() => assembler.Expire(double.NaN));
            Assert.Throws<ArgumentOutOfRangeException>(() => assembler.Expire(double.PositiveInfinity));
        }

        [Test]
        public void SeededReorderingDuplicatesAndLossNeverEmitAnIncompleteSample()
        {
            var encoded = new byte[257];
            var random = new Random(251);
            random.NextBytes(encoded);
            var fragments = RuntimeCoherentSampleFragmenter.Split(Sample(), MANIFEST_HASH, encoded, 13);
            var order = new List<int>();
            for (var index = 0; index < fragments.Count - 1; index++)
            {
                order.Add(index);
                order.Add(index);
            }
            for (var index = order.Count - 1; index > 0; index--)
            {
                var swap = random.Next(index + 1);
                (order[index], order[swap]) = (order[swap], order[index]);
            }
            using var assembler = Assembler(Budget());
            foreach (var index in order)
            {
                var result = assembler.Receive(fragments[index], 0, out var incomplete);
                Assert.That(result, Is.EqualTo(RuntimeCoherentSampleAssemblyResult.Staged).Or.EqualTo(RuntimeCoherentSampleAssemblyResult.Duplicate));
                Assert.That(incomplete, Is.Null);
            }
            Assert.That(assembler.Receive(fragments[fragments.Count - 1], 1, out var complete), Is.EqualTo(RuntimeCoherentSampleAssemblyResult.Complete));
            using (complete)
            {
                Assert.That(complete.CopyPayload(), Is.EqualTo(encoded));
            }
        }

        private static RuntimeCoherentStreamIdentity Stream() => new(1, 2, 3, 4);
        private static RuntimeCoherentSampleIdentity Sample(ulong sequence = 1) => new(Stream(), sequence);
        private static RuntimeTemporalHistoryBudget Budget() => new(100_000, 8);
        private static RuntimeCoherentSampleAssemblyLimits Limits(int tracked = 8, int pending = 4, int sampleBytes = 1024, int fragments = 64) => new(tracked, pending, sampleBytes, fragments, 10);
        private static RuntimeCoherentSampleAssembler Assembler(RuntimeTemporalHistoryBudget budget) => new(Stream(), budget, Limits());
        private static IReadOnlyList<RuntimeCoherentSampleFragment> Fragments(ulong sequence = 1, byte[] encoded = null) => RuntimeCoherentSampleFragmenter.Split(Sample(sequence), MANIFEST_HASH, encoded ?? new byte[] { 1, 2, 3, 4 }, 2);
    }
}
