using System;
using System.Collections.Generic;
using DingoGameObjectsCMS.RuntimeObjects;
using DingoGameObjectsCMS.RuntimeObjects.Commands;
using DingoGameObjectsCMS.RuntimeObjects.Objects;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;
using Unity.Collections;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Scripting;
using UnityEngine.Scripting.APIUpdating;

// Full names stay stable for the existing generated schema and Editor correctness fixtures.
namespace DingoGameObjectsCMS.Tests.Editor
{
    [Serializable, Preserve]
    public struct RuntimeInputConsumptionTestMotion
    {
        public int Axes;
        public int Look;
        [NonSerialized] public int Local;
    }

    public enum RuntimeInputConsumptionTestTransitionKind : byte { Press, Release, Cancel }

    [Serializable, Preserve]
    public readonly struct RuntimeInputConsumptionTestTransition
    {
        public readonly RuntimeInputConsumptionTestTransitionKind Kind;
        public readonly int Aim;
        public readonly ulong OriginalTick;
        public RuntimeInputConsumptionTestTransition(RuntimeInputConsumptionTestTransitionKind kind, int aim, ulong originalTick) { Kind = kind; Aim = aim; OriginalTick = originalTick; }
    }

    [Serializable, Preserve]
    [MovedFrom(true, sourceAssembly: "Assembly-CSharp")]
    public class RuntimeInputConsumptionTestCommand : GameRuntimeComponent, ICommandLogic
    {
        public int Actor;
        public RuntimeInputConsumptionTestMotion Motion;
        public List<RuntimeInputConsumptionTestTransition> Transitions;
        [NonSerialized] public Action Executor;
        public int Computed => Actor;
        public void Execute(GameRuntimeCommand command) => Executor?.Invoke();
    }

    [Serializable, Preserve]
    [MovedFrom(true, sourceAssembly: "Assembly-CSharp")]
    public class RuntimeInputConsumptionAtomTestCommand : GameRuntimeComponent, ICommandLogic
    {
        public Vector2Int Cell;
        public int2 Grid;
        public Hash128 Hash;
        public float2 Motion;
        public RuntimeInstance Target;
        public void Execute(GameRuntimeCommand command) { }
    }

    public class RuntimeCommandSchemaTestContext : RuntimePatchCodecContext
    {
        public int Writes, Reads;

        public override void WriteRuntimeInstance(CanonicalPatchBinaryWriter writer, in RuntimeInstance value)
        {
            Writes++;
            writer.WriteString(value.StoreId.ToString());
            writer.WriteInt64(value.Id);
            writer.WriteUInt32(value.Epoch);
        }

        public override RuntimeInstance ReadRuntimeInstance(CanonicalPatchBinaryReader reader)
        {
            Reads++;
            return new RuntimeInstance { StoreId = new FixedString32Bytes(reader.ReadString()), Id = reader.ReadInt64(), Epoch = reader.ReadUInt32() };
        }

        public override bool RuntimeInstancesEqual(in RuntimeInstance first, in RuntimeInstance second) => first.Equals(second);
    }

}
