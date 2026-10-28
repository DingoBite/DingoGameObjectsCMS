#if UNITY_EDITOR && MIRROR
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using DingoGameObjectsCMS.Mirror.Protocol;
using DingoGameObjectsCMS.RuntimeObjects;
using DingoGameObjectsCMS.RuntimeObjects.Commands;
using DingoGameObjectsCMS.RuntimeObjects.Objects;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;
using DingoGameObjectsCMS.RuntimeObjects.Stores;
using DingoGameObjectsCMS.Stores;
using DingoUnityExtensions;
using NUnit.Framework;
using Unity.Entities;
using UnityEngine;
using UnityEngine.Scripting;
using UnityEngine.TestTools;

namespace DingoGameObjectsCMS.Tests.Editor
{
    [Serializable, Preserve]
    public class RuntimeInputCoordinatorTestCommand : GameRuntimeComponent, ICommandLogic
    {
        public int Value;
        [NonSerialized] public Action Executor;

        public void Execute(GameRuntimeCommand command) => Executor?.Invoke();
    }

    [Serializable, Preserve]
    public class RuntimeInputCoordinatorTestState : GameRuntimeComponent, IStoreDataDirty
    {
        public int Value;
    }

    public class RuntimeInputCoordinatorTestCodec : RuntimeComponentPatchCodec<RuntimeInputCoordinatorTestCommand>
    {
        public override uint FieldCount => 1;

        public RuntimeInputCoordinatorTestCodec() : base(1) { }
        protected override RuntimeInputCoordinatorTestCommand CloneTyped(RuntimeInputCoordinatorTestCommand value) => new() { Value = value.Value };
        protected override void WriteCanonicalTyped(CanonicalPatchBinaryWriter writer, RuntimeInputCoordinatorTestCommand value, RuntimePatchCodecContext context) => writer.WriteInt32(value.Value);
        protected override RuntimeInputCoordinatorTestCommand ReadCanonicalTyped(CanonicalPatchBinaryReader reader, RuntimePatchCodecContext context) => new() { Value = reader.ReadInt32() };
        protected override void CollectFieldPatchesTyped(RuntimeInputCoordinatorTestCommand baseline, RuntimeInputCoordinatorTestCommand current, List<FieldPatch> fields, RuntimePatchCodecContext context) => throw new NotSupportedException();
        protected override void ApplyFieldPatchTyped(RuntimeInputCoordinatorTestCommand target, FieldPatch patch, RuntimePatchCodecContext context) => throw new NotSupportedException();
    }

    public class RuntimeInputCoordinatorTests
    {
        private World _world;
        private GameObject _ownedCoroutineParent;
        private IDisposable _registryScope;
        private RuntimeStore _first;
        private RuntimeStore _second;
        private RuntimeCommandSchemaRegistry _schema;
        private RuntimeInputCoordinator _inputs;
        private readonly List<int> _executed = new();
        private readonly List<RuntimeInputExecutionContext> _contexts = new();
        private readonly List<RuntimeInputCompletion> _pending = new();
        private readonly List<RuntimeInputReceipt> _receipts = new();

        [SetUp]
        public void SetUp()
        {
            _executed.Clear();
            _contexts.Clear();
            _pending.Clear();
            _receipts.Clear();
            RuntimeStores.ResetState();
            if (CoroutineParent.GetNoCheck() == null)
            {
                _ownedCoroutineParent = new GameObject(nameof(RuntimeInputCoordinatorTests));
                _ownedCoroutineParent.AddComponent<CoroutineParent>();
            }
            _registryScope = RuntimeComponentTypeRegistry.InitializeScoped(new Manifest { Version = RuntimeComponentTypeRegistry.CURRENT_MANIFEST_VERSION, Types = new List<Entry> { RuntimeComponentTypeRegistry.CreateEntry(1, typeof(RuntimeInputCoordinatorTestState)) }, ReservedIds = new List<int>() });
            _world = new World(nameof(RuntimeInputCoordinatorTests));
            RuntimeStores.SetupWorld(_world);
            _world.GetOrCreateSystemManaged<EndSimulationEntityCommandBufferSystem>();
            _first = RuntimeStores.GetOrAddRuntimeStore("input-coordinator-first");
            _second = RuntimeStores.GetOrAddRuntimeStore("input-coordinator-second");
            Initialize(_first);
            Initialize(_second);
            _schema = new RuntimeCommandSchemaRegistry();
            _schema.Register(new RuntimeInputCoordinatorTestCodec(), 1, new string('a', 64));
            _schema.Seal();
            _inputs = new RuntimeInputCoordinator(_schema);
        }

        [TearDown]
        public void TearDown()
        {
            try
            {
                _inputs?.Dispose();
                RuntimeStores.ResetState();
                if (_world != null && _world.IsCreated)
                    _world.Dispose();
                if (_ownedCoroutineParent != null)
                    UnityEngine.Object.DestroyImmediate(_ownedCoroutineParent);
            }
            finally
            {
                _registryScope?.Dispose();
                _registryScope = null;
                _ownedCoroutineParent = null;
            }
        }

        [Test]
        public void RegistrationInfersItsPayloadBudgetFromTheGeneratedSchema()
        {
            _inputs.Dispose();
            _schema = new RuntimeCommandSchemaRegistry();
            _schema.Register(new RuntimeInputCoordinatorTestCodec(), 1, new string('a', 64), 4);
            _schema.Seal();
            _inputs = new RuntimeInputCoordinator(_schema);
            using var registration = _inputs.Register<RuntimeInputCoordinatorTestCommand>((command, _, _) => command.Executor = () => _executed.Add(command.Value), (in RuntimeInputCoordinatorTestCommand _, in RuntimeCommandAuthority _) => RuntimeCommandRejectCode.None, new RuntimeCommandRatePolicy(100, 100));
            var oversized = Envelope(1, Command(1));
            oversized.Payload = new byte[5];
            _inputs.Receive(37, oversized, Authority(37), 0, _receipts.Add, () => true);
            Assert.That(_receipts.Single().RejectCode, Is.EqualTo(RuntimeCommandRejectCode.PayloadTooLarge));
            Receive(2, 2, 37);
            Assert.That(_executed, Is.EqualTo(new[] { 2 }));
        }

        [Test]
        public void ReceivedSamplesExecuteImmediatelyInOrderThroughTrustedBinding()
        {
            using var registration = Register();
            var spoofed = Command(1);
            spoofed.Get<RuntimeInputCoordinatorTestCommand>().Executor = () => Assert.Fail("A sender cannot supply executable binding.");
            var envelope = Envelope(1, spoofed);
            _inputs.Receive(37, envelope, Authority(37), 0, _receipts.Add, () => true);
            Receive(2, 0, 37);

            Assert.That(_executed, Is.EqualTo(new[] { 1, 0 }), "Both snapshots must enter before a later simulation or completion drain.");
            Assert.That(_contexts.Select(value => value.SenderConnectionId), Is.EqualTo(new[] { 37, 37 }));
            Assert.That(_contexts.Select(value => value.Sequence), Is.EqualTo(new ulong[] { 1, 2 }));
            Assert.That(_contexts.All(value => value.Authority.ExpectedStoreGeneration == _first.StoreGeneration), Is.True);
            Assert.That(_pending.All(value => value.IsPending), Is.True);
            Assert.That(Value(_first), Is.Zero, "Ingestion does not invent a gameplay mutation.");
            Assert.That(_receipts, Is.Empty, "Admission is not a successful final receipt.");
        }

        [Test]
        public void DuplicatePendingSampleDoesNotExecuteOrRejectAgain()
        {
            using var registration = Register();
            Receive(1, 11);
            Receive(1, 11);
            Assert.That(_executed, Is.EqualTo(new[] { 11 }));
            Assert.That(_receipts, Is.Empty);
            _pending.Single().Processed(_first);
            _inputs.FlushCompletions();
            Receive(1, 11);
            Assert.That(_receipts.Count, Is.EqualTo(1));
            Assert.That(_executed.Count, Is.EqualTo(1));
            Assert.That(_receipts.Single().CommittedThrough, Is.EqualTo(1));
        }

        [Test]
        public void LaterRejectionDoesNotSuppressEarlierDelayedSuccess()
        {
            using var registration = Register(validator: (in RuntimeInputCoordinatorTestCommand command, in RuntimeCommandAuthority authority) => command.Value < 0 ? RuntimeCommandRejectCode.ValidationFailed : RuntimeCommandRejectCode.None);
            Receive(1, 10);
            Receive(2, -1);
            Assert.That(_receipts.Count, Is.EqualTo(1));
            Assert.That(_receipts[0].InputSequence, Is.EqualTo(2));
            Assert.That(_receipts[0].RejectCode, Is.EqualTo(RuntimeCommandRejectCode.ValidationFailed));
            Mutate(_first, 10);
            _pending[0].Processed(_first);
            _inputs.FlushCompletions();
            Assert.That(_receipts.Count, Is.EqualTo(2));
            Assert.That(_receipts[1].InputSequence, Is.EqualTo(1));
            Assert.That(_receipts[1].Accepted, Is.True);
            Assert.That(_receipts[1].CommittedThrough, Is.EqualTo(2));
            AssertDependencies(_receipts[1], _first);
        }

        [Test]
        public void CumulativePrefixWaitsForEarlierCompletionAndMergesMultipleStoreDependencies()
        {
            using var registration = Register();
            Receive(1, 10);
            Receive(2, 20);
            Receive(3, 30);
            Mutate(_second, 20);
            _pending[1].Processed(_second);
            _inputs.FlushCompletions();
            Mutate(_first, 30);
            Mutate(_second, 31);
            _pending[2].Processed(_first, _second);
            _inputs.FlushCompletions();
            Assert.That(_receipts, Is.Empty, "A final success waits until its cumulative dependency prefix is complete.");
            Mutate(_first, 10);
            _pending[0].Processed(_first);
            _inputs.FlushCompletions();
            Assert.That(_receipts.Select(value => value.InputSequence), Is.EquivalentTo(new ulong[] { 1, 2, 3 }));
            foreach (var receipt in _receipts)
            {
                Assert.That(receipt.Accepted, Is.True);
                Assert.That(receipt.CommittedThrough, Is.EqualTo(3));
                AssertDependencies(receipt, _first, _second);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void EarlierRejectionOrOwnerRetirementReleasesCommittedSuccessWithoutThirdInput(bool retireOwner)
        {
            using var registration = Register();
            var firstOwnerCurrent = true;
            Receive(1, 1, current: () => firstOwnerCurrent);
            Receive(2, 2);
            Mutate(_second, 2);
            _pending[1].Processed(_second);
            _inputs.FlushCompletions();
            Assert.That(_receipts, Is.Empty);
            if (retireOwner)
                firstOwnerCurrent = false;
            else
                _pending[0].Reject(RuntimeCommandRejectCode.ValidationFailed);
            _inputs.FlushCompletions();
            Assert.That(_receipts.Count, Is.EqualTo(retireOwner ? 1 : 2));
            if (!retireOwner)
            {
                Assert.That(_receipts[0].InputSequence, Is.EqualTo(1));
                Assert.That(_receipts[0].RejectCode, Is.EqualTo(RuntimeCommandRejectCode.ValidationFailed));
            }
            var success = _receipts.Single(value => value.Accepted);
            Assert.That(success.InputSequence, Is.EqualTo(2));
            Assert.That(success.CommittedThrough, Is.EqualTo(2));
            AssertDependencies(success, _second);
            _inputs.FlushCompletions();
            Assert.That(_receipts.Count, Is.EqualTo(retireOwner ? 1 : 2), "Each input has only one final receipt.");
        }

        [Test]
        public void ProcessedNoOpReportsCurrentRevisionWithoutWaitingForCommittedBatch()
        {
            using var registration = Register();
            var committed = 0;
            _first.CommittedBatch += _ => committed++;
            var revision = _first.StoreRevision;
            Receive(1, 0);
            _pending[0].Processed(_first);
            Assert.That(_receipts, Is.Empty);
            _inputs.FlushCompletions();
            Assert.That(committed, Is.Zero);
            Assert.That(_first.StoreRevision, Is.EqualTo(revision));
            Assert.That(_receipts.Single().Accepted, Is.True);
            AssertDependencies(_receipts.Single(), _first);
        }

        [Test]
        public void ProcessedBatchPublishesSharedStoreOnceBeforeAnySuccessReceipt()
        {
            using var registration = Register();
            var stages = new List<string>();
            _first.CommittedBatch += _ => stages.Add("commit");
            _first.DirtyPublishCompleted += _ => stages.Add("published");
            Receive(1, 10, receipt: value => { stages.Add("receipt1"); _receipts.Add(value); });
            Receive(2, 20, receipt: value => { stages.Add("receipt2"); _receipts.Add(value); });
            Mutate(_first, 10);
            _pending[0].Processed(_first, _first);
            Mutate(_first, 20);
            _pending[1].Processed(_first);
            Assert.That(stages, Is.Empty);
            _inputs.FlushCompletions();
            Assert.That(stages, Is.EqualTo(new[] { "commit", "published", "receipt1", "receipt2" }));
            Assert.That(Value(_first), Is.EqualTo(20));
            AssertDependencies(_receipts[0], _first);
            AssertDependencies(_receipts[1], _first);
        }

        [Test]
        public void CompletionWaitsForSharedQuiescenceWhenStoreCallbackDirtiesAnotherStore()
        {
            using var registration = Register();
            var firstPublishes = 0;
            var secondPublishes = 0;
            _first.DirtyPublishCompleted += _ =>
            {
                firstPublishes++;
                if (firstPublishes == 1 && secondPublishes > 0)
                    Mutate(_second, 33);
            };
            _second.DirtyPublishCompleted += _ =>
            {
                secondPublishes++;
                if (secondPublishes == 1 && firstPublishes > 0)
                    Mutate(_first, 33);
            };
            Receive(1, 1);
            Receive(2, 2);
            Mutate(_first, 11);
            Mutate(_second, 22);
            _pending[0].Processed(_first);
            _pending[1].Processed(_second);
            _inputs.FlushCompletions();
            Assert.That(firstPublishes + secondPublishes, Is.EqualTo(3), "The callback mutation must publish before completion, regardless of Store traversal order.");
            Assert.That(_receipts.Count, Is.EqualTo(2));
            Assert.That(_first.FlushToQuiescence(), Is.Zero);
            Assert.That(_second.FlushToQuiescence(), Is.Zero);
            foreach (var receipt in _receipts)
            {
                Assert.That(receipt.Accepted, Is.True);
                AssertDependencies(receipt, _first, _second);
            }
        }

        [Test]
        public void FlushFailureLogsAndRejectsWithoutSuccessfulReceipt()
        {
            using var registration = Register();
            Receive(1, 1);
            _pending[0].Processed(_first);
            var changes = 1;
            _first.DirtyPublishCompleted += _ => Mutate(_first, ++changes);
            Mutate(_first, changes);
            LogAssert.Expect(LogType.Exception, new Regex("did not reach quiescence after 64 synchronous flush passes"));
            _inputs.FlushCompletions();
            Assert.That(_receipts.Count, Is.EqualTo(1));
            Assert.That(_receipts[0].RejectCode, Is.EqualTo(RuntimeCommandRejectCode.HandlerFailed));
            Assert.That(_receipts[0].Stores, Is.Empty);
            Assert.That(_pending[0].IsCurrent, Is.False);
            LogAssert.NoUnexpectedReceived();
        }

        [Test]
        public void RetiredOwnerCannotCompleteAndDoesNotBlockNextOwnerPrefix()
        {
            using var registration = Register();
            var current = true;
            Receive(1, 1, current: () => current);
            current = false;
            _pending[0].Processed(_first);
            _inputs.FlushCompletions();
            Assert.That(_pending[0].State, Is.EqualTo(RuntimeInputCompletionState.Retired));
            Assert.That(_receipts, Is.Empty);
            Receive(2, 2);
            _pending[1].Processed(_first);
            _inputs.FlushCompletions();
            Assert.That(_receipts.Single().CommittedThrough, Is.EqualTo(2));
        }

        [Test]
        public void RebindingRetiresOldTokenWithoutPublishingIntoReplacement()
        {
            using var oldRegistration = Register();
            Receive(1, 1);
            var oldToken = _pending[0];
            using var replacement = Register();
            oldToken.Processed(_first);
            Receive(2, 2);
            _pending[1].Processed(_first);
            _inputs.FlushCompletions();
            Assert.That(oldToken.State, Is.EqualTo(RuntimeInputCompletionState.Retired));
            Assert.That(_receipts.Single().InputSequence, Is.EqualTo(2));
            Assert.That(_receipts.Single().CommittedThrough, Is.EqualTo(2));
        }

        [Test]
        public void InputWithDisposedRegistrationRejectsImmediatelyAndDoesNotBlockReplacement()
        {
            var registration = Register();
            registration.Dispose();
            Receive(1, 1);
            Assert.That(_executed, Is.Empty);
            Assert.That(_receipts.Count, Is.EqualTo(1), "A retired binder must still produce an immediate admission failure.");
            Assert.That(_receipts[0].RejectCode, Is.EqualTo(RuntimeCommandRejectCode.ValidationFailed));
            using var replacement = Register();
            Receive(2, 2);
            _pending.Single().Processed(_first);
            _inputs.FlushCompletions();
            Assert.That(_receipts[1].Accepted, Is.True);
            Assert.That(_receipts[1].CommittedThrough, Is.EqualTo(2));
        }

        [Test]
        public void RemovedConnectionFencesOldTokenAndReplacementStartsAtOne()
        {
            using var registration = Register();
            Receive(1, 1);
            var oldToken = _pending[0];
            _inputs.RemoveConnection(1);
            Receive(1, 2);
            oldToken.Processed(_first);
            _pending[1].Processed(_first);
            _inputs.FlushCompletions();
            Assert.That(oldToken.State, Is.EqualTo(RuntimeInputCompletionState.Retired));
            Assert.That(_receipts.Count, Is.EqualTo(1));
            Assert.That(_receipts[0].InputSequence, Is.EqualTo(1));
            Assert.That(_receipts[0].CommittedThrough, Is.EqualTo(1));
        }

        [Test]
        public void ReplacedStoreGenerationCannotSatisfyOldCompletion()
        {
            using var registration = Register();
            Receive(1, 1);
            var oldStore = _first;
            _pending[0].Processed(oldStore);
            Assert.That(RuntimeStores.RemoveRuntimeStore(oldStore.Id, oldStore.StoreGeneration, StoreRealm.Server), Is.True);
            _first = RuntimeStores.GetOrAddRuntimeStore(oldStore.Id);
            Initialize(_first);
            Assert.That(_first.StoreGeneration, Is.Not.EqualTo(oldStore.StoreGeneration));
            _inputs.FlushCompletions();
            Assert.That(_receipts.Single().RejectCode, Is.EqualTo(RuntimeCommandRejectCode.HandlerFailed));
            Assert.That(_receipts.Single().Stores, Is.Empty);
            Receive(2, 2, generation: oldStore.StoreGeneration);
            Assert.That(_receipts[1].RejectCode, Is.EqualTo(RuntimeCommandRejectCode.InvalidStoreGeneration));
            Assert.That(_executed, Is.EqualTo(new[] { 1 }));
            Receive(3, 3);
            _pending[1].Processed(_first);
            _inputs.FlushCompletions();
            Assert.That(_receipts[2].CommittedThrough, Is.EqualTo(3));
            AssertDependencies(_receipts[2], _first);
        }

        [Test]
        public void StoreReplacementWhileCommittedSuccessWaitsForPrefixCannotPublishStaleDependency()
        {
            using var registration = Register();
            Receive(1, 1);
            Receive(2, 2);
            Mutate(_second, 2);
            _pending[1].Processed(_second);
            _inputs.FlushCompletions();
            Assert.That(_pending[1].State, Is.EqualTo(RuntimeInputCompletionState.Committed));
            Assert.That(_receipts, Is.Empty);
            var previous = _second;
            Assert.That(RuntimeStores.RemoveRuntimeStore(previous.Id, previous.StoreGeneration, StoreRealm.Server), Is.True);
            _second = RuntimeStores.GetOrAddRuntimeStore(previous.Id);
            Initialize(_second);
            _pending[0].Reject(RuntimeCommandRejectCode.ValidationFailed);
            _inputs.FlushCompletions();
            Assert.That(_receipts.Count, Is.EqualTo(2));
            Assert.That(_receipts.All(value => !value.Accepted), Is.True);
            Assert.That(_receipts.Single(value => value.InputSequence == 2).RejectCode, Is.EqualTo(RuntimeCommandRejectCode.HandlerFailed));
            Assert.That(_receipts.All(value => value.Stores.Length == 0), Is.True);
        }

        [Test]
        public void ReceiptCanDisposeCoordinatorWhileOtherProcessedTokensAreDraining()
        {
            using var registration = Register();
            Receive(1, 1, receipt: value => { _receipts.Add(value); _inputs.Dispose(); });
            Receive(2, 2);
            _pending[0].Processed(_first);
            _pending[1].Processed(_first);
            Assert.DoesNotThrow(() => _inputs.FlushCompletions());
            _pending[1].Processed(_second);
            _inputs.FlushCompletions();
            Assert.That(_receipts.Count, Is.EqualTo(1));
            Assert.That(_pending[1].State, Is.EqualTo(RuntimeInputCompletionState.Retired));
        }

        [Test]
        public void ReceiptCanReplaceRegistrationAndReceiveNextInputDuringDrain()
        {
            using var registration = Register();
            IDisposable replacement = null;
            try
            {
                Receive(1, 1, receipt: value =>
                {
                    _receipts.Add(value);
                    replacement = Register();
                    Receive(3, 3);
                    _pending[2].Processed(_second);
                });
                Receive(2, 2);
                _pending[0].Processed(_first);
                _pending[1].Processed(_first);
                _inputs.FlushCompletions();
                Assert.That(_receipts.Select(value => value.InputSequence), Is.EqualTo(new ulong[] { 1 }));
                Assert.That(_pending[1].State, Is.EqualTo(RuntimeInputCompletionState.Retired));
                _inputs.FlushCompletions();
                Assert.That(_receipts.Select(value => value.InputSequence), Is.EqualTo(new ulong[] { 1, 3 }));
                Assert.That(_receipts[1].CommittedThrough, Is.EqualTo(3));
                AssertDependencies(_receipts[1], _first, _second);
            }
            finally { replacement?.Dispose(); }
        }

        [Test]
        public void ReceiptClosingEarlierStreamGapSchedulesNextDrainForCommittedSuccess()
        {
            using var registration = Register();
            var firstStreamReceipts = new List<RuntimeInputReceipt>();
            Receive(1, 1, receipt: firstStreamReceipts.Add);
            Receive(2, 2, receipt: firstStreamReceipts.Add);
            _pending[1].Processed(_first);
            _inputs.FlushCompletions();
            Assert.That(firstStreamReceipts, Is.Empty);
            Receive(1, 3, 2, receipt: receipt =>
            {
                _receipts.Add(receipt);
                _pending[0].Reject(RuntimeCommandRejectCode.ValidationFailed);
            });
            _pending[2].Processed(_second);
            _inputs.FlushCompletions();
            Assert.That(_receipts.Single().Accepted, Is.True);
            Assert.That(firstStreamReceipts.Single().RejectCode, Is.EqualTo(RuntimeCommandRejectCode.ValidationFailed));
            var scheduler = CoroutineParent.GetNoCheck();
            var previouslyRanInEditMode = scheduler.runInEditMode;
            try
            {
                scheduler.runInEditMode = true;
                scheduler.SendMessage("LateUpdate", SendMessageOptions.RequireReceiver);
                var success = firstStreamReceipts.Single(value => value.Accepted);
                Assert.That(success.InputSequence, Is.EqualTo(2));
                Assert.That(success.CommittedThrough, Is.EqualTo(2));
                AssertDependencies(success, _first);
                scheduler.SendMessage("LateUpdate", SendMessageOptions.RequireReceiver);
                Assert.That(firstStreamReceipts.Count, Is.EqualTo(2), "The scheduled retry must publish a single final success.");
            }
            finally { scheduler.runInEditMode = previouslyRanInEditMode; }
        }

        [Test]
        public void ForgottenPendingLocalTokensReleaseAdmissionAndDoNotBlockPrefix()
        {
            using var registration = Register();
            for (var i = 1; i <= 1100; i++)
            {
                var sequence = _inputs.DispatchLocal(Command(i), Authority(), _receipts.Add, () => true);
                Assert.That(sequence, Is.EqualTo((ulong)i));
                Assert.That(_inputs.ForgetLocalInput(sequence), Is.True);
                Assert.That(_pending[i - 1].IsCurrent, Is.False);
            }
            Assert.That(_receipts, Is.Empty);
            var last = _inputs.DispatchLocal(Command(1101), Authority(), _receipts.Add, () => true);
            _pending.Last().Processed(_first);
            _inputs.FlushCompletions();
            Assert.That(last, Is.EqualTo(1101));
            Assert.That(_receipts.Single().CommittedThrough, Is.EqualTo(1101));
            Assert.That(_inputs.ForgetLocalInput(last), Is.False);
        }

        [Test]
        public void LocalAndRemoteInputsHaveIndependentSequencesForSameSender()
        {
            using var registration = Register();
            var local = new List<RuntimeInputReceipt>();
            Assert.That(_inputs.DispatchLocal(Command(11), Authority(), local.Add, () => true), Is.EqualTo(1));
            Receive(1, 21);
            Assert.That(_inputs.DispatchLocal(Command(12), Authority(), local.Add, () => true), Is.EqualTo(2));
            _pending[2].Processed(_second);
            _pending[1].Processed(_first);
            _inputs.FlushCompletions();
            Assert.That(_receipts.Single().CommittedThrough, Is.EqualTo(1));
            Assert.That(local, Is.Empty, "Remote completion cannot close the independent local prefix.");
            _pending[0].Processed(_first);
            _inputs.FlushCompletions();
            Assert.That(local.Select(value => value.InputSequence), Is.EquivalentTo(new ulong[] { 1, 2 }));
            foreach (var receipt in local)
            {
                Assert.That(receipt.CommittedThrough, Is.EqualTo(2));
                AssertDependencies(receipt, _first, _second);
            }
        }

        private IDisposable Register(Action<RuntimeInputCoordinatorTestCommand, RuntimeInputExecutionContext, RuntimeInputCompletion> execute = null, RuntimeCommandValidator<RuntimeInputCoordinatorTestCommand> validator = null)
        {
            return _inputs.Register<RuntimeInputCoordinatorTestCommand>((command, context, completion) => command.Executor = () =>
            {
                _executed.Add(command.Value);
                _contexts.Add(context);
                _pending.Add(completion);
                execute?.Invoke(command, context, completion);
            }, validator ?? Accept, 64, new RuntimeCommandRatePolicy(10000, 10000));
        }

        private RuntimeCommandRejectCode Accept(in RuntimeInputCoordinatorTestCommand command, in RuntimeCommandAuthority authority) => RuntimeCommandRejectCode.None;

        private RuntimeCommandAuthority Authority(int connection = 1) => new(connection, true, generation => generation == _first.StoreGeneration, _first.StoreGeneration);

        private RuntimeCommandEnvelope Envelope(ulong sequence, GameRuntimeCommand command, uint generation = 0)
        {
            var payload = _schema.Encode(command, RuntimeNetworkPatchCodecContext.ForActiveRealm(StoreRealm.Server), out var type);
            return new RuntimeCommandEnvelope { CommandTypeId = type, ClientSequence = sequence, ExpectedStoreGeneration = generation == 0 ? _first.StoreGeneration : generation, Payload = payload };
        }

        private void Receive(ulong sequence, int value, int connection = 1, Action<RuntimeInputReceipt> receipt = null, Func<bool> current = null, uint generation = 0)
        {
            _inputs.Receive(connection, Envelope(sequence, Command(value), generation), Authority(connection), 0, receipt ?? _receipts.Add, current ?? (() => true));
        }

        private GameRuntimeCommand Command(int value)
        {
            var command = new GameRuntimeCommand();
            command.AddOrReplace(new RuntimeInputCoordinatorTestCommand { Value = value });
            return command;
        }

        private void Initialize(RuntimeStore store)
        {
            store.TakeRootRW().AddOrReplace(new RuntimeInputCoordinatorTestState());
            store.FlushToQuiescence();
        }

        private void Mutate(RuntimeStore store, int value) => store.TakeRootRW().TakeRW<RuntimeInputCoordinatorTestState>().Value = value;
        private int Value(RuntimeStore store) => store.TakeRootRO().TakeRO<RuntimeInputCoordinatorTestState>().Value;

        private void AssertDependencies(RuntimeInputReceipt receipt, params RuntimeStore[] stores)
        {
            Assert.That(receipt.Stores.Length, Is.EqualTo(stores.Length));
            foreach (var store in stores)
            {
                var dependency = receipt.Stores.Single(value => value.Store.StoreId.Equals(store.Id));
                Assert.That(dependency.Store.StoreGeneration, Is.EqualTo(store.StoreGeneration));
                Assert.That(dependency.StoreRevision, Is.EqualTo(store.StoreRevision));
            }
        }
    }
}
#endif
