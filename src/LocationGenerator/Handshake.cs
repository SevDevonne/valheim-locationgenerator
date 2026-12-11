using System;
using System.Collections.Generic;
using HarmonyLib;

namespace ValeriusLocationGenerator
{
    internal static class Handshake
    {
        private const string Rpc = "ValeriusLocationGenerator_Build";
        private const int Protocol = 3;
        private static readonly HashSet<ZRpc> Verified = new HashSet<ZRpc>();
        internal static void Initialize() => Generator.TerrainChanged += Broadcast;
        internal static void Dispose() => Generator.TerrainChanged -= Broadcast;

        private static void Broadcast()
        {
            if (ZNet.instance == null || !ZNet.instance.IsServer())
            {
                return;
            }

            foreach (ZNetPeer peer in ZNet.instance.GetPeers().ToArray())
            {
                if (!peer.IsReady() || !Verified.Contains(peer.m_rpc))
                {
                    continue;
                }

                SendPacket(peer.m_rpc, true);
            }
        }

        private static void SendPacket(ZRpc rpc, bool server)
        {
            try
            {
                var packet = new ZPackage();
                packet.Write(ModIdentity.Version);
                packet.Write(Protocol);
                if (server)
                {
                    Generator.WriteTerrain(packet);
                }

                rpc.Invoke(Rpc, packet);
            }
            catch (Exception ex) { LocationGeneratorPlugin.Log.LogError(string.Format("Could not send Location Generator connection data: {0}", ex.Message)); }
        }

        private static void Receive(ZRpc rpc, ZPackage packet)
        {
            Verified.Remove(rpc);
            try
            {
                if (packet.Size() > 2 * 1024 * 1024)
                {

                    throw new System.IO.InvalidDataException("Oversized version handshake");
                }

                string remote = packet.ReadString();
                if (!string.Equals(remote, ModIdentity.Version, StringComparison.Ordinal))
                {
                    LocationGeneratorPlugin.Log.LogWarning(string.Format("Cannot connect: Location Generator versions do not match (local {0}, remote {1}).", ModIdentity.Version, remote.Length <= 64 ? remote : "invalid version"));
                    return;
                }
                if (packet.ReadInt() != Protocol)
                {
                    throw new System.IO.InvalidDataException("Incompatible location terrain protocol");
                }
                if (!ZNet.instance.IsServer())
                {
                    Generator.ReadTerrain(packet);
                }

                if (packet.GetPos() != packet.Size())
                {

                    throw new System.IO.InvalidDataException("Unexpected version handshake data");
                }

                Verified.Add(rpc);
            }
            catch (Exception ex) { LocationGeneratorPlugin.Log.LogWarning(string.Format("Could not verify Location Generator connection: {0}", ex.Message)); }
        }

        [HarmonyPatch(typeof(ZNet), "OnNewConnection")]
        private static class Register
        {
            [HarmonyPrefix]
            private static void Prefix(ZNetPeer peer)
            {
                Verified.Remove(peer.m_rpc);
                peer.m_rpc.Register<ZPackage>(Rpc, Receive);
            }
        }

        [HarmonyPatch(typeof(ZNet), "SendPeerInfo")]
        private static class Send
        {
            [HarmonyPrefix]
            private static void Prefix(ZNet __instance, ZRpc rpc)
            {
                SendPacket(rpc, __instance.IsServer());
            }
        }

        [HarmonyPatch(typeof(ZNet), "RPC_PeerInfo")]
        private static class Check
        {
            [HarmonyPriority(Priority.First)]
            private static bool Prefix(ZNet __instance, ZRpc rpc)
            {
                if (Verified.Contains(rpc))
                {

                    return true;
                }

                LocationGeneratorPlugin.Log.LogWarning("Cannot connect: install matching Location Generator versions on the server and client.");
                if (__instance.IsServer())
                {
                    rpc.Invoke("Error", (int)ZNet.ConnectionStatus.ErrorVersion);
                }
                else
                {

                    ZNet.SetExternalError(ZNet.ConnectionStatus.ErrorVersion);
                }

                return false;
            }
        }

        [HarmonyPatch(typeof(ZNet), nameof(ZNet.Disconnect))]
        private static class Disconnect
        {
            [HarmonyPrefix]
            private static void Prefix(ZNetPeer peer) => Verified.Remove(peer.m_rpc);
        }

        [HarmonyPatch(typeof(ZNet), "OnDestroy")]
        private static class Reset
        {
            [HarmonyPrefix]
            private static void Prefix() => Verified.Clear();
        }
    }
}
