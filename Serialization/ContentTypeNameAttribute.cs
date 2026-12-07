using System;

namespace DingoGameObjectsCMS.Serialization
{
    [AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = false)]
    public class ContentTypeNameAttribute : Attribute
    {
        public string Name { get; }
        public string[] FormerNames { get; set; } = Array.Empty<string>();

        public ContentTypeNameAttribute(string name)
        {
            Name = name;
        }
    }
}
