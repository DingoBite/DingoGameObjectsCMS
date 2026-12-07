using System;
using System.Threading;

namespace DingoGameObjectsCMS.Serialization
{
    public static class RuntimePayloadSerialization
    {
        private static IRuntimePayloadSerializer _serializer = CreateDefaultSerializer();

        public static IRuntimePayloadSerializer Current =>
            Volatile.Read(ref _serializer) ?? throw new InvalidOperationException(
                "Runtime payload serializer is not configured. Register one via RuntimePayloadSerialization.SetSerializer(...).");

        public static void SetSerializer(IRuntimePayloadSerializer serializer)
        {
            if (serializer == null)
                throw new ArgumentNullException(nameof(serializer));
            StartupConfigurationLease.UpdateConfiguration(() => Volatile.Write(ref _serializer, serializer));
        }

        public static void ResetToDefault()
        {
            StartupConfigurationLease.UpdateConfiguration(() => Volatile.Write(ref _serializer, CreateDefaultSerializer()));
        }

        private static IRuntimePayloadSerializer CreateDefaultSerializer()
        {
#if NEWTONSOFT_EXISTS
            return new JsonRuntimePayloadSerializer();
#else
            return null;
#endif
        }
    }
}
