using System;
using DingoGameObjectsCMS.RuntimeObjects.Objects;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;

namespace DingoGameObjectsCMS.RuntimeObjects.StateSchema
{
    public abstract class RuntimeStateComponentCodec
    {
        public string SchemaKey { get; }
        public RuntimeStateAddress Address { get; }
        public string LayoutFingerprint { get; }

        protected RuntimeStateComponentCodec(string schemaKey, RuntimeStateAddress address, string layoutFingerprint)
        {
            SchemaKey = schemaKey;
            Address = address;
            LayoutFingerprint = layoutFingerprint;
        }

        public abstract bool IsPresent(GameRuntimeObject target);
        public abstract byte[] Capture(GameRuntimeObject target, RuntimeStateReferences references);
        public abstract void EnsurePresent(GameRuntimeObject target);
        public abstract void Restore(GameRuntimeObject target, byte[] payload, RuntimeStateReferences references);
        public abstract void Remove(GameRuntimeObject target);
        public abstract void Complete(GameRuntimeObject target);
    }

    public class RuntimeStateComponentCodec<T> : RuntimeStateComponentCodec where T : GameRuntimeComponent, new()
    {
        private readonly Action<CanonicalPatchBinaryWriter, T, RuntimeStateReferences> _write;
        private readonly Action<CanonicalPatchBinaryReader, T, RuntimeStateReferences> _read;
        private readonly Action<T> _complete;

        public RuntimeStateComponentCodec(string schemaKey, RuntimeStateAddress address, string layoutFingerprint, Action<CanonicalPatchBinaryWriter, T, RuntimeStateReferences> write, Action<CanonicalPatchBinaryReader, T, RuntimeStateReferences> read, Action<T> complete = null)
            : base(schemaKey, address, layoutFingerprint)
        {
            _write = write ?? throw new ArgumentNullException(nameof(write));
            _read = read ?? throw new ArgumentNullException(nameof(read));
            _complete = complete;
        }

        public override bool IsPresent(GameRuntimeObject target) => target.TakeRO<T>() != null;

        public override byte[] Capture(GameRuntimeObject target, RuntimeStateReferences references)
        {
            var value = target.TakeRO<T>() ?? throw new InvalidOperationException($"Object {target.GUID} is missing schema '{SchemaKey}'.");
            using var writer = new CanonicalPatchBinaryWriter();
            _write(writer, value, references);
            return writer.ToArray();
        }

        public override void EnsurePresent(GameRuntimeObject target)
        {
            if (!IsPresent(target))
                target.AddOrReplace(new T());
        }

        public override void Restore(GameRuntimeObject target, byte[] payload, RuntimeStateReferences references)
        {
            var value = target.TakeRW<T>();
            if (value == null)
            {
                value = new T();
                target.AddOrReplace(value);
            }

            var reader = new CanonicalPatchBinaryReader(payload);
            _read(reader, value, references);
            reader.RequireEnd();
        }

        public override void Remove(GameRuntimeObject target) => target.Remove<T>();

        public override void Complete(GameRuntimeObject target)
        {
            if (_complete != null)
                _complete(target.TakeRW<T>() ?? throw new InvalidOperationException($"Object {target.GUID} lost schema '{SchemaKey}' before restore completion."));
        }
    }
}
