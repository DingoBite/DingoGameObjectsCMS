using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Steamworks;

namespace DingoGameObjectsCMS.Transport.Steam
{
    public class SteamworksTransportPlatform : ISteamTransportPlatform
    {
        private const int RECEIVE_BATCH_SIZE = 64;
        private const int INITIAL_TIMEOUT_MS = 15000;
        private const int CONNECTED_TIMEOUT_MS = 10000;
        private const int CLOSE_REASON = 1000;
        private readonly IntPtr[] _messages = new IntPtr[RECEIVE_BATCH_SIZE];
        private Callback<SteamNetConnectionStatusChangedCallback_t> _incomingCallback;

        public ulong LocalIdentity => (ulong)SteamUser.GetSteamID();

        public uint CreatePollGroup()
        {
            SteamNetworkingUtils.InitRelayNetworkAccess();
            return (uint)SteamNetworkingSockets.CreatePollGroup();
        }

        public void DestroyPollGroup(uint group)
        {
            SteamNetworkingSockets.DestroyPollGroup(new HSteamNetPollGroup(group));
        }

        public uint Listen(ushort port, bool relayOnly, Action<uint, uint> onConnecting)
        {
            var options = CreateOptions(relayOnly);
            var listener = SteamNetworkingSockets.CreateListenSocketP2P(port, options.Length, options);
            if (listener == HSteamListenSocket.Invalid)
                return 0;

            try
            {
                _incomingCallback = Callback<SteamNetConnectionStatusChangedCallback_t>.Create(callback =>
                {
                    if (callback.m_info.m_hListenSocket == listener && callback.m_info.m_eState == ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_Connecting)
                        onConnecting((uint)listener, (uint)callback.m_hConn);
                });
                return (uint)listener;
            }
            catch
            {
                SteamNetworkingSockets.CloseListenSocket(listener);
                throw;
            }
        }

        public void CloseListener(uint listener)
        {
            _incomingCallback?.Dispose();
            _incomingCallback = null;
            SteamNetworkingSockets.CloseListenSocket(new HSteamListenSocket(listener));
        }

        public uint Connect(ulong identity, ushort port, bool relayOnly)
        {
            var remote = new SteamNetworkingIdentity();
            remote.SetSteamID64(identity);
            var options = CreateOptions(relayOnly);
            return (uint)SteamNetworkingSockets.ConnectP2P(ref remote, port, options.Length, options);
        }

        public bool Accept(uint connection)
        {
            return SteamNetworkingSockets.AcceptConnection(new HSteamNetConnection(connection)) == EResult.k_EResultOK;
        }

        public bool Assign(uint connection, uint group, ulong generation)
        {
            var native = new HSteamNetConnection(connection);
            return SteamNetworkingSockets.SetConnectionUserData(native, unchecked((long)generation)) && SteamNetworkingSockets.SetConnectionPollGroup(native, new HSteamNetPollGroup(group));
        }

        public bool TryGetConnection(uint connection, out SteamTransportNativeConnection state)
        {
            state = default;
            if (!SteamNetworkingSockets.GetConnectionInfo(new HSteamNetConnection(connection), out var info))
                return false;

            var nativeState = info.m_eState switch
            {
                ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_Connecting => SteamTransportNativeState.Connecting,
                ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_FindingRoute => SteamTransportNativeState.Connecting,
                ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_Connected => SteamTransportNativeState.Connected,
                _ => SteamTransportNativeState.Closed
            };
            var closeReason = nativeState == SteamTransportNativeState.Closed ? $"{info.m_eState}, reason {info.m_eEndReason}: {info.m_szEndDebug}" : null;
            state = new SteamTransportNativeConnection((uint)info.m_hListenSocket, info.m_identityRemote.GetSteamID64(), unchecked((ulong)info.m_nUserData), nativeState, closeReason);
            return true;
        }

        public bool TryGetRouteStatus(uint connection, out string status)
        {
            var native = new HSteamNetConnection(connection);
            const int CAPACITY = 8192;
            var result = SteamNetworkingSockets.GetDetailedConnectionStatus(native, out var details, CAPACITY);
            if (result > CAPACITY)
                result = SteamNetworkingSockets.GetDetailedConnectionStatus(native, out details, result);
            status = null;
            if (result != 0)
                return false;

            var relay = SteamNetworkingUtils.GetRelayNetworkStatus(out _);
            status = $"Relay availability={relay}\n{details}";
            return true;
        }

        public void Close(uint connection)
        {
            SteamNetworkingSockets.CloseConnection(new HSteamNetConnection(connection), CLOSE_REASON, "CMS transport closed", false);
        }

        public unsafe RuntimeTransportSendResult Send(uint connection, RuntimeTransportDelivery delivery, ArraySegment<byte> payload)
        {
            var flags = delivery == RuntimeTransportDelivery.ReliableOrdered ? Constants.k_nSteamNetworkingSend_ReliableNoNagle : Constants.k_nSteamNetworkingSend_UnreliableNoDelay;
            EResult status;
            fixed (byte* bytes = payload.Array)
            {
                status = SteamNetworkingSockets.SendMessageToConnection(new HSteamNetConnection(connection), (IntPtr)(bytes + payload.Offset), (uint)payload.Count, flags, out _);
            }

            return status switch
            {
                EResult.k_EResultOK => RuntimeTransportSendResult.Accepted,
                EResult.k_EResultLimitExceeded => RuntimeTransportSendResult.Backpressure,
                EResult.k_EResultIgnored => RuntimeTransportSendResult.Backpressure,
                _ => RuntimeTransportSendResult.Closed
            };
        }

        public void Receive(uint group, List<SteamTransportNativeMessage> messages, int maxReliable, int maxUnreliable)
        {
            var count = SteamNetworkingSockets.ReceiveMessagesOnPollGroup(new HSteamNetPollGroup(group), _messages, _messages.Length);
            try
            {
                for (var index = 0; index < count; index++)
                {
                    var message = SteamNetworkingMessage_t.FromIntPtr(_messages[index]);
                    var delivery = (message.m_nFlags & Constants.k_nSteamNetworkingSend_Reliable) != 0 ? RuntimeTransportDelivery.ReliableOrdered : RuntimeTransportDelivery.Unreliable;
                    var maximum = delivery == RuntimeTransportDelivery.ReliableOrdered ? maxReliable : maxUnreliable;
                    var payload = default(ArraySegment<byte>);
                    if (message.m_cbSize >= 0 && message.m_cbSize <= maximum)
                    {
                        var bytes = new byte[message.m_cbSize];
                        if (bytes.Length != 0)
                            Marshal.Copy(message.m_pData, bytes, 0, bytes.Length);
                        payload = new ArraySegment<byte>(bytes);
                    }

                    messages.Add(new SteamTransportNativeMessage((uint)message.m_conn, unchecked((ulong)message.m_nConnUserData), delivery, message.m_cbSize, payload));
                }
            }
            finally
            {
                for (var index = 0; index < count; index++)
                {
                    SteamNetworkingMessage_t.Release(_messages[index]);
                    _messages[index] = IntPtr.Zero;
                }
            }
        }

        private static SteamNetworkingConfigValue_t[] CreateOptions(bool relayOnly)
        {
            var options = new SteamNetworkingConfigValue_t[relayOnly ? 3 : 2];
            options[0] = Int32Option(ESteamNetworkingConfigValue.k_ESteamNetworkingConfig_TimeoutInitial, INITIAL_TIMEOUT_MS);
            options[1] = Int32Option(ESteamNetworkingConfigValue.k_ESteamNetworkingConfig_TimeoutConnected, CONNECTED_TIMEOUT_MS);
            if (relayOnly)
                options[2] = Int32Option(ESteamNetworkingConfigValue.k_ESteamNetworkingConfig_P2P_Transport_ICE_Enable, Constants.k_nSteamNetworkingConfig_P2P_Transport_ICE_Enable_Disable);
            return options;
        }

        private static SteamNetworkingConfigValue_t Int32Option(ESteamNetworkingConfigValue key, int value) => new()
        {
            m_eValue = key,
            m_eDataType = ESteamNetworkingConfigDataType.k_ESteamNetworkingConfig_Int32,
            m_val = new SteamNetworkingConfigValue_t.OptionValue { m_int32 = value }
        };
    }
}
