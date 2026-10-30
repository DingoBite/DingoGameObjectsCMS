#if UNITY_EDITOR && MIRROR
using System;
using DingoGameObjectsCMS.Mirror.Protocol;
using DingoGameObjectsCMS.RuntimeObjects.Commands;
using DingoGameObjectsCMS.Tests.Editor.Generated;
using Mirror;
using NUnit.Framework;

namespace DingoGameObjectsCMS.Tests.Editor
{
    public class RuntimeProtocolEnumValidationTests
    {
        [Test]
        public void CommandRejectCodeMatchesTheDeclaredByteDomainIncludingSuccess()
        {
            for (var raw = 0; raw <= byte.MaxValue; raw++)
            {
                var value = (RuntimeCommandRejectCode)raw;
                Assert.That(RuntimeProtocolEnumValidation.IsDefined(value), Is.EqualTo(Enum.IsDefined(typeof(RuntimeCommandRejectCode), value)), $"Reject code {raw}");
            }
            Assert.That(RuntimeProtocolEnumValidation.IsDefined(RuntimeCommandRejectCode.None), Is.True);
        }

        [Test]
        public void CoherentRetirementReasonMatchesEveryDeclaredByteValue()
        {
            for (var raw = 0; raw <= byte.MaxValue; raw++)
            {
                var value = (RuntimeCoherentSampleRetirementReason)raw;
                Assert.That(RuntimeProtocolEnumValidation.IsDefined(value), Is.EqualTo(Enum.IsDefined(typeof(RuntimeCoherentSampleRetirementReason), value)), $"Coherent retirement {raw}");
            }
        }

        [Test]
        public void TickRetirementReasonMatchesEveryDeclaredByteValue()
        {
            for (var raw = 0; raw <= byte.MaxValue; raw++)
            {
                var value = (RuntimeTickInputBindingRetirementReason)raw;
                Assert.That(RuntimeProtocolEnumValidation.IsDefined(value), Is.EqualTo(Enum.IsDefined(typeof(RuntimeTickInputBindingRetirementReason), value)), $"Tick retirement {raw}");
            }
        }

        [Test]
        public void RecoveryConstructorAcceptsExactlyTheDeclaredReasons()
        {
            var stream = new RuntimeCoherentStreamIdentity(1, 2, 3, 4);
            for (var raw = 0; raw <= byte.MaxValue; raw++)
            {
                var value = (RuntimeCoherentSampleRecoveryReason)raw;
                if (Enum.IsDefined(typeof(RuntimeCoherentSampleRecoveryReason), value))
                {
                    var request = new RuntimeCoherentSampleRecoveryRequest(stream, 5, value);
                    Assert.That(request.IsValid, Is.True);
                    Assert.That(request.Stream, Is.EqualTo(stream));
                    Assert.That(request.RequestId, Is.EqualTo(5));
                    Assert.That(request.Reason, Is.EqualTo(value));
                }
                else
                {
                    Assert.Throws<ArgumentException>(() => new RuntimeCoherentSampleRecoveryRequest(stream, 5, value), $"Recovery reason {raw}");
                }
            }
            Assert.That(default(RuntimeCoherentSampleRecoveryRequest).IsValid, Is.False);
            Assert.Throws<ArgumentException>(() => new RuntimeCoherentSampleRecoveryRequest(default, 5, RuntimeCoherentSampleRecoveryReason.MissingBase));
            Assert.Throws<ArgumentException>(() => new RuntimeCoherentSampleRecoveryRequest(stream, 0, RuntimeCoherentSampleRecoveryReason.MissingBase));
        }

        [Test]
        public void StreamMembershipAcceptsExactlyTheDeclaredByteDomain()
        {
            for (var raw = 0; raw <= byte.MaxValue; raw++)
            {
                var value = (RuntimeStateStreamMembership)raw;
                if (Enum.IsDefined(typeof(RuntimeStateStreamMembership), value))
                {
                    Assert.That(new EnumStateStreamProfile(value, RuntimeStateStreamLifetime.StructuralRuntimeObject).Membership, Is.EqualTo(value));
                }
                else
                {
                    var error = Assert.Throws<ArgumentOutOfRangeException>(() => new EnumStateStreamProfile(value, RuntimeStateStreamLifetime.StructuralRuntimeObject), $"Membership {raw}");
                    Assert.That(error.ParamName, Is.EqualTo("membership"));
                }
            }
        }

        [Test]
        public void StreamLifetimeAcceptsExactlyTheDeclaredByteDomain()
        {
            for (var raw = 0; raw <= byte.MaxValue; raw++)
            {
                var value = (RuntimeStateStreamLifetime)raw;
                if (Enum.IsDefined(typeof(RuntimeStateStreamLifetime), value))
                {
                    Assert.That(new EnumStateStreamProfile(RuntimeStateStreamMembership.Independent, value).Lifetime, Is.EqualTo(value));
                }
                else
                {
                    var error = Assert.Throws<ArgumentOutOfRangeException>(() => new EnumStateStreamProfile(RuntimeStateStreamMembership.Independent, value), $"Lifetime {raw}");
                    Assert.That(error.ParamName, Is.EqualTo("lifetime"));
                }
            }
        }

        [Test]
        public void StreamValidationPreservesEarlierChecksAndTheMembershipLifetimeConstraint()
        {
            var error = Assert.Throws<ArgumentOutOfRangeException>(() => new EnumStateStreamProfile(0, 0, 0));
            Assert.That(error.ParamName, Is.EqualTo("streamTypeId"));
            error = Assert.Throws<ArgumentOutOfRangeException>(() => new EnumStateStreamProfile(0, 0));
            Assert.That(error.ParamName, Is.EqualTo("membership"));
            error = Assert.Throws<ArgumentOutOfRangeException>(() => new EnumStateStreamProfile(RuntimeStateStreamMembership.Independent, 0));
            Assert.That(error.ParamName, Is.EqualTo("lifetime"));
            var mismatch = Assert.Throws<ArgumentException>(() => new EnumStateStreamProfile(RuntimeStateStreamMembership.AcknowledgedRuntimeObject, RuntimeStateStreamLifetime.EphemeralStreamEntity));
            Assert.That(mismatch.ParamName, Is.EqualTo("membership"));
        }

        [Test]
        public void InputUnitKindAcceptsExactlyTheDeclaredByteDomain()
        {
            var field = new RuntimeInputFieldPath(0);
            for (var raw = 0; raw <= byte.MaxValue; raw++)
            {
                var value = (RuntimeInputConsumptionKind)raw;
                if (Enum.IsDefined(typeof(RuntimeInputConsumptionKind), value))
                {
                    var unit = new RuntimeInputUnitSchema(1, value, field);
                    Assert.That(unit.Kind, Is.EqualTo(value));
                    Assert.That(unit.UnitId, Is.EqualTo(1));
                    Assert.That(unit.Fields.Count, Is.EqualTo(1));
                }
                else
                {
                    var error = Assert.Throws<ArgumentOutOfRangeException>(() => new RuntimeInputUnitSchema(1, value, field), $"Input kind {raw}");
                    Assert.That(error.ParamName, Is.EqualTo("kind"));
                }
            }
        }

        [Test]
        public void InputUnitChecksIdentityThenKindBeforeInspectingFields()
        {
            var error = Assert.Throws<ArgumentOutOfRangeException>(() => new RuntimeInputUnitSchema(0, 0, null));
            Assert.That(error.ParamName, Is.EqualTo("unitId"));
            error = Assert.Throws<ArgumentOutOfRangeException>(() => new RuntimeInputUnitSchema(1, 0, null));
            Assert.That(error.ParamName, Is.EqualTo("kind"));
            Assert.Throws<ArgumentException>(() => new RuntimeInputUnitSchema(1, RuntimeInputConsumptionKind.Continuous));
            Assert.That(new RuntimeInputUnitSchema(1, RuntimeInputConsumptionKind.OrderedTransition).Fields.Count, Is.Zero);
        }

        [Test]
        public void CoherentRetirementWirePreservesEveryReasonAndRejectsEveryUnknownByte()
        {
            var stream = new RuntimeCoherentStreamIdentity(1, 2, 3, 4);
            for (var raw = 0; raw <= byte.MaxValue; raw++)
            {
                var reason = (RuntimeCoherentSampleRetirementReason)raw;
                var expected = ControlBytes((byte)raw, false);
                using var writer = NetworkWriterPool.Get();
                using var reader = NetworkReaderPool.Get(expected);
                if (Enum.IsDefined(typeof(RuntimeCoherentSampleRetirementReason), reason))
                {
                    writer.WriteRtCoherentSampleRetired(new RtCoherentSampleRetired { Stream = stream, Reason = reason });
                    Assert.That(writer.ToArray(), Is.EqualTo(expected));
                    var decoded = reader.ReadRtCoherentSampleRetired();
                    Assert.That(decoded.Stream, Is.EqualTo(stream));
                    Assert.That(decoded.Reason, Is.EqualTo(reason));
                    Assert.That(reader.Remaining, Is.Zero);
                }
                else
                {
                    Assert.Throws<ArgumentException>(() => writer.WriteRtCoherentSampleRetired(new RtCoherentSampleRetired { Stream = stream, Reason = reason }));
                    Assert.That(writer.Position, Is.Zero, "An invalid reason must not write a partial frame.");
                    var error = Assert.Throws<FormatException>(() => reader.ReadRtCoherentSampleRetired());
                    Assert.That(error.Message, Is.EqualTo("A coherent retirement has an unknown reason."));
                }
            }
        }

        [Test]
        public void RecoveryWirePreservesDeclaredReasonsAndConstructorFailureForUnknownValues()
        {
            var stream = new RuntimeCoherentStreamIdentity(1, 2, 3, 4);
            for (var raw = 0; raw <= byte.MaxValue; raw++)
            {
                var reason = (RuntimeCoherentSampleRecoveryReason)raw;
                var expected = ControlBytes((byte)raw, true);
                using var writer = NetworkWriterPool.Get();
                using var reader = NetworkReaderPool.Get(expected);
                if (Enum.IsDefined(typeof(RuntimeCoherentSampleRecoveryReason), reason))
                {
                    writer.WriteRtCoherentSampleRecovery(new RtCoherentSampleRecovery { Value = new RuntimeCoherentSampleRecoveryRequest(stream, 5, reason) });
                    Assert.That(writer.ToArray(), Is.EqualTo(expected));
                    var decoded = reader.ReadRtCoherentSampleRecovery().Value;
                    Assert.That(decoded.Stream, Is.EqualTo(stream));
                    Assert.That(decoded.RequestId, Is.EqualTo(5));
                    Assert.That(decoded.Reason, Is.EqualTo(reason));
                    Assert.That(reader.Remaining, Is.Zero);
                }
                else
                {
                    // The existing constructor rejects before the reader's later format/end checks.
                    Assert.Throws<ArgumentException>(() => reader.ReadRtCoherentSampleRecovery(), $"Recovery wire reason {raw}");
                }
            }
        }

        [Test]
        public void UnknownReasonsStillPrecedeTrailingBytesAndDefaultWritesRemainEmpty()
        {
            var retired = ControlBytes(255, false);
            Array.Resize(ref retired, retired.Length + 1);
            using var retiredReader = NetworkReaderPool.Get(retired);
            Assert.That(Assert.Throws<FormatException>(() => retiredReader.ReadRtCoherentSampleRetired()).Message, Is.EqualTo("A coherent retirement has an unknown reason."));
            var recovery = ControlBytes(255, true);
            Array.Resize(ref recovery, recovery.Length + 1);
            using var recoveryReader = NetworkReaderPool.Get(recovery);
            Assert.Throws<ArgumentException>(() => recoveryReader.ReadRtCoherentSampleRecovery());
            using var writer = NetworkWriterPool.Get();
            Assert.Throws<ArgumentException>(() => writer.WriteRtCoherentSampleRecovery(default));
            Assert.Throws<ArgumentException>(() => writer.WriteRtCoherentSampleRetired(default));
            Assert.That(writer.Position, Is.Zero);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void TickRetirementValidatesReasonAndSenderBeforeDetachingTheBinding(bool batch)
        {
            var schema = RuntimeInputConsumptionFixtureGenerated.CreateRegistry();
            var binding = new RuntimeTickInputBindingIdentity(1, 2, 3, 4, new NetObjectRef(new NetStoreRef("enum-validation", 1), 7), 1);
            for (var raw = 0; raw <= byte.MaxValue; raw++)
            {
                var reason = (RuntimeTickInputBindingRetirementReason)raw;
                var defined = Enum.IsDefined(typeof(RuntimeTickInputBindingRetirementReason), reason);
                using var server = new RuntimeTickInputServerCoordinator(schema);
                var callbacks = 0;
                var observed = (RuntimeTickInputBindingRetirementReason)0;
                server.BindingRetired += (_, value) => { callbacks++; observed = value; };
                using var registration = server.Register<RuntimeInputConsumptionTestCommand>(binding, 37, (_, _, _) => Assert.Fail("Retirement must not execute input."), Accept,
                    unit => new RuntimeTickInputServerAssignment(unit.Unit, 7, 8, 9, 106), new RuntimeTickInputServerPolicy(64, 64, 1024 * 1024, 256, 5), new RuntimeCommandRatePolicy(10000, 10000), () => true);
                Assert.That(Retire(server, binding, 38, reason, batch), Is.False);
                Assert.That(registration.IsActive, Is.True);
                Assert.That(Retire(server, binding, 37, reason, batch), Is.EqualTo(defined), $"Retirement reason {raw}");
                Assert.That(registration.IsActive, Is.EqualTo(!defined));
                Assert.That(callbacks, Is.EqualTo(defined ? 1 : 0));
                if (!defined)
                {
                    Assert.That(server.TryGetRegistration(binding, out var retained), Is.True);
                    Assert.That(retained, Is.SameAs(registration));
                    Assert.That(Retire(server, binding, 37, RuntimeTickInputBindingRetirementReason.OwnerRetired, batch), Is.True);
                    Assert.That(observed, Is.EqualTo(RuntimeTickInputBindingRetirementReason.OwnerRetired));
                }
                else
                {
                    Assert.That(observed, Is.EqualTo(reason));
                }
                Assert.That(callbacks, Is.EqualTo(1));
                server.Dispose();
                Assert.That(Retire(server, binding, 37, (RuntimeTickInputBindingRetirementReason)255, batch), Is.False);
                Assert.That(callbacks, Is.EqualTo(1));
            }
        }

        private static bool Retire(RuntimeTickInputServerCoordinator server, RuntimeTickInputBindingIdentity binding, int connectionId, RuntimeTickInputBindingRetirementReason reason, bool batch)
        {
            return batch ? server.RetireBindings(new[] { binding }, connectionId, reason) != 0 : server.RetireBinding(binding, connectionId, reason);
        }

        private static RuntimeCommandRejectCode Accept(in RuntimeInputConsumptionTestCommand command, in RuntimeCommandAuthority authority) => RuntimeCommandRejectCode.None;

        private static byte[] ControlBytes(byte reason, bool recovery)
        {
            // Frozen little-endian wire: four stream ids, then the optional request id.
            var bytes = new byte[recovery ? 41 : 33];
            bytes[0] = 1; bytes[8] = 2; bytes[16] = 3; bytes[24] = 4;
            if (recovery)
                bytes[32] = 5;
            bytes[bytes.Length - 1] = reason;
            return bytes;
        }

        public class EnumStateStreamProfile : RuntimeStateStreamProfile
        {
            public EnumStateStreamProfile(RuntimeStateStreamMembership membership, RuntimeStateStreamLifetime lifetime, uint streamTypeId = 1)
                : base(streamTypeId, "enum-validation", "tests/enum-validation", 1, new string('a', 64), membership, lifetime) { }

            public override void ValidatePackedSample(in RuntimePackedStateStreamSample sample) { }
        }
    }
}
#endif
