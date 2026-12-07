using System;
using System.IO;
using System.Linq;
using System.Text;
using DingoGameObjectsCMS.RuntimeObjects.Replay;
using NUnit.Framework;

namespace DingoGameObjectsCMS.Tests.Editor
{
    public class RuntimeDurableCheckpointJournalTests
    {
        private string _directory;
        private Guid _stream;
        private RuntimeDurableCheckpointJournal _journal;

        [SetUp]
        public void SetUp()
        {
            _directory = Path.Combine(Path.GetTempPath(), "cms-durable-journal-" + Guid.NewGuid().ToString("N"));
            _stream = Guid.NewGuid();
            _journal = new RuntimeDurableCheckpointJournal(_directory, _stream);
        }

        [TearDown]
        public void TearDown()
        {
            if (Directory.Exists(_directory))
                Directory.Delete(_directory, recursive: true);
        }

        [Test]
        public void ExactCutsPreserveSameTickCursorOrderAndCoveredOperationReceipts()
        {
            var initial = Snapshot(40, 0, 25);
            var first = Operation(41, 1, 35, "credit");
            var second = Operation(41, 2, 29, "spend");
            _journal.CommitCheckpoint(initial);
            _journal.CommitConfirmed(first);
            _journal.CommitConfirmed(second);

            var reader = new RuntimeDurableCheckpointJournal(_directory, _stream);
            var initialCut = reader.ReadThrough(new RuntimeDurableBoundary(40, 0));
            Assert.That(initialCut.Records, Is.Empty);
            Assert.That(initialCut.Checkpoint.OverallHash, Is.EqualTo(initial.OverallHash));
            var firstCut = reader.ReadThrough(new RuntimeDurableBoundary(41, 1));
            Assert.That(firstCut.Records.Select(record => record.OperationId), Is.EqualTo(new[] { first.OperationId }));
            var lastCut = reader.ReadThrough(new RuntimeDurableBoundary(41, 2));
            Assert.That(lastCut.Records.Select(record => record.OperationId), Is.EqualTo(new[] { first.OperationId, second.OperationId }));
            Assert.That(lastCut.VerifiedBoundary, Is.EqualTo(new RuntimeDurableBoundary(41, 2)));

            _journal.CommitCheckpoint(second.AfterState);
            var covered = reader.ReadThrough(new RuntimeDurableBoundary(41, 2));
            Assert.That(covered.Checkpoint.OverallHash, Is.EqualTo(second.AfterState.OverallHash));
            Assert.That(covered.Records, Is.Empty);
            Assert.That(reader.ReadThrough(new RuntimeDurableBoundary(40, 0)).Checkpoint.OverallHash, Is.EqualTo(initial.OverallHash));
            Assert.That(reader.TryGetConfirmed(first.OperationId, first.RequestDigest, out var prior), Is.True);
            Assert.That(prior.Outcome, Is.EqualTo(first.Outcome));
            Assert.That(prior.AfterState.OverallHash, Is.EqualTo(first.AfterState.OverallHash));
            Assert.That(_journal.CommitConfirmed(first).AfterState.OverallHash, Is.EqualTo(first.AfterState.OverallHash));
            Assert.That(Directory.EnumerateFiles(_directory, "record.*.rdj").Count(), Is.EqualTo(2));

            var conflict = Assert.Throws<RuntimeDurableCheckpointException>(() => reader.TryGetConfirmed(first.OperationId, Hash("changed"), out _));
            Assert.That(conflict.Failure, Is.EqualTo(RuntimeDurableCheckpointFailure.Conflict));
            Assert.That(conflict.LastVerifiedBoundary, Is.EqualTo(new RuntimeDurableBoundary(41, 2)));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void InterruptedTempKeepsPriorCheckpointAndDoesNotConfirmTheNextBoundary(bool interruptCheckpoint)
        {
            var initial = Snapshot(40, 0, 25);
            var next = Operation(41, interruptCheckpoint ? 0ul : 1ul, 35, "next");
            var old = new RuntimeDurableBoundary(40, 0);
            var requested = new RuntimeDurableBoundary(next.AfterState.CompletedTick, next.AfterState.Cursor);
            _journal.CommitCheckpoint(initial);
            void Interrupt(string temporary, string final)
            {
                Assert.That(File.Exists(temporary), Is.True);
                Assert.That(new FileInfo(temporary).Length, Is.GreaterThan(0));
                Assert.That(File.Exists(final), Is.False);
                throw new IOException("simulated interruption before promotion");
            }

            _journal.BeforePromotion += Interrupt;
            void PublishNext()
            {
                if (interruptCheckpoint)
                    _journal.CommitCheckpoint(next.AfterState);
                else
                    _journal.CommitConfirmed(next);
            }

            Assert.Throws<IOException>(PublishNext);
            _journal.BeforePromotion -= Interrupt;
            var reader = new RuntimeDurableCheckpointJournal(_directory, _stream);
            var previous = reader.ReadThrough(old);
            Assert.That(previous.Checkpoint.OverallHash, Is.EqualTo(initial.OverallHash));
            Assert.That(previous.IncompleteTemporaryFiles.Count, Is.EqualTo(1));
            var missing = Assert.Throws<RuntimeDurableCheckpointException>(() => reader.ReadThrough(requested));
            Assert.That(missing.Failure, Is.EqualTo(RuntimeDurableCheckpointFailure.Missing));
            Assert.That(missing.LastVerifiedBoundary, Is.EqualTo(old));

            PublishNext();
            Assert.That(reader.ReadThrough(requested).VerifiedBoundary, Is.EqualTo(requested));
            Assert.That(reader.ReadThrough(old).Checkpoint.OverallHash, Is.EqualTo(initial.OverallHash));
        }

        [Test]
        public void MissingCorruptAndConflictingTailReportsTheLastVerifiedBoundary()
        {
            var initial = Snapshot(40, 0, 25);
            var first = Operation(41, 1, 35, "credit");
            var second = Operation(42, 2, 29, "spend");
            _journal.CommitCheckpoint(initial);
            _journal.CommitConfirmed(first);
            _journal.CommitConfirmed(second);
            var paths = Directory.GetFiles(_directory, "record.*.rdj").OrderBy(path => path, StringComparer.Ordinal).ToArray();

            var target = new RuntimeDurableBoundary(42, 2);
            var firstBoundary = new RuntimeDurableBoundary(41, 1);
            var original = File.ReadAllBytes(paths[1]);
            var corrupt = (byte[])original.Clone();
            corrupt[0] ^= 0x01;
            File.WriteAllBytes(paths[1], corrupt);
            var integrity = Assert.Throws<RuntimeDurableCheckpointException>(() => _journal.ReadThrough(target));
            Assert.That(integrity.Failure, Is.EqualTo(RuntimeDurableCheckpointFailure.Integrity));
            Assert.That(integrity.LastVerifiedBoundary, Is.EqualTo(firstBoundary));

            var duplicate = (byte[])original.Clone();
            var operationOffset = sizeof(uint) * 2 + 16;
            Assert.That(duplicate.Skip(operationOffset).Take(16), Is.EqualTo(second.OperationId.ToByteArray()));
            Array.Copy(first.OperationId.ToByteArray(), 0, duplicate, operationOffset, 16);
            const int digestLength = 32;
            var digest = RuntimeReplayHash.CalculateSha256(duplicate.Take(duplicate.Length - digestLength).ToArray());
            Array.Copy(digest, 0, duplicate, duplicate.Length - digestLength, digestLength);
            File.WriteAllBytes(paths[1], duplicate);
            var conflict = Assert.Throws<RuntimeDurableCheckpointException>(() => _journal.ReadThrough(target));
            Assert.That(conflict.Failure, Is.EqualTo(RuntimeDurableCheckpointFailure.Conflict));
            Assert.That(conflict.LastVerifiedBoundary, Is.EqualTo(firstBoundary));

            File.WriteAllBytes(paths[1], original);
            File.Move(paths[0], paths[0] + ".held");
            var missing = Assert.Throws<RuntimeDurableCheckpointException>(() => _journal.ReadThrough(target));
            Assert.That(missing.Failure, Is.EqualTo(RuntimeDurableCheckpointFailure.Missing));
            Assert.That(missing.LastVerifiedBoundary, Is.EqualTo(new RuntimeDurableBoundary(40, 0)));
        }

        [Test]
        public void WriterLeaseRejectsAnotherWriterBeforePromotion()
        {
            var initial = Snapshot(40, 0, 25);
            var second = new RuntimeDurableCheckpointJournal(_directory, _stream);
            var attempted = false;
            _journal.BeforePromotion += (_, _) =>
            {
                attempted = true;
                Assert.Throws<IOException>(() => second.CommitCheckpoint(initial));
            };
            _journal.CommitCheckpoint(initial);
            Assert.That(attempted, Is.True);
            Assert.That(second.ReadThrough(new RuntimeDurableBoundary(40, 0)).Checkpoint.OverallHash, Is.EqualTo(initial.OverallHash));
        }

        private static RuntimeReplayCheckpointEnvelope Snapshot(long tick, ulong cursor, byte amount)
        {
            var bytes = new[] { amount };
            var section = new RuntimeReplayCheckpointSection(0x00030000u, 2u, bytes, RuntimeReplayHash.CalculateSha256(bytes));
            return RuntimeReplayCheckpointCodec.Create(tick, cursor, Hash("durable-test"), new[] { section });
        }

        private static RuntimeConfirmedCheckpointRecord Operation(long tick, ulong cursor, byte amount, string intent) =>
            new(Guid.NewGuid(), Hash(intent), new[] { amount }, Snapshot(tick, cursor, amount));

        private static string Hash(string value) => RuntimeReplayHash.ToHex(RuntimeReplayHash.CalculateSha256(Encoding.UTF8.GetBytes(value)));
    }
}
