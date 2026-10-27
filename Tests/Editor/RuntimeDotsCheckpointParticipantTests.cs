using System;
using DingoGameObjectsCMS.RuntimeObjects.Commands;
using DingoGameObjectsCMS.RuntimeObjects.DotsState;
using DingoGameObjectsCMS.RuntimeObjects.Replay;
using NUnit.Framework;
using Unity.Entities;

namespace DingoGameObjectsCMS.Tests.Editor
{
    public struct CheckpointParticipantTestValue : IComponentData
    {
        public int Value;
    }

    public class RuntimeDotsCheckpointParticipantTests
    {
        private const string SCHEMA = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

        [Test]
        public void FullCheckpoint_RecreatesStableTopologyBeforeApplyingState()
        {
            using var source = new World("checkpoint-source");
            using var target = new World("checkpoint-target");
            var topology = CreateTopology(source);
            var key = new RuntimeDotsStateEntityKey("map", 12, 99);
            var entity = source.EntityManager.CreateEntity(typeof(CheckpointParticipantTestValue));
            source.EntityManager.SetComponentData(entity, new CheckpointParticipantTestValue { Value = 37 });
            topology.Track(key, entity, 1);
            var participant = CreateParticipant(topology);
            using var writer = new RuntimeReplayCheckpointWriter();
            participant.Capture(writer);
            var targetTopology = CreateTopology(target);
            var restored = CreateParticipant(targetTopology);
            using var reader = new RuntimeReplayCheckpointReader(writer.ToArray());
            restored.Restore(reader);
            reader.RequireEnd();
            Assert.That(targetTopology.TryGet(key, out var projection), Is.True);
            Assert.That(target.EntityManager.GetComponentData<CheckpointParticipantTestValue>(projection.Entity).Value, Is.EqualTo(37));
            Assert.That(projection.Topology.DefinitionIndex, Is.EqualTo(1));
        }

        [Test]
        public void DirtyOutcomes_UpdateOnlyMarkedProductsAndPersistRemoval()
        {
            using var source = new World("delta-source");
            using var target = new World("delta-target");
            var sourceTopology = CreateTopology(source);
            var sourceParticipant = CreateParticipant(sourceTopology);
            var key = new RuntimeDotsStateEntityKey("map", 2, 7);
            var entity = source.EntityManager.CreateEntity(typeof(CheckpointParticipantTestValue));
            sourceTopology.Track(key, entity, 1);
            var targetTopology = CreateTopology(target);
            var targetParticipant = CreateParticipant(targetTopology);
            var initial = sourceParticipant.CaptureDirty();
            targetParticipant.ApplyDirty(initial.Payload);
            sourceTopology.CommitDirty(initial.ChangeRevision);
            source.EntityManager.SetComponentData(entity, new CheckpointParticipantTestValue { Value = 88 });
            sourceTopology.MarkDirty(key);
            var changed = sourceParticipant.CaptureDirty();
            targetParticipant.ApplyDirty(changed.Payload);
            Assert.That(targetTopology.TryGet(key, out var projection), Is.True);
            Assert.That(target.EntityManager.GetComponentData<CheckpointParticipantTestValue>(projection.Entity).Value, Is.EqualTo(88));
            sourceTopology.CommitDirty(changed.ChangeRevision);
            sourceTopology.Remove(key);
            targetParticipant.ApplyDirty(sourceParticipant.CaptureDirty().Payload);
            Assert.That(targetTopology.Count, Is.Zero);
            Assert.That(target.EntityManager.Exists(projection.Entity), Is.False);
        }

        [Test]
        public void CommandBus_UnsupportedReplayCommandIsRejectedBeforeMutation()
        {
            var registry = new RuntimeReplayCommandRegistry();
            registry.Seal();
            var bus = new RuntimeCommandsBus(RuntimeCommandsBusMode.ExternalTickBarrier, registry);
            var logic = new RuntimeCommandJournalTestCommand { StoreId = "map" };
            var command = new GameRuntimeCommand();
            command.AddOrReplace(logic);
            bus.Enqueue(command);
            bus.Drain(0);
            Assert.That(logic.ExecutionCount, Is.Zero);
            Assert.That(bus.JournalSequence, Is.Zero);
        }

        private static RuntimeDotsTopologyRegistry CreateTopology(World world)
        {
            return new RuntimeDotsTopologyRegistry(world, _ => world.EntityManager.CreateEntity(typeof(CheckpointParticipantTestValue)), projection => world.EntityManager.DestroyEntity(projection.Entity));
        }

        private static RuntimeDotsCheckpointParticipant CreateParticipant(RuntimeDotsTopologyRegistry topology)
        {
            return new RuntimeDotsCheckpointParticipant(RuntimeDotsCheckpointParticipant.DEFAULT_SECTION_ID, SCHEMA, topology, (manager, entity, writer) => writer.WriteInt32(manager.GetComponentData<CheckpointParticipantTestValue>(entity).Value), reader => reader.ReadInt32(), (manager, entity, reader) =>
            {
                if (!manager.HasComponent<CheckpointParticipantTestValue>(entity))
                    throw new FormatException("The restored projection has the wrong signature.");
                reader.ReadInt32();
            }, (manager, entity, reader) => manager.SetComponentData(entity, new CheckpointParticipantTestValue { Value = reader.ReadInt32() }));
        }
    }
}
