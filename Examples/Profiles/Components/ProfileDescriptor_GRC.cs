using System;
using DingoGameObjectsCMS.RuntimeObjects.Objects;
using UnityEngine.Scripting;
using UnityEngine.Scripting.APIUpdating;

namespace DingoGameObjectsCMS.Examples.Profiles.Components
{
    [Serializable, Preserve]
    [MovedFrom(true, sourceAssembly: "Assembly-CSharp")]
    public class ProfileDescriptor_GRC : GameRuntimeComponent<ProfileDescriptor_GRC>
    {
        public string Name;
        public DateTime CreationDateTime = DateTime.Now;
    }
}
