#if UNITY_EDITOR && MIRROR
using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using DingoGameObjectsCMS.Mirror.Protocol;
using DingoGameObjectsCMS.RuntimeObjects.Commands;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;
using DingoGameObjectsCMS.Stores;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace DingoGameObjectsCMS.Tests.Editor
{
    public class RuntimeTypedCommandCoordinatorTests
    {
        private RuntimeCommandSchemaRegistry _schema;
        private RuntimeTypedCommandCoordinator _commands;
        private readonly List<int> _executed = new();
        private readonly List<RuntimeTypedCommandExecutionContext> _contexts = new();

        [SetUp]
        public void SetUp()
        {
            _schema = new RuntimeCommandSchemaRegistry();
            _schema.Register(new RuntimeInputCoordinatorTestCodec(), 1, new string('a', 64));
            _schema.Seal();
            _commands = new RuntimeTypedCommandCoordinator(_schema);
            _executed.Clear();
            _contexts.Clear();
        }
        [TearDown]
        public void TearDown() => _commands.Dispose();

        [Test]
        public void LocalAndRemoteUseSameSynchronousTypedExecutorAndTrustedContext()
        {
            using var registration = Register();
            var local = Command(5);
            local.Get<RuntimeInputCoordinatorTestCommand>().Executor = () => Assert.Fail("Binding must replace caller-supplied executable context.");
            Assert.That(_commands.DispatchLocal(local, Authority()).Accepted, Is.True);
            var envelope = Envelope(1, 6);
            Assert.That(_commands.Receive(envelope, Authority(), 0).Accepted, Is.True);
            Assert.That(_executed, Is.EqualTo(new[] { 5, 6 }));
            Assert.That(_contexts[0].IsLocal, Is.True);
            Assert.That(_contexts[1].IsLocal, Is.False);
            Assert.That(_contexts[1].SenderConnectionId, Is.EqualTo(37));
            Assert.That(_contexts[1].ExpectedStoreGeneration, Is.EqualTo(2));
            Assert.That(_contexts[0].IsCurrent, Is.False, "Execution contexts cannot be reused after the synchronous call.");
        }

        [Test]
        public void RemoteDuplicatesGenerationAndRateCannotRepeatAnActionButLocalBypassesRate()
        {
            using var registration = Register(rate: new RuntimeCommandRatePolicy(1, 1));
            Assert.That(_commands.Receive(Envelope(1, 1), Authority(), 0).Accepted, Is.True);
            Assert.That(_commands.Receive(Envelope(1, 1), Authority(), 0).RejectCode, Is.EqualTo(RuntimeCommandRejectCode.InvalidSequence));
            Assert.That(_commands.Receive(Envelope(2, 2), Authority(), 0).RejectCode, Is.EqualTo(RuntimeCommandRejectCode.RateLimited));
            Assert.That(_commands.DispatchLocal(Command(3), Authority()).Accepted, Is.True);
            var wrongGeneration = Envelope(3, 4);
            wrongGeneration.ExpectedStoreGeneration = 3;
            Assert.That(_commands.Receive(wrongGeneration, Authority(), 0).RejectCode, Is.EqualTo(RuntimeCommandRejectCode.InvalidStoreGeneration));
            Assert.That(_executed, Is.EqualTo(new[] { 1, 3 }));
        }

        [Test]
        public void DomainRejectionIsFinalAndSpecificToTheCurrentRequest()
        {
            using var registration = _commands.Register<RuntimeInputCoordinatorTestCommand>((_, _) => RuntimeCommandRejectCode.None, (command, context) => command.Executor = () => { _executed.Add(command.Value); if (command.Value == 2) context.Reject(RuntimeCommandRejectCode.ValidationFailed); }, 64, new RuntimeCommandRatePolicy(100, 100));
            Assert.That(_commands.Receive(Envelope(1, 2), Authority(), 0).RejectCode, Is.EqualTo(RuntimeCommandRejectCode.ValidationFailed));
            Assert.That(_commands.Receive(Envelope(2, 3), Authority(), 0).Accepted, Is.True);
            Assert.That(_executed, Is.EqualTo(new[] { 2, 3 }));
        }

        [Test]
        public void UnknownOversizedAndUnreadyRequestsCannotReachBindings()
        {
            using var registration = Register();
            var unknown = Envelope(1, 1);
            unknown.CommandTypeId = 999;
            Assert.That(_commands.Receive(unknown, Authority(), 0).RejectCode, Is.EqualTo(RuntimeCommandRejectCode.UnknownCommand));
            var oversized = Envelope(2, 2);
            oversized.Payload = new byte[65];
            Assert.That(_commands.Receive(oversized, Authority(), 0).RejectCode, Is.EqualTo(RuntimeCommandRejectCode.PayloadTooLarge));
            Assert.That(_commands.Receive(Envelope(3, 3), new RuntimeCommandAuthority(37, false, _ => true), 0).RejectCode, Is.EqualTo(RuntimeCommandRejectCode.SessionNotReady));
            Assert.That(_executed, Is.Empty);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void SynchronousDomainResultSurvivesRetirementDuringItsOwnCommittedOperation(bool rejected)
        {
            IDisposable registration = null;
            RuntimeTypedCommandExecutionContext captured = null;
            registration = _commands.Register<RuntimeInputCoordinatorTestCommand>((_, _) => RuntimeCommandRejectCode.None, (command, context) => command.Executor = () =>
            {
                _executed.Add(command.Value);
                captured = context;
                registration.Dispose();
                if (rejected)
                    context.Reject(RuntimeCommandRejectCode.ValidationFailed);
            }, 64, new RuntimeCommandRatePolicy(100, 100));
            var result = _commands.DispatchLocal(Command(1), Authority());
            Assert.That(result.Accepted, Is.EqualTo(!rejected));
            Assert.That(_executed, Is.EqualTo(new[] { 1 }));
            Assert.That(captured.IsCurrent, Is.False);
            captured.Reject(RuntimeCommandRejectCode.HandlerFailed);
            Assert.That(result.RejectCode, Is.EqualTo(rejected ? RuntimeCommandRejectCode.ValidationFailed : RuntimeCommandRejectCode.None));
        }

        [Test]
        public void ReplacingRegistrationFromValidatorRetiresTheOldExecution()
        {
            IDisposable successor = null;
            using var registration = _commands.Register<RuntimeInputCoordinatorTestCommand>((_, _) => { successor = Register(); return RuntimeCommandRejectCode.None; }, (command, _) => command.Executor = () => Assert.Fail("Retired binder must never execute."), 64, new RuntimeCommandRatePolicy(100, 100));
            Assert.That(_commands.Receive(Envelope(1, 4), Authority(), 0).Accepted, Is.False);
            Assert.That(_commands.Receive(Envelope(2, 5), Authority(), 0).Accepted, Is.True);
            Assert.That(_executed, Is.EqualTo(new[] { 5 }));
            successor.Dispose();
        }

        [Test]
        public void DisposedOrReboundOwnerCannotExecuteOrPublishSuccess()
        {
            var current = true;
            using var registration = _commands.Register<RuntimeInputCoordinatorTestCommand>((_, _) => RuntimeCommandRejectCode.None, (command, _) => { command.Executor = () => _executed.Add(command.Value); current = false; }, 64, new RuntimeCommandRatePolicy(100, 100));
            Assert.That(_commands.Receive(Envelope(1, 4), Authority(), 0, () => current).Accepted, Is.False);
            Assert.That(_executed, Is.Empty);
            registration.Dispose();
            Assert.That(_commands.DispatchLocal(Command(5), Authority()).Accepted, Is.False);
        }

        [Test]
        public void ConnectionReplacementStartsItsOwnSequenceWithoutRevivingOldDuplicates()
        {
            using var registration = Register();
            Assert.That(_commands.Receive(Envelope(1, 1), Authority(), 0).Accepted, Is.True);
            _commands.RemoveConnection(37);
            Assert.That(_commands.Receive(Envelope(1, 2), Authority(), 0).Accepted, Is.True);
            Assert.That(_executed, Is.EqualTo(new[] { 1, 2 }));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void SharedValidatorNormalizesRejectionAndExceptionForBothRoutes(bool throws)
        {
            using var registration = _commands.Register<RuntimeInputCoordinatorTestCommand>((_, _) => throws ? throw new InvalidOperationException("typed validation failure") : RuntimeCommandRejectCode.RateLimited, (command, _) => command.Executor = () => Assert.Fail("Rejected validation cannot invoke logic."), 64, new RuntimeCommandRatePolicy(100, 100));
            if (throws)
                LogAssert.Expect(LogType.Exception, new Regex("InvalidOperationException: typed validation failure"));
            Assert.That(_commands.DispatchLocal(Command(1), Authority()).RejectCode, Is.EqualTo(RuntimeCommandRejectCode.ValidationFailed));
            if (throws)
                LogAssert.Expect(LogType.Exception, new Regex("InvalidOperationException: typed validation failure"));
            Assert.That(_commands.Receive(Envelope(1, 1), Authority(), 0).RejectCode, Is.EqualTo(RuntimeCommandRejectCode.ValidationFailed));
        }

        [Test]
        public void ServerCommandBindingRetirementAndExecutionRemainImmediate()
        {
            using var server = new RuntimeServerCommandCoordinator(_schema);
            using var registration = server.Register<RuntimeInputCoordinatorTestCommand>((command, context) => command.Executor = () => { Assert.That(context.IsCurrent, Is.True); _executed.Add(command.Value); });
            Assert.That(server.ExecuteLocal(Command(8), 2), Is.True);
            Assert.That(server.Receive(Envelope(1, 9), () => true), Is.True);
            registration.Dispose();
            Assert.That(server.Receive(Envelope(2, 10), () => true), Is.False);
            Assert.That(_executed, Is.EqualTo(new[] { 8, 9 }));
        }

        [Test]
        public void ServerCommandBinderCannotInvokeAReplacementOwner()
        {
            using var server = new RuntimeServerCommandCoordinator(_schema);
            IDisposable replacement = null;
            using var registration = server.Register<RuntimeInputCoordinatorTestCommand>((command, _) => { command.Executor = () => Assert.Fail("Old binding cannot execute after replacement."); replacement = server.Register<RuntimeInputCoordinatorTestCommand>((next, _) => next.Executor = () => _executed.Add(next.Value)); });
            Assert.That(server.Receive(Envelope(1, 1), () => true), Is.False);
            Assert.That(server.Receive(Envelope(2, 2), () => true), Is.True);
            Assert.That(_executed, Is.EqualTo(new[] { 2 }));
            replacement.Dispose();
        }

        [Test]
        public void RetainedDisposedRegistrationLeasesReleaseTheirFeatureCallbacks()
        {
            var registration = (RuntimeTypedCommandRegistration)Register();
            using var server = new RuntimeServerCommandCoordinator(_schema);
            var serverRegistration = (RuntimeServerCommandRegistration)server.Register<RuntimeInputCoordinatorTestCommand>((command, _) => command.Executor = () => _executed.Add(command.Value));
            registration.Dispose();
            serverRegistration.Dispose();
            Assert.That(registration.IsActive, Is.False);
            Assert.That(registration.Validate, Is.Null);
            Assert.That(registration.Bind, Is.Null);
            Assert.That(serverRegistration.IsActive, Is.False);
            Assert.That(serverRegistration.Bind, Is.Null);
            Assert.That(_commands.DispatchLocal(Command(1), Authority()).Accepted, Is.False);
            Assert.That(server.ExecuteLocal(Command(2), 2), Is.False);
            Assert.That(_executed, Is.Empty);
        }

        [Test]
        public void RegistrationInfersItsPayloadBudgetFromTheGeneratedSchema()
        {
            var schema = new RuntimeCommandSchemaRegistry();
            schema.Register(new RuntimeInputCoordinatorTestCodec(), 1, new string('a', 64), 4);
            schema.Seal();
            using var commands = new RuntimeTypedCommandCoordinator(schema);
            using var registration = commands.Register<RuntimeInputCoordinatorTestCommand>((_, _) => RuntimeCommandRejectCode.None, (command, _) => command.Executor = () => _executed.Add(command.Value), new RuntimeCommandRatePolicy(100, 100));
            var oversized = commands.Encode(Command(1), 2, 1, StoreRealm.Server);
            oversized.Payload = new byte[5];
            Assert.That(commands.Receive(oversized, Authority(), 0).RejectCode, Is.EqualTo(RuntimeCommandRejectCode.PayloadTooLarge));
            Assert.That(commands.Receive(commands.Encode(Command(2), 2, 2, StoreRealm.Server), Authority(), 0).Accepted, Is.True);
            Assert.That(_executed, Is.EqualTo(new[] { 2 }));
        }

        [TestCase(false, false)]
        [TestCase(true, false)]
        [TestCase(false, true)]
        [TestCase(true, true)]
        public void LastGenerationPredicateCannotRetireTheOwnerAndStillStartExecution(bool local, bool retireCoordinator)
        {
            IDisposable registration = null;
            var armed = false;
            var readsAfterBind = 0;
            var authority = new RuntimeCommandAuthority(37, true, generation =>
            {
                if (armed && ++readsAfterBind == 2)
                {
                    if (retireCoordinator)
                        _commands.Dispose();
                    else
                        registration.Dispose();
                }
                return generation == 2;
            }, 2);
            registration = _commands.Register<RuntimeInputCoordinatorTestCommand>((_, _) => RuntimeCommandRejectCode.None, (command, _) =>
            {
                command.Executor = () => _executed.Add(command.Value);
                armed = true;
            }, 64, new RuntimeCommandRatePolicy(100, 100));
            var result = local ? _commands.DispatchLocal(Command(1), authority) : _commands.Receive(Envelope(1, 1), authority, 0);
            Assert.That(result.RejectCode, Is.EqualTo(RuntimeCommandRejectCode.ValidationFailed));
            Assert.That(_executed, Is.Empty);
            registration.Dispose();
        }

        [TestCase(false)]
        [TestCase(true)]
        public void LastGenerationPredicateBeforeValidationCannotInvokeDisposedCallbacks(bool local)
        {
            IDisposable registration = null;
            var reads = 0;
            var authority = new RuntimeCommandAuthority(37, true, generation =>
            {
                if (++reads == 3)
                    registration.Dispose();
                return generation == 2;
            }, 2);
            registration = _commands.Register<RuntimeInputCoordinatorTestCommand>((_, _) => { Assert.Fail("Retired validation cannot run."); return RuntimeCommandRejectCode.None; }, (command, _) => command.Executor = () => _executed.Add(command.Value), 64, new RuntimeCommandRatePolicy(100, 100));
            var result = local ? _commands.DispatchLocal(Command(1), authority) : _commands.Receive(Envelope(1, 1), authority, 0);
            Assert.That(result.RejectCode, Is.EqualTo(RuntimeCommandRejectCode.ValidationFailed));
            Assert.That(_executed, Is.Empty);
            registration.Dispose();
        }

        [TestCase(false)]
        [TestCase(true)]
        public void EntryCurrentCallbackCannotRedirectAnOrdinaryCommandToItsReplacement(bool local)
        {
            using var original = Register();
            IDisposable replacement = null;
            bool Current()
            {
                replacement ??= Register();
                return true;
            }
            var result = local ? _commands.DispatchLocal(Command(1), Authority(), Current) : _commands.Receive(Envelope(1, 1), Authority(), 0, Current);
            Assert.That(result.Accepted, Is.False);
            Assert.That(_executed, Is.Empty);
            var next = local ? _commands.DispatchLocal(Command(2), Authority()) : _commands.Receive(Envelope(2, 2), Authority(), 0);
            Assert.That(next.Accepted, Is.True);
            Assert.That(_executed, Is.EqualTo(new[] { 2 }));
            replacement.Dispose();
        }

        [TestCase(false)]
        [TestCase(true)]
        public void LastGenerationPredicateCannotFinishTheFrameAndStillStartExecution(bool local)
        {
            RuntimeTypedCommandExecutionContext captured = null;
            var readsAfterBind = 0;
            var authority = new RuntimeCommandAuthority(37, true, generation =>
            {
                if (captured != null && ++readsAfterBind == 2)
                    captured.Finish();
                return generation == 2;
            }, 2);
            using var registration = _commands.Register<RuntimeInputCoordinatorTestCommand>((_, _) => RuntimeCommandRejectCode.None, (command, context) =>
            {
                command.Executor = () => _executed.Add(command.Value);
                captured = context;
            }, 64, new RuntimeCommandRatePolicy(100, 100));
            var result = local ? _commands.DispatchLocal(Command(1), authority) : _commands.Receive(Envelope(1, 1), authority, 0);
            Assert.That(result.RejectCode, Is.EqualTo(RuntimeCommandRejectCode.ValidationFailed));
            Assert.That(_executed, Is.Empty);
        }

        [TestCase(false, false)]
        [TestCase(true, false)]
        [TestCase(false, true)]
        [TestCase(true, true)]
        public void PublicExecutionContextReportsRetirementFromItsLastAuthorityCallback(bool local, bool retireCoordinator)
        {
            IDisposable registration = null;
            var armed = false;
            var authorityReads = 0;
            bool? observedCurrent = null;
            var authority = new RuntimeCommandAuthority(37, true, generation =>
            {
                if (armed && ++authorityReads == 2)
                {
                    if (retireCoordinator)
                        _commands.Dispose();
                    else
                        registration.Dispose();
                }
                return generation == 2;
            }, 2);
            registration = _commands.Register<RuntimeInputCoordinatorTestCommand>((_, _) => RuntimeCommandRejectCode.None, (command, context) => command.Executor = () =>
            {
                armed = true;
                observedCurrent = context.IsCurrent;
                _executed.Add(command.Value);
            }, 64, new RuntimeCommandRatePolicy(100, 100));
            var result = local ? _commands.DispatchLocal(Command(1), authority) : _commands.Receive(Envelope(1, 1), authority, 0);
            Assert.That(observedCurrent, Is.False, "The public context must see retirement caused by its own final authority callback.");
            Assert.That(result.Accepted, Is.True, "Retirement during an already executing domain operation cannot change its final result.");
            Assert.That(_executed, Is.EqualTo(new[] { 1 }));
            registration.Dispose();
        }

        [TestCase(false)]
        [TestCase(true)]
        public void EntryCurrentCallbackCannotRedirectAServerCommandToItsReplacement(bool local)
        {
            using var server = new RuntimeServerCommandCoordinator(_schema);
            using var original = server.Register<RuntimeInputCoordinatorTestCommand>((command, _) => command.Executor = () => _executed.Add(command.Value));
            IDisposable replacement = null;
            bool Current()
            {
                replacement ??= server.Register<RuntimeInputCoordinatorTestCommand>((command, _) => command.Executor = () => _executed.Add(command.Value));
                return true;
            }
            var accepted = local ? server.ExecuteLocal(Command(1), 2, Current) : server.Receive(Envelope(1, 1), Current);
            Assert.That(accepted, Is.False);
            Assert.That(_executed, Is.Empty);
            Assert.That(server.ExecuteLocal(Command(2), 2), Is.True);
            Assert.That(_executed, Is.EqualTo(new[] { 2 }));
            replacement.Dispose();
        }

        [TestCase(false)]
        [TestCase(true)]
        public void CurrentCallbackCannotFinishTheServerFrameAndStillStartExecution(bool local)
        {
            using var server = new RuntimeServerCommandCoordinator(_schema);
            RuntimeServerCommandExecutionContext captured = null;
            using var registration = server.Register<RuntimeInputCoordinatorTestCommand>((command, context) =>
            {
                command.Executor = () => _executed.Add(command.Value);
                captured = context;
            });
            bool Current()
            {
                captured?.Finish();
                return true;
            }
            var accepted = local ? server.ExecuteLocal(Command(1), 2, Current) : server.Receive(Envelope(1, 1), Current);
            Assert.That(accepted, Is.False);
            Assert.That(_executed, Is.Empty);
        }

        [Test]
        public void DecoderCannotRedirectAServerCommandToItsReplacement()
        {
            var codec = new RuntimeTypedCommandCallbackTestCodec();
            var schema = new RuntimeCommandSchemaRegistry();
            schema.Register(codec, 1, new string('a', 64));
            schema.Seal();
            using var server = new RuntimeServerCommandCoordinator(schema);
            using var original = server.Register<RuntimeInputCoordinatorTestCommand>((command, _) => command.Executor = () => _executed.Add(command.Value));
            IDisposable replacement = null;
            codec.OnRead = () => replacement = server.Register<RuntimeInputCoordinatorTestCommand>((command, _) => command.Executor = () => _executed.Add(command.Value));
            Assert.That(server.Receive(Envelope(1, 1), () => true), Is.False);
            Assert.That(_executed, Is.Empty);
            Assert.That(server.ExecuteLocal(Command(2), 2), Is.True);
            Assert.That(_executed, Is.EqualTo(new[] { 2 }));
            replacement.Dispose();
        }

        private IDisposable Register(RuntimeCommandRatePolicy? rate = null) => _commands.Register<RuntimeInputCoordinatorTestCommand>((_, _) => RuntimeCommandRejectCode.None, (command, context) => { _contexts.Add(context); command.Executor = () => _executed.Add(command.Value); }, 64, rate ?? new RuntimeCommandRatePolicy(100, 100));
        private RuntimeCommandEnvelope Envelope(ulong sequence, int value) => _commands.Encode(Command(value), 2, sequence, StoreRealm.Server);
        private static RuntimeCommandAuthority Authority() => new(37, true, generation => generation == 2, 2);
        private static GameRuntimeCommand Command(int value) { var command = new GameRuntimeCommand(); command.AddOrReplace(new RuntimeInputCoordinatorTestCommand { Value = value }); return command; }
    }

    public class RuntimeTypedCommandCallbackTestCodec : RuntimeInputCoordinatorTestCodec
    {
        public Action OnRead;
        protected override RuntimeInputCoordinatorTestCommand ReadCanonicalTyped(CanonicalPatchBinaryReader reader, RuntimePatchCodecContext context)
        {
            OnRead?.Invoke();
            return base.ReadCanonicalTyped(reader, context);
        }
    }
}
#endif
