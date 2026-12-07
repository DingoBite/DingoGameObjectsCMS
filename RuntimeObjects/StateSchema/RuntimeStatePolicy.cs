using System;

namespace DingoGameObjectsCMS.RuntimeObjects.StateSchema
{
    // Published role IDs. Profiles may declare further byte-sized values without extending this enum.
    public enum RuntimeStateAddress
    {
        Player = 0,
        World = 1,
        OwnedItem = 2,
        StoreObject = 3,
    }

    public readonly struct RuntimeCheckpointRole
    {
        public readonly RuntimeStateAddress Address;
        public readonly int RestoreOrder;
        public readonly bool SinglePerStore;

        public RuntimeCheckpointRole(RuntimeStateAddress address, int restoreOrder = 0, bool singlePerStore = false)
        {
            if (!FitsWire(address))
                throw new ArgumentOutOfRangeException(nameof(address));

            Address = address;
            RestoreOrder = restoreOrder;
            SinglePerStore = singlePerStore;
        }

        public static bool FitsWire(RuntimeStateAddress address) => (uint)address <= byte.MaxValue;
    }

    public enum RuntimeStateStorage
    {
        Fact,
        Derived,
        Lifetime,
    }

    public enum RuntimeStateInitialization
    {
        Default,
        Definition,
        Owner,
    }

    public enum RuntimeStateReferenceScope
    {
        None,
        SameStore,
        SameOwner,
    }

    [AttributeUsage(AttributeTargets.Class, Inherited = false)]
    public class RuntimeStateComponentAttribute : Attribute
    {
        public string SchemaKey { get; }
        public Type WriteOwner { get; }
        public RuntimeStateAddress Address { get; }

        public RuntimeStateComponentAttribute(string schemaKey, Type writeOwner, RuntimeStateAddress address)
        {
            SchemaKey = schemaKey;
            WriteOwner = writeOwner;
            Address = address;
        }
    }

    [AttributeUsage(AttributeTargets.Field, Inherited = false)]
    public class RuntimeStateFieldAttribute : Attribute
    {
        public string Key { get; }
        public RuntimeStateStorage Storage { get; }
        public RuntimeStateInitialization Initialization { get; }
        public string Reason { get; set; }
        public string RestoreHandler { get; set; }
        public string[] Dependencies { get; set; }
        public Type ReferenceTarget { get; set; }
        public RuntimeStateReferenceScope ReferenceScope { get; set; }
        public bool AllowEmptyReference { get; set; }

        public RuntimeStateFieldAttribute(string key, RuntimeStateStorage storage, RuntimeStateInitialization initialization)
        {
            Key = key;
            Storage = storage;
            Initialization = initialization;
        }
    }
}
