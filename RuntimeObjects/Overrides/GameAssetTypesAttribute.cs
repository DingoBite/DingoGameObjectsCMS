using System;

namespace DingoGameObjectsCMS.RuntimeObjects.Overrides
{
    [AttributeUsage(AttributeTargets.Field)]
    public class GameAssetTypesAttribute : Attribute
    {
        public readonly string[] Types;

        public GameAssetTypesAttribute(params string[] types) => Types = types ?? Array.Empty<string>();
    }
}
