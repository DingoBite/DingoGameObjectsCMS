#if UNITY_EDITOR && MIRROR
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using DingoGameObjectsCMS.Mirror.Protocol;
using DingoGameObjectsCMS.RuntimeObjects;
using DingoGameObjectsCMS.RuntimeObjects.Commands;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;
using DingoGameObjectsCMS.RuntimeObjects.Stores;
using DingoGameObjectsCMS.RuntimeObjects.Temporal;
using DingoGameObjectsCMS.Stores;
using DingoGameObjectsCMS.Tests.Editor.Generated;
using DingoUnityExtensions;
using NUnit.Framework;
using Unity.Entities;
using UnityEngine;
using UnityEngine.TestTools;

namespace DingoGameObjectsCMS.Tests.Editor
{
    public class RuntimeTickInputReentrantReadCodec : RuntimeInputConsumptionFixtureGenerated_CommandCodec_1
    {
        public Action OnRead;

        protected override RuntimeInputConsumptionTestCommand ReadCanonicalTyped(CanonicalPatchBinaryReader reader, RuntimePatchCodecContext context)
        {
            var command = base.ReadCanonicalTyped(reader, context);
            OnRead?.Invoke();
            return command;
        }
    }

    public class RuntimeTickInputServerCoordinatorTests
    {
        private World _world;
        private GameObject _coroutineParent;
        private IDisposable _registryScope;
        private RuntimeStore _first, _second;
        private RuntimeCommandSchemaRegistry _schema;
        private RuntimeTickInputServerCoordinator _server;
        private ulong _serverTick;
        private readonly List<(uint Group, int Value)> _executed = new();
        private readonly List<RuntimeTickInputExecutionContext> _contexts = new();
        private readonly List<RuntimeTickInputCompletion> _pending = new();
        private readonly List<RuntimeTickInputOwnershipAck> _acks = new();
        private readonly List<RuntimeTickInputReceiptEnvelope> _receipts = new();
        private readonly List<RuntimeTickInputUnitConsumption> _facts = new();
        private readonly List<RuntimeTickInputBindingRetirementReason> _retirements = new();

        [SetUp]
        public void SetUp()
        {
            _executed.Clear(); _contexts.Clear(); _pending.Clear(); _acks.Clear(); _receipts.Clear(); _facts.Clear(); _retirements.Clear();
            _serverTick = 106;
            RuntimeStores.ResetState();
            if (CoroutineParent.GetNoCheck() == null)
            {
                _coroutineParent = new GameObject(nameof(RuntimeTickInputServerCoordinatorTests));
                _coroutineParent.AddComponent<CoroutineParent>();
            }
            _registryScope = RuntimeComponentTypeRegistry.InitializeScoped(new Manifest { Version = RuntimeComponentTypeRegistry.CURRENT_MANIFEST_VERSION, Types = new List<Entry> { RuntimeComponentTypeRegistry.CreateEntry(1, typeof(RuntimeInputCoordinatorTestState)) }, ReservedIds = new List<int>() });
            _world = new World(nameof(RuntimeTickInputServerCoordinatorTests));
            RuntimeStores.SetupWorld(_world);
            _world.GetOrCreateSystemManaged<EndSimulationEntityCommandBufferSystem>();
            _first = RuntimeStores.GetOrAddRuntimeStore("tick-server-first");
            _second = RuntimeStores.GetOrAddRuntimeStore("tick-server-second");
            Initialize(_first); Initialize(_second);
            _schema = RuntimeInputConsumptionFixtureGenerated.CreateRegistry();
            _server = new RuntimeTickInputServerCoordinator(_schema);
            _server.UnitFinalized += (_, fact) => _facts.Add(fact);
            _server.BindingRetired += (_, reason) => _retirements.Add(reason);
        }

        [TearDown]
        public void TearDown()
        {
            try
            {
                _server?.Dispose();
                RuntimeStores.ResetState();
                if (_world != null && _world.IsCreated)
                    _world.Dispose();
                if (_coroutineParent != null)
                    UnityEngine.Object.DestroyImmediate(_coroutineParent);
            }
            finally { _registryScope?.Dispose(); _coroutineParent = null; }
        }

        [Test]
        public void RequiredGapDoesNotBlockContinuousAndRepairPreservesRequiredOrder()
        {
            using var registration = Register();
            Receive(Packet(2, 2, 2, 2, 2, 1, 22));
            Assert.That(_executed, Is.Empty);
            Receive(Packet(3, 3, 3, 3, 1, 0, 0, requiredFrontier: 2));
            Assert.That(_executed, Is.EqualTo(new[] { (1u, 0) }));
            Assert.That(_acks.Last().Retains(Unit(2)), Is.True);
            Assert.That(_acks.Last().Retains(Unit(1)), Is.False);
            Receive(Packet(1, 1, 1, 1, 2, 0, 11));
            Assert.That(_executed, Is.EqualTo(new[] { (1u, 0), (2u, 11), (2u, 22) }));
            Assert.That(_contexts.All(context => context.SenderConnectionId == 37 && context.Authority.ExpectedStoreGeneration == _first.StoreGeneration && context.Assignment.ServerTick == 106), Is.True);
            Assert.That(_pending.All(completion => completion.IsPending), Is.True);
            Assert.That(_receipts, Is.Empty, "Custody and Model ingestion are not final application.");
        }

        [Test]
        public void OrderedCollectionPreservesTapReleaseCancelAndOriginalParametersAsOneUnit()
        {
            var transitions = new[] { new RuntimeInputConsumptionTestTransition(RuntimeInputConsumptionTestTransitionKind.Press, 11, 100), new RuntimeInputConsumptionTestTransition(RuntimeInputConsumptionTestTransitionKind.Release, 22, 100), new RuntimeInputConsumptionTestTransition(RuntimeInputConsumptionTestTransitionKind.Cancel, 33, 101) };
            var seen = new List<RuntimeInputConsumptionTestTransition>();
            using var registration = Register(execute: (component, context, completion) => seen.AddRange(component.Transitions));
            var packet = Packet(1, 1, 1, 1, 2, 0, 1, transitions: transitions);
            Receive(packet);
            Receive(packet);
            Assert.That(seen, Is.EqualTo(transitions));
            Assert.That(_executed.Count, Is.EqualTo(1));
            Assert.That(_contexts.Single().Unit.ClientTick, Is.EqualTo(100));
        }

        [Test]
        public void OldContinuousRepairFinishesNoOpWithoutRestoringStaleHeldValue()
        {
            using var registration = Register();
            Receive(Packet(2, 2, 2, 2, 1, 0, 0));
            _pending.Single().Processed(_first);
            Receive(Packet(1, 1, 1, 1, 1, 0, 99));
            _server.FlushCompletions();
            Assert.That(_executed, Is.EqualTo(new[] { (1u, 0) }));
            Assert.That(_receipts.Select(value => value.Receipt.InputSequence), Is.EquivalentTo(new ulong[] { 1, 2 }));
            Assert.That(_receipts.All(value => value.Receipt.Accepted), Is.True);
            Assert.That(_facts.Count, Is.EqualTo(2));
            Assert.That(_facts.All(value => value.Disposition == RuntimeTickInputUnitDisposition.Consumed && value.Assignment.ServerTick == 106), Is.True);
        }

        [Test]
        public void RejectedNewerContinuousCannotSuppressOlderValidRepair()
        {
            using var registration = Register(validator: (in RuntimeInputConsumptionTestCommand component, in RuntimeCommandAuthority _) => component.Actor < 0 ? RuntimeCommandRejectCode.ValidationFailed : RuntimeCommandRejectCode.None);
            Receive(Packet(2, 2, 2, 2, 1, 0, -1));
            Assert.That(_executed, Is.Empty);
            Assert.That(_receipts.Single().Receipt.RejectCode, Is.EqualTo(RuntimeCommandRejectCode.ValidationFailed));
            Receive(Packet(1, 1, 1, 1, 1, 0, 11));
            Assert.That(_executed, Is.EqualTo(new[] { (1u, 11) }));
            Assert.That(_pending.Single().Unit.Origin.Sequence, Is.EqualTo(1));
        }

        [Test]
        public void SynchronousDomainRefusalDoesNotSupersedeOlderContinuousRepair()
        {
            using var registration = Register(execute: (_, context, completion) =>
            {
                if (context.Unit.Origin.Sequence == 2)
                    completion.Reject(RuntimeCommandRejectCode.ValidationFailed);
            });
            Receive(Packet(2, 2, 2, 2, 1, 0, 22));
            Assert.That(_receipts.Single().Receipt.RejectCode, Is.EqualTo(RuntimeCommandRejectCode.ValidationFailed));
            Receive(Packet(1, 1, 1, 1, 1, 0, 11));
            Assert.That(_executed, Is.EqualTo(new[] { (1u, 22), (1u, 11) }));
            Assert.That(_pending.Last().IsPending, Is.True);
            Assert.That(_pending.Last().Unit.Origin.Sequence, Is.EqualTo(1));
        }

        [Test]
        public void DuplicateDoesNotRepeatPendingOrFinalizedExecutionOrIssueExtraResult()
        {
            using var registration = Register();
            var packet = Packet(1, 1, 1, 1, 1, 0, 12);
            Assert.That(Receive(packet), Is.EqualTo(RuntimeTickInputReceiveResult.Accepted));
            Assert.That(Receive(packet), Is.EqualTo(RuntimeTickInputReceiveResult.Duplicate));
            _pending.Single().Processed(_first);
            _server.FlushCompletions();
            Assert.That(Receive(packet), Is.EqualTo(RuntimeTickInputReceiveResult.Duplicate));
            Assert.That(_executed.Count, Is.EqualTo(1));
            Assert.That(_receipts.Count, Is.EqualTo(1));
            Assert.That(_facts.Count, Is.EqualTo(1));
        }

        [Test]
        public void ChangedPacketOrOriginContentRetiresBindingAndFencesOldCompletion()
        {
            using var registration = Register();
            Receive(Packet(1, 1, 1, 1, 1, 0, 12));
            var old = _pending.Single();
            Assert.That(Receive(Packet(2, 1, 1, 1, 1, 0, 13)), Is.EqualTo(RuntimeTickInputReceiveResult.Conflict));
            Assert.That(registration.IsActive, Is.False);
            old.Processed(_first);
            _server.FlushCompletions();
            Assert.That(old.State, Is.EqualTo(RuntimeInputCompletionState.Retired));
            Assert.That(_receipts, Is.Empty);
            Assert.That(_retirements, Is.EqualTo(new[] { RuntimeTickInputBindingRetirementReason.Conflict }));
        }

        [Test]
        public void SamePacketIdentityCannotBeReusedForDifferentValidOrigin()
        {
            using var registration = Register();
            Receive(Packet(1, 1, 1, 1, 1, 0, 12));
            Assert.That(Receive(Packet(1, 2, 2, 2, 1, 0, 13)), Is.EqualTo(RuntimeTickInputReceiveResult.Conflict));
            Assert.That(_executed.Count, Is.EqualTo(1));
        }

        [Test]
        public void LaterRejectDoesNotCompletePendingTenAndLateSuccessTenRemainsValid()
        {
            using var registration = Register(validator: (in RuntimeInputConsumptionTestCommand component, in RuntimeCommandAuthority _) => component.Actor < 0 ? RuntimeCommandRejectCode.ValidationFailed : RuntimeCommandRejectCode.None);
            for (ulong sequence = 1; sequence <= 9; sequence++)
            {
                Receive(Packet(sequence, sequence, sequence, sequence, 1, 0, 1));
                _pending.Last().Processed(_first);
                _server.FlushCompletions();
            }
            _receipts.Clear(); _facts.Clear();
            Receive(Packet(10, 10, 10, 10, 2, 0, 10));
            var ten = _pending.Last();
            Receive(Packet(11, 11, 11, 11, 2, 10, -1));
            Assert.That(_receipts.Single().Unit.Sequence, Is.EqualTo(11));
            Assert.That(_receipts.Single().Receipt.RejectCode, Is.EqualTo(RuntimeCommandRejectCode.ValidationFailed));
            Assert.That(_receipts.Single().Receipt.CommittedThrough, Is.Zero);
            Assert.That(ten.IsPending, Is.True);
            Mutate(_first, 10);
            ten.Processed(_first);
            _server.FlushCompletions();
            var success = _receipts.Single(value => value.Receipt.Accepted);
            Assert.That(success.Unit.Sequence, Is.EqualTo(10));
            Assert.That(success.Receipt.CommittedThrough, Is.EqualTo(11));
            Assert.That(success.Receipt.Stores.Single().StoreRevision, Is.EqualTo(_first.StoreRevision));
            Assert.That(_facts.Single(value => value.Unit.Sequence == 10).Disposition, Is.EqualTo(RuntimeTickInputUnitDisposition.Consumed));
        }

        [Test]
        public void SuccessForLaterUnitDoesNotWaitForUnfinishedEarlierUnit()
        {
            using var registration = Register();
            Receive(Packet(1, 1, 1, 1, 1, 0, 1));
            Receive(Packet(2, 2, 2, 2, 1, 0, 2));
            _pending[1].Processed(_second);
            _server.FlushCompletions();
            Assert.That(_receipts.Single().Unit.Sequence, Is.EqualTo(2));
            Assert.That(_receipts.Single().Receipt.CommittedThrough, Is.Zero);
            Assert.That(_pending[0].IsPending, Is.True);
            _pending[0].Processed(_first);
            _server.FlushCompletions();
            Assert.That(_receipts.Last().Unit.Sequence, Is.EqualTo(1));
            Assert.That(_receipts.Last().Receipt.CommittedThrough, Is.EqualTo(2));
            Assert.That(_receipts.Last().Receipt.Stores.Length, Is.EqualTo(2));
        }

        [Test]
        public void NoOpReportsCurrentStoreRevisionWithoutInventingMutation()
        {
            using var registration = Register();
            var revision = _first.StoreRevision;
            var commits = 0;
            _first.CommittedBatch += _ => commits++;
            Receive(Packet(1, 1, 1, 1, 1, 0, 0));
            _pending.Single().Processed(_first);
            _server.FlushCompletions();
            Assert.That(commits, Is.Zero);
            Assert.That(_first.StoreRevision, Is.EqualTo(revision));
            Assert.That(_receipts.Single().Receipt.Stores.Single().StoreRevision, Is.EqualTo(revision));
        }

        [Test]
        public void SharedFlushFinishesCallbackMutationsBeforeAnySuccessfulReceipt()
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
            Receive(Packet(1, 1, 1, 1, 1, 0, 1));
            Receive(Packet(2, 2, 2, 2, 1, 0, 2));
            Mutate(_first, 11); Mutate(_second, 22);
            _pending[0].Processed(_first);
            _pending[1].Processed(_second);
            _server.FlushCompletions();
            Assert.That(firstPublishes + secondPublishes, Is.EqualTo(3));
            Assert.That(_receipts.Count, Is.EqualTo(2));
            Assert.That(_first.FlushToQuiescence(), Is.Zero);
            Assert.That(_second.FlushToQuiescence(), Is.Zero);
            foreach (var receipt in _receipts)
            {
                Assert.That(receipt.Receipt.Accepted, Is.True);
                foreach (var dependency in receipt.Receipt.Stores)
                {
                    Assert.That(dependency.StoreRevision, Is.EqualTo(dependency.Store.StoreId.Equals(_first.Id) ? _first.StoreRevision : _second.StoreRevision));
                }
            }
        }

        [Test]
        public void FailedFlushRetiresBindingWithoutClaimingRejectedNoEffectOrSuccessfulCommit()
        {
            using var registration = Register();
            Receive(Packet(1, 1, 1, 1, 1, 0, 1));
            _pending.Single().Processed(_first);
            var changes = 1;
            _first.DirtyPublishCompleted += _ => Mutate(_first, ++changes);
            Mutate(_first, changes);
            LogAssert.Expect(LogType.Exception, new Regex("did not reach quiescence after 64 synchronous flush passes"));
            _server.FlushCompletions();
            Assert.That(_receipts, Is.Empty);
            Assert.That(_facts, Is.Empty);
            Assert.That(_pending.Single().State, Is.EqualTo(RuntimeInputCompletionState.Retired));
            Assert.That(_retirements, Is.EqualTo(new[] { RuntimeTickInputBindingRetirementReason.HandlerFailed }));
            LogAssert.NoUnexpectedReceived();
        }

        [Test]
        public void ExceptionAfterIngestionRetiresRatherThanAssertingNoEffect()
        {
            using var registration = Register(execute: (_, _, _) => { Mutate(_first, 12); throw new InvalidOperationException("tick executor failed after ingestion"); });
            LogAssert.Expect(LogType.Exception, new Regex("tick executor failed after ingestion"));
            Receive(Packet(1, 1, 1, 1, 1, 0, 1));
            Assert.That(Value(_first), Is.EqualTo(12));
            Assert.That(_facts, Is.Empty);
            Assert.That(_receipts, Is.Empty);
            Assert.That(registration.IsActive, Is.False);
            Assert.That(_retirements.Single(), Is.EqualTo(RuntimeTickInputBindingRetirementReason.HandlerFailed));
        }

        [Test]
        public void RejectAfterProcessedRetiresInsteadOfClaimingAlreadyChangedDomainHadNoEffect()
        {
            using var registration = Register();
            Receive(Packet(1, 1, 1, 1, 1, 0, 1));
            var token = _pending.Single();
            Mutate(_first, 12);
            token.Processed(_first);
            token.Reject(RuntimeCommandRejectCode.ValidationFailed);
            _server.FlushCompletions();
            Assert.That(Value(_first), Is.EqualTo(12));
            Assert.That(token.State, Is.EqualTo(RuntimeInputCompletionState.Retired));
            Assert.That(_facts, Is.Empty);
            Assert.That(_receipts, Is.Empty);
            Assert.That(_retirements.Single(), Is.EqualTo(RuntimeTickInputBindingRetirementReason.HandlerFailed));
        }

        [Test]
        public void ReplacementEpochFencesOldTokensAndExactBindingReuseIsForbidden()
        {
            var old = Register();
            Receive(Packet(1, 1, 1, 1, 1, 0, 1));
            var token = _pending.Single();
            Assert.Throws<InvalidOperationException>(() => Register());
            old.Dispose();
            Assert.Throws<InvalidOperationException>(() => Register());
            using var replacement = Register(binding: Binding(2));
            token.Processed(_first);
            Assert.That(Receive(Packet(2, 2, 2, 2, 1, 0, 2)), Is.EqualTo(RuntimeTickInputReceiveResult.UnknownBinding));
            Receive(Packet(1, 1, 1, 1, 1, 0, 3, binding: Binding(2)));
            _pending.Last().Processed(_first);
            _server.FlushCompletions();
            Assert.That(token.State, Is.EqualTo(RuntimeInputCompletionState.Retired));
            Assert.That(_receipts.Single().Unit.Binding.Equals(Binding(2)), Is.True);
        }

        [Test]
        public void ConnectionAndMembershipAuthorityCannotBeSpoofedByAValidPacket()
        {
            using var registration = Register();
            var packet = Packet(1, 1, 1, 1, 1, 0, 1);
            Assert.That(_server.Receive(packet, Authority(99), 0, _acks.Add, _receipts.Add, () => true), Is.EqualTo(RuntimeTickInputReceiveResult.InvalidAuthority));
            Assert.That(_server.Receive(packet, new RuntimeCommandAuthority(37, true, _ => true, _first.StoreGeneration, _ => false), 0, _acks.Add, _receipts.Add, () => true), Is.EqualTo(RuntimeTickInputReceiveResult.InvalidAuthority));
            Assert.That(_server.Receive(packet, new RuntimeCommandAuthority(37, false, _ => true, _first.StoreGeneration, _ => true), 0, _acks.Add, _receipts.Add, () => true), Is.EqualTo(RuntimeTickInputReceiveResult.InvalidAuthority));
            Assert.That(_executed, Is.Empty);
            Assert.That(_acks, Is.Empty);
            Assert.That(Receive(packet), Is.EqualTo(RuntimeTickInputReceiveResult.Accepted));
        }

        [Test]
        public void AuthorityCallbackRetirementCannotAdmitDetachedOldBinding()
        {
            using var registration = Register();
            var authority = new RuntimeCommandAuthority(37, true, _ => { registration.Dispose(); return true; }, _first.StoreGeneration, _ => true);
            Assert.That(_server.Receive(Packet(1, 1, 1, 1, 1, 0, 1), authority, 0, _acks.Add, _receipts.Add, () => true), Is.EqualTo(RuntimeTickInputReceiveResult.Retired));
            Assert.That(_acks, Is.Empty);
            Assert.That(_executed, Is.Empty);
            Assert.That(_server.BindingCount, Is.Zero);
        }

        [Test]
        public void DecoderRetirementStopsBeforeValidatorClockAndBinderCallbacks()
        {
            _server.Dispose();
            var source = _schema.GetConsumption(typeof(RuntimeInputConsumptionTestCommand));
            var codec = new RuntimeTickInputReentrantReadCodec();
            _schema = new RuntimeCommandSchemaRegistry();
            _schema.Register(codec, source.CommandVersion, source.CommandLayoutHash);
            _schema.RegisterConsumption(source);
            _schema.Seal();
            _server = new RuntimeTickInputServerCoordinator(_schema);
            var validations = 0;
            var assignments = 0;
            var bindings = 0;
            using var registration = _server.Register<RuntimeInputConsumptionTestCommand>(Binding(), 37, (_, _, _) => bindings++, (in RuntimeInputConsumptionTestCommand _, in RuntimeCommandAuthority _) => { validations++; return RuntimeCommandRejectCode.None; }, unit => { assignments++; return new RuntimeTickInputServerAssignment(unit.Unit, 7, 8, 9, _serverTick); }, new RuntimeTickInputServerPolicy(64, 64, 1024 * 1024, 256, 5), new RuntimeCommandRatePolicy(10000, 10000), () => true);
            codec.OnRead = registration.Dispose;
            Receive(Packet(1, 1, 1, 1, 1, 0, 1));
            Assert.That(validations, Is.Zero);
            Assert.That(assignments, Is.Zero);
            Assert.That(bindings, Is.Zero);
            Assert.That(_server.BindingCount, Is.Zero);
            Assert.That(_receipts, Is.Empty);
            Assert.That(_executed, Is.Empty);
        }

        [Test]
        public void ConnectionCurrentRetiringAndReturningTrueCannotPublishStaleReceipt()
        {
            using var registration = Register();
            var retireOnCheck = false;
            _server.UnitFinalized += (_, _) => retireOnCheck = true;
            var packet = Packet(1, 1, 1, 1, 1, 0, 1);
            _server.Receive(packet, Authority(), 0, _acks.Add, _receipts.Add, () =>
            {
                if (retireOnCheck)
                    registration.Dispose();
                return true;
            });
            _pending.Single().Processed(_first);
            _server.FlushCompletions();
            Assert.That(_facts.Count, Is.EqualTo(1), "The already committed fact remains final when its observer retires the sender scope.");
            Assert.That(_receipts, Is.Empty);
            Assert.That(_server.BindingCount, Is.Zero);
        }

        [Test]
        public void StaleOwnerDuringFlushRetiresProcessedTokenAndDoesNotRescheduleItForever()
        {
            var current = true;
            using var registration = Register(current: () => current);
            Receive(Packet(1, 1, 1, 1, 1, 0, 1));
            _pending.Single().Processed(_first);
            current = false;
            _server.FlushCompletions();
            _server.FlushCompletions();
            Assert.That(_pending.Single().State, Is.EqualTo(RuntimeInputCompletionState.Retired));
            Assert.That(_server.BindingCount, Is.Zero);
            Assert.That(_receipts, Is.Empty);
        }

        [Test]
        public void KnownRequiredGapExpiresWithoutDuplicatesRefreshingItsAge()
        {
            using var registration = Register();
            var packet = Packet(2, 2, 2, 2, 2, 1, 2);
            Receive(packet, 0);
            Receive(packet, 4);
            _server.Tick(5);
            Assert.That(registration.IsActive, Is.False);
            Assert.That(_retirements.Single(), Is.EqualTo(RuntimeTickInputBindingRetirementReason.RepairExpired));
            Assert.That(_executed, Is.Empty);
        }

        [Test]
        public void RepairArrivingAfterDeadlineCannotResurrectBindingBeforeMaintenance()
        {
            using var registration = Register();
            Receive(Packet(2, 2, 2, 2, 2, 1, 2), 0);
            Assert.That(Receive(Packet(1, 1, 1, 1, 2, 0, 1), 6), Is.EqualTo(RuntimeTickInputReceiveResult.Retired));
            Assert.That(_executed, Is.Empty);
            Assert.That(_retirements.Single(), Is.EqualTo(RuntimeTickInputBindingRetirementReason.RepairExpired));
        }

        [Test]
        public void CompletedIdleBindingHasNoInactivityTimeout()
        {
            using var registration = Register();
            Receive(Packet(1, 1, 1, 1, 1, 0, 1));
            _pending.Single().Processed(_first);
            _server.FlushCompletions();
            _server.Tick(10000);
            Assert.That(registration.IsActive, Is.True);
            Assert.That(_retirements, Is.Empty);
        }

        [Test]
        public void PendingBudgetExhaustionExplicitlyRetiresWithoutPartialPacketCustody()
        {
            using var registration = Register(policy: new RuntimeTickInputServerPolicy(2, 2, 4096, 64, 5));
            Receive(Packet(1, 1, 1, 1, 1, 0, 1));
            Receive(Packet(2, 2, 2, 2, 1, 0, 2));
            Assert.That(Receive(Packet(3, 3, 3, 3, 1, 0, 3)), Is.EqualTo(RuntimeTickInputReceiveResult.WindowExceeded));
            Assert.That(_acks.Count, Is.EqualTo(2));
            Assert.That(_executed.Count, Is.EqualTo(2));
            Assert.That(_pending.All(value => value.State == RuntimeInputCompletionState.Retired), Is.True);
            Assert.That(_retirements.Single(), Is.EqualTo(RuntimeTickInputBindingRetirementReason.WindowExceeded));
        }

        [Test]
        public void TerminalCachePrunesSafelyForLongRunningBindingAndOldIdsNeverExecute()
        {
            using var registration = Register(policy: new RuntimeTickInputServerPolicy(2, 2, 4096, 64, 5));
            Assert.That(_server.CanAttachConsumptionJournal(registration), Is.True);
            for (ulong sequence = 1; sequence <= 100; sequence++)
            {
                Receive(Packet(sequence, sequence, sequence, sequence, 1, 0, (int)sequence));
                _pending.Last().Processed(_first);
                _server.FlushCompletions();
            }
            Assert.That(registration.IsActive, Is.True);
            Assert.That(_executed.Count, Is.EqualTo(100));
            Assert.That(_receipts.Last().Receipt.CommittedThrough, Is.EqualTo(100));
            Assert.That(Receive(Packet(101, 1, 1, 1, 1, 0, 999)), Is.EqualTo(RuntimeTickInputReceiveResult.Duplicate));
            Assert.That(_executed.Count, Is.EqualTo(100));
            Assert.That(_server.TryGetTerminalStatus(Unit(1), out _), Is.False, "A forgotten fingerprint is not falsely reported as an exact retained fact.");
            Assert.That(_server.CanAttachConsumptionJournal(registration), Is.False, "Pruning transport evidence must never make an already used registration fresh again.");
        }

        [Test]
        public void JournalFreshnessRejectsForeignRegistrationButAnUnauthorizedPacketDoesNotConsumeIt()
        {
            using var registration = Register();
            using var foreign = new RuntimeTickInputServerCoordinator(_schema);
            using var other = foreign.Register<RuntimeInputConsumptionTestCommand>(Binding(), 37, (component, context, completion) => component.Executor = () => { }, Accept, unit => new RuntimeTickInputServerAssignment(unit.Unit, 7, 8, 9, 106), new RuntimeTickInputServerPolicy(64, 64, 1024 * 1024, 256, 5), new RuntimeCommandRatePolicy(10000, 10000), () => true);
            Assert.That(_server.CanAttachConsumptionJournal(other), Is.False);
            Assert.That(_server.Receive(Packet(1, 1, 1, 1, 1, 0, 1), Authority(38), 0, _acks.Add, _receipts.Add, () => true), Is.EqualTo(RuntimeTickInputReceiveResult.InvalidAuthority));
            Assert.That(_server.CanAttachConsumptionJournal(registration), Is.True);
            Receive(Packet(1, 1, 1, 1, 1, 0, 1));
            Assert.That(_server.CanAttachConsumptionJournal(registration), Is.False);
        }

        [Test]
        public void JournalFreshnessIsRecheckedAfterTheOwnerPredicateAdmitsAPacket()
        {
            var admit = false;
            using var registration = Register(current: () =>
            {
                if (admit)
                {
                    admit = false;
                    Receive(Packet(1, 1, 1, 1, 1, 0, 1));
                }
                return true;
            });
            Assert.That(_server.CanAttachConsumptionJournal(registration), Is.True);
            admit = true;
            Assert.That(_server.CanAttachConsumptionJournal(registration), Is.False);
            Assert.That(_executed.Count, Is.EqualTo(1));
        }

        [Test]
        public void AuthenticatedRetirementRequiresTheExactActiveBindingAndPreservesItsReason()
        {
            using var registration = Register();
            Assert.That(_server.RetireBinding(Binding(), 38, RuntimeTickInputBindingRetirementReason.RepairExpired), Is.False);
            Assert.That(_server.RetireBinding(Binding(2), 37, RuntimeTickInputBindingRetirementReason.RepairExpired), Is.False);
            Assert.That(_server.RetireBinding(Binding(), 37, (RuntimeTickInputBindingRetirementReason)0), Is.False);
            Assert.That(registration.IsActive, Is.True);
            Assert.That(_server.RetireBinding(Binding(), 37, RuntimeTickInputBindingRetirementReason.RepairExpired), Is.True);
            Assert.That(_server.RetireBinding(Binding(), 37, RuntimeTickInputBindingRetirementReason.OwnerRetired), Is.False);
            Assert.That(registration.IsActive, Is.False);
            Assert.That(_retirements, Is.EqualTo(new[] { RuntimeTickInputBindingRetirementReason.RepairExpired }));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void BatchRetirementClosesEverySiblingAndPendingCompletionBeforeAnyObserver(bool removeConnection)
        {
            using var first = Register();
            using var second = Register(binding: Binding(2));
            Receive(Packet(1, 1, 1, 1, 1, 0, 1));
            Receive(Packet(1, 1, 1, 1, 1, 0, 2, binding: Binding(2)));
            var observed = 0;
            _server.BindingRetired += (_, _) =>
            {
                observed++;
                Assert.That(first.IsActive || second.IsActive, Is.False);
                Assert.That(_pending.All(value => value.State == RuntimeInputCompletionState.Retired), Is.True);
                Assert.That(_server.TryGetRegistration(Binding(), out _) || _server.TryGetRegistration(Binding(2), out _), Is.False);
            };
            if (removeConnection)
            {
                _server.RemoveConnection(37);
            }
            else
            {
                Assert.That(_server.RetireBindings(new[] { Binding(), Binding(2), Binding() }, 38, RuntimeTickInputBindingRetirementReason.OwnerRetired), Is.Zero);
                Assert.That(first.IsActive && second.IsActive, Is.True);
                Assert.That(_server.RetireBindings(new[] { Binding(), Binding(2), Binding() }, 37, RuntimeTickInputBindingRetirementReason.OwnerRetired), Is.EqualTo(2));
            }
            Assert.That(observed, Is.EqualTo(2));
        }

        [Test]
        public void ConnectionRetirementCannotClearAReplacementRegistrationCreatedByAnObserver()
        {
            using var first = Register();
            RuntimeTickInputServerRegistration replacement = null;
            _server.BindingRetired += (registration, reason) =>
            {
                if (ReferenceEquals(registration, first))
                    replacement = Register(binding: Binding(2));
            };
            try
            {
                _server.RemoveConnection(37);
                Assert.That(_server.TryGetRegistration(Binding(2), out var current), Is.True);
                Assert.That(ReferenceEquals(current, replacement), Is.True);
                Assert.Throws<InvalidOperationException>(() => Register(binding: Binding(2)), "The replacement's lifetime certificate must survive cleanup of the previous connection.");
            }
            finally { replacement?.Dispose(); }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ThrowingObserverCannotHideFactsOrRetirementFromTheConsumptionJournal(bool retirement)
        {
            using var registration = Register();
            if (retirement)
                _server.BindingRetired += (_, _) => throw new InvalidOperationException("retirement observer");
            else
                _server.UnitFinalized += (_, _) => throw new InvalidOperationException("terminal observer");
            var budget = new RuntimeTemporalHistoryBudget(10000, 4);
            using (var journal = new RuntimeTickInputConsumptionJournal(_server, new RuntimeCoherentStreamIdentity(1, 9, 8, 7), budget, new RuntimeTickInputConsumptionJournalLimits(1, 4, 1)))
            {
                Assert.That(journal.Register(registration), Is.EqualTo(RuntimeTemporalHistoryResult.Success));
                LogAssert.Expect(LogType.Exception, new Regex(retirement ? "retirement observer" : "terminal observer"));
                if (retirement)
                {
                    registration.Dispose();
                    Assert.That(journal.Failure, Is.EqualTo(RuntimeTemporalHistoryResult.StaleBinding));
                }
                else
                {
                    Receive(Packet(1, 1, 1, 1, 1, 0, 1));
                    _pending.Single().Processed(_first);
                    _server.FlushCompletions();
                    Assert.That(journal.FactCount, Is.EqualTo(1));
                }
            }
            Assert.That(budget.ActiveReadLeases, Is.Zero);
            Assert.That(budget.RetainedBytes, Is.Zero);
        }

        [Test]
        public void RequiredForkAndContinuousPredecessorAreConflicts()
        {
            using var registration = Register();
            Receive(Packet(2, 2, 2, 2, 2, 1, 2));
            Assert.That(Receive(Packet(3, 3, 3, 3, 2, 1, 3)), Is.EqualTo(RuntimeTickInputReceiveResult.Conflict));
            using var other = Register(binding: Binding(2));
            Receive(Packet(1, 1, 1, 1, 1, 0, 1, binding: Binding(2)));
            Assert.That(Receive(Packet(2, 2, 2, 2, 2, 1, 2, binding: Binding(2))), Is.EqualTo(RuntimeTickInputReceiveResult.Conflict));
        }

        [Test]
        public void ReentrantInputForAnotherBindingIsDeliveredWithoutExtraNetworkTrafficOrTick()
        {
            using var second = Register(binding: Binding(2));
            using var first = Register(execute: (_, _, _) => Receive(Packet(1, 1, 1, 1, 1, 0, 2, binding: Binding(2))));
            Receive(Packet(1, 1, 1, 1, 1, 0, 1));
            Assert.That(_executed.Select(value => value.Value), Is.EqualTo(new[] { 1, 2 }));
            Assert.That(_contexts.Select(value => value.Unit.Unit.Binding.RegistrationEpoch), Is.EqualTo(new ulong[] { 1, 2 }));
        }

        [Test]
        public void MixedOriginCertificateSurvivesContinuousEvictionUntilRequiredSiblingArrives()
        {
            using var registration = Register(policy: new RuntimeTickInputServerPolicy(4, 3, 2100, 64, 5));
            var original = Command(10);
            Receive(PacketFromBundle(1, Bundle(1, original, 1, 1, 0, first: 1, last: 2), 2, 2));
            _pending.Single().Processed(_first);
            _server.FlushCompletions();
            Receive(Packet(2, 2, 3, 3, 1, 0, 20, requiredFrontier: 2));
            _pending.Last().Processed(_first);
            _server.FlushCompletions();
            Receive(Packet(3, 3, 4, 4, 1, 0, 30, requiredFrontier: 2));
            _pending.Last().Processed(_first);
            _server.FlushCompletions();
            Receive(PacketFromBundle(4, Bundle(1, original, 2, 2, 0, first: 1, last: 2), 4, 2));
            Assert.That(registration.IsActive, Is.True);
            Assert.That(_executed.Last(), Is.EqualTo((2u, 10)));
            Assert.That(_contexts.Last().Unit.Origin.Sequence, Is.EqualTo(1));
        }

        [Test]
        public void ChangedMissingSiblingPayloadCannotBypassRetainedOriginCertificate()
        {
            using var registration = Register(policy: new RuntimeTickInputServerPolicy(4, 3, 2100, 64, 5));
            Receive(PacketFromBundle(1, Bundle(1, Command(10), 1, 1, 0, first: 1, last: 2), 2, 2));
            _pending.Single().Processed(_first);
            _server.FlushCompletions();
            Receive(Packet(2, 2, 3, 3, 1, 0, 20, requiredFrontier: 2));
            _pending.Last().Processed(_first);
            _server.FlushCompletions();
            Receive(Packet(3, 3, 4, 4, 1, 0, 30, requiredFrontier: 2));
            _pending.Last().Processed(_first);
            _server.FlushCompletions();
            Assert.That(Receive(PacketFromBundle(4, Bundle(1, Command(99), 2, 2, 0, first: 1, last: 2), 4, 2)), Is.EqualTo(RuntimeTickInputReceiveResult.Conflict));
            Assert.That(_executed.All(value => value.Group != 2), Is.True);
        }

        private RuntimeTickInputServerRegistration Register(RuntimeTickInputBindingIdentity? binding = null, Action<RuntimeInputConsumptionTestCommand, RuntimeTickInputExecutionContext, RuntimeTickInputCompletion> execute = null, RuntimeCommandValidator<RuntimeInputConsumptionTestCommand> validator = null, RuntimeTickInputServerPolicy? policy = null, Func<bool> current = null)
        {
            return _server.Register<RuntimeInputConsumptionTestCommand>(binding ?? Binding(), 37, (component, context, completion) => component.Executor = () =>
            {
                _executed.Add((context.Unit.GroupId, component.Actor));
                _contexts.Add(context);
                _pending.Add(completion);
                execute?.Invoke(component, context, completion);
            }, validator ?? Accept, unit => new RuntimeTickInputServerAssignment(unit.Unit, 7, 8, 9, _serverTick), policy ?? new RuntimeTickInputServerPolicy(64, 64, 1024 * 1024, 256, 5), new RuntimeCommandRatePolicy(10000, 10000), current ?? (() => true));
        }

        private RuntimeCommandRejectCode Accept(in RuntimeInputConsumptionTestCommand component, in RuntimeCommandAuthority authority) => RuntimeCommandRejectCode.None;
        private RuntimeTickInputBindingIdentity Binding(ulong registrationEpoch = 1) => new(1, 2, 3, registrationEpoch, new NetObjectRef(new NetStoreRef(_first.Id, _first.StoreGeneration), 7), 1);
        private RuntimeTickInputUnitIdentity Unit(ulong sequence) => new(Binding(), sequence);
        private RuntimeCommandAuthority Authority(int sender = 37) => new(sender, true, generation => generation == _first.StoreGeneration, _first.StoreGeneration, target => target.Store.Equals(new NetStoreRef(_first.Id, _first.StoreGeneration)) && target.ObjectId == 7);
        private RuntimeTickInputReceiveResult Receive(RuntimeTickInputPacket packet, double now = 0) => _server.Receive(packet, Authority(), now, _acks.Add, _receipts.Add, () => true);

        private RuntimeTickInputPacket Packet(ulong packet, ulong origin, ulong producedThrough, ulong unit, uint group, ulong previous, int value, ulong? requiredFrontier = null, RuntimeTickInputBindingIdentity? binding = null, RuntimeInputConsumptionTestTransition[] transitions = null)
        {
            var scope = binding ?? Binding();
            return PacketFromBundle(packet, Bundle(origin, Command(value, transitions), unit, group, previous, scope), producedThrough, requiredFrontier ?? (group == 2 ? unit : 0), scope);
        }

        private RuntimeTickInputPacket PacketFromBundle(ulong packet, RuntimeTickInputOriginBundle bundle, ulong producedThrough, ulong requiredFrontier, RuntimeTickInputBindingIdentity? binding = null) => new(new RuntimeTickInputPacketIdentity(binding ?? Binding(), packet), _schema.GetTypeId(typeof(RuntimeInputConsumptionTestCommand)), producedThrough, requiredFrontier, new[] { bundle });

        private RuntimeTickInputOriginBundle Bundle(ulong origin, GameRuntimeCommand command, ulong unit, uint group, ulong previous, RuntimeTickInputBindingIdentity? binding = null, ulong first = 0, ulong last = 0)
        {
            var scope = binding ?? Binding();
            var identity = new RuntimeTickInputOriginIdentity(scope, origin);
            var payload = _schema.Encode(command, new RuntimeCommandSchemaTestContext(), out _);
            var descriptor = new RuntimeTickInputUnitDescriptor(new RuntimeTickInputUnitIdentity(scope, unit), identity, group, 100);
            return new RuntimeTickInputOriginBundle(identity, 100, payload, new[] { new RuntimeTickInputWireUnit(descriptor, previous) }, first, last);
        }

        private GameRuntimeCommand Command(int value, RuntimeInputConsumptionTestTransition[] transitions = null)
        {
            var command = new GameRuntimeCommand();
            command.AddOrReplace(new RuntimeInputConsumptionTestCommand { Actor = value, Motion = new RuntimeInputConsumptionTestMotion { Axes = value, Look = value }, Transitions = transitions?.ToList() ?? new List<RuntimeInputConsumptionTestTransition> { new(RuntimeInputConsumptionTestTransitionKind.Press, value, 100) } });
            return command;
        }

        private void Initialize(RuntimeStore store) { store.TakeRootRW().AddOrReplace(new RuntimeInputCoordinatorTestState()); store.FlushToQuiescence(); }
        private void Mutate(RuntimeStore store, int value) => store.TakeRootRW().TakeRW<RuntimeInputCoordinatorTestState>().Value = value;
        private int Value(RuntimeStore store) => store.TakeRootRO().TakeRO<RuntimeInputCoordinatorTestState>().Value;
    }
}
#endif
