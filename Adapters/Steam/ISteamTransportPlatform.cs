using System;
using System.Collections.Generic;

namespace DingoGameObjectsCMS.Transport.Steam
{
    /// <summary>A Steam user and the native, owner-thread sockets behind that user.</summary>
    public interface ISteamTransportPlatform
    {
        ulong LocalIdentity { get; }
        uint CreatePollGroup();
        void DestroyPollGroup(uint group);
        uint Listen(ushort port, bool relayOnly, Action<uint, uint> onConnecting);
        void CloseListener(uint listener);
        uint Connect(ulong identity, ushort port, bool relayOnly);
        bool Accept(uint connection);
        bool Assign(uint connection, uint group, ulong generation);
        bool TryGetConnection(uint connection, out SteamTransportNativeConnection state);
        bool TryGetRouteStatus(uint connection, out string status);
        void Close(uint connection);
        RuntimeTransportSendResult Send(uint connection, RuntimeTransportDelivery delivery, ArraySegment<byte> payload);
        void Receive(uint group, List<SteamTransportNativeMessage> messages, int maxReliable, int maxUnreliable);
    }

    public enum SteamTransportNativeState
    {
        Connecting,
        Connected,
        Closed
    }

    public readonly struct SteamTransportNativeConnection
    {
        public readonly uint Listener;
        public readonly ulong Identity;
        public readonly ulong Generation;
        public readonly SteamTransportNativeState State;
        public readonly string CloseReason;

        public SteamTransportNativeConnection(uint listener, ulong identity, ulong generation, SteamTransportNativeState state, string closeReason = null)
        {
            Listener = listener;
            Identity = identity;
            Generation = generation;
            State = state;
            CloseReason = closeReason;
        }
    }

    public readonly struct SteamTransportNativeMessage
    {
        public readonly uint Connection;
        public readonly ulong Generation;
        public readonly RuntimeTransportDelivery Delivery;
        public readonly int ReceivedBytes;
        public readonly ArraySegment<byte> Payload;

        public SteamTransportNativeMessage(uint connection, ulong generation, RuntimeTransportDelivery delivery, int receivedBytes, ArraySegment<byte> payload)
        {
            Connection = connection;
            Generation = generation;
            Delivery = delivery;
            ReceivedBytes = receivedBytes;
            Payload = payload;
        }
    }
}
