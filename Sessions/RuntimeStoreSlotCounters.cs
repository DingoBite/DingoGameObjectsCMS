using System;
using System.Collections.Generic;
using DingoGameObjectsCMS.Stores;
using Unity.Collections;

namespace DingoGameObjectsCMS.Sessions
{
    internal static class RuntimeStoreSlotCounters
    {
        // static: 3 — serialize process-wide slot reservations.
        private static readonly object GATE = new();
        // static: 3 — keep locally allocated versions across context lifetimes.
        private static readonly Dictionary<(FixedString32Bytes StoreId, StoreRealm Realm), (uint Epoch, uint Generation)> SLOTS = new();

        internal static void Reserve(FixedString32Bytes storeId, StoreRealm realm, out uint epoch, out uint generation)
        {
            lock (GATE)
            {
                var key = (storeId, realm);
                SLOTS.TryGetValue(key, out var previous);
                var next = (
                    Epoch: Next(previous.Epoch, storeId, realm, "epoch"),
                    Generation: Next(previous.Generation, storeId, realm, "generation"));
                SLOTS[key] = next;
                epoch = next.Epoch;
                generation = next.Generation;
            }
        }

        internal static uint ReserveEpoch(FixedString32Bytes storeId, StoreRealm realm)
        {
            lock (GATE)
            {
                var key = (storeId, realm);
                SLOTS.TryGetValue(key, out var previous);
                var epoch = Next(previous.Epoch, storeId, realm, "epoch");
                SLOTS[key] = (epoch, previous.Generation);
                return epoch;
            }
        }

        private static uint Next(uint value, FixedString32Bytes storeId, StoreRealm realm, string counter)
        {
            try
            {
                return checked(value + 1u);
            }
            catch (OverflowException exception)
            {
                throw new InvalidOperationException($"RuntimeStore '{storeId}' in realm {realm} exhausted its {counter} range.", exception);
            }
        }
    }
}
