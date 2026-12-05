using System;
using System.Runtime.InteropServices;
using Steamworks;

namespace SanthaiCoop
{
    /// <summary>
    /// Thin wrapper over ISteamNetworkingMessages (connectionless P2P through Steam relays: no port forwarding).
    /// </summary>
    internal static class SteamTransport
    {
        public const int Channel = 0;
        private const int MaxBatch = 64;
        private static readonly IntPtr[] Batch = new IntPtr[MaxBatch];

        // The game's Steamworks.NET build has the known bug where SteamNetworkingMessage_t.Release() passes
        // the release *function pointer* instead of the message, so we release messages ourselves.
        [DllImport("steam_api64", CallingConvention = CallingConvention.Cdecl)]
        private static extern void SteamAPI_SteamNetworkingMessage_t_Release(IntPtr message);

        public static bool Send(CSteamID to, byte[] data, int length, bool reliable)
        {
            var identity = new SteamNetworkingIdentity();
            identity.SetSteamID(to);
            int flags = (reliable ? Constants.k_nSteamNetworkingSend_ReliableNoNagle : Constants.k_nSteamNetworkingSend_Unreliable)
                        | Constants.k_nSteamNetworkingSend_AutoRestartBrokenSession;

            GCHandle pin = GCHandle.Alloc(data, GCHandleType.Pinned);
            try
            {
                EResult result = SteamNetworkingMessages.SendMessageToUser(ref identity, pin.AddrOfPinnedObject(), (uint)length, flags, Channel);
                if (result != EResult.k_EResultOK)
                {
                    Plugin.Log.LogWarning($"Send to {to} failed: {result}");
                    return false;
                }
                return true;
            }
            finally
            {
                pin.Free();
            }
        }

        /// <summary>Drains incoming messages and hands each one (sender, bytes) to <paramref name="onMessage"/>.</summary>
        public static void Poll(Action<CSteamID, byte[]> onMessage)
        {
            while (true)
            {
                int count = SteamNetworkingMessages.ReceiveMessagesOnChannel(Channel, Batch, MaxBatch);
                if (count <= 0) return;

                for (int i = 0; i < count; i++)
                {
                    IntPtr ptr = Batch[i];
                    try
                    {
                        var msg = Marshal.PtrToStructure<SteamNetworkingMessage_t>(ptr);
                        var bytes = new byte[msg.m_cbSize];
                        if (msg.m_cbSize > 0) Marshal.Copy(msg.m_pData, bytes, 0, msg.m_cbSize);
                        onMessage(msg.m_identityPeer.GetSteamID(), bytes);
                    }
                    catch (Exception e)
                    {
                        Plugin.Log.LogError($"Bad incoming message: {e}");
                    }
                    finally
                    {
                        SteamAPI_SteamNetworkingMessage_t_Release(ptr);
                        Batch[i] = IntPtr.Zero;
                    }
                }

                if (count < MaxBatch) return;
            }
        }

        public static void Accept(CSteamID who)
        {
            var identity = new SteamNetworkingIdentity();
            identity.SetSteamID(who);
            SteamNetworkingMessages.AcceptSessionWithUser(ref identity);
        }

        public static void Close(CSteamID who)
        {
            var identity = new SteamNetworkingIdentity();
            identity.SetSteamID(who);
            SteamNetworkingMessages.CloseSessionWithUser(ref identity);
        }
    }
}
