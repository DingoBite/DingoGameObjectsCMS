using System;
using System.Collections.Generic;

namespace DingoGameObjectsCMS.RuntimeObjects.Materialization
{
    [AttributeUsage(AttributeTargets.Class, Inherited = false)]
    public class RuntimeAssetTransferAttribute : Attribute
    {
        public Type RuntimeComponent { get; }

        public RuntimeAssetTransferAttribute(Type runtimeComponent)
        {
            RuntimeComponent = runtimeComponent;
        }
    }

    public enum RuntimeAssetTransferMode { Value, CopyList }

    [AttributeUsage(AttributeTargets.Field, Inherited = false)]
    public class RuntimeAssetTransferFieldAttribute : Attribute
    {
        public string RuntimeField { get; }
        public RuntimeAssetTransferMode Mode { get; }

        public RuntimeAssetTransferFieldAttribute(string runtimeField = null, RuntimeAssetTransferMode mode = RuntimeAssetTransferMode.Value)
        {
            RuntimeField = runtimeField;
            Mode = mode;
        }
    }

    public static class RuntimeAssetTransferValues
    {
        public static List<T> CopyList<T>(List<T> source) => source == null ? null : new List<T>(source);
    }
}
