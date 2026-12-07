using System;
using DingoGameObjectsCMS.RuntimeObjects.Objects;
using UnityEngine;
using UnityEngine.Scripting;
using UnityEngine.Scripting.APIUpdating;

namespace DingoGameObjectsCMS.Examples.Profiles.Components
{
    [Serializable, Preserve]
    [MovedFrom(true, sourceAssembly: "Assembly-CSharp")]
    public class ProfilesState_GRC : GameRuntimeComponent<ProfilesState_GRC>
    {
        public Hash128 ActiveProfileId;
    }
}
