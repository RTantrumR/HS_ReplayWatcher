using System;
using Blizzard.GameService.SDK.Client.Integration;
using Blizzard.T5.Network;
using HarmonyLib;
using Networking;

namespace HsPuzzleBridge
{
    // Incoming game-server packets: raw type + body, before decoding. Runs on the socket thread.
    // Only the game RpcController feeds this method (QueueDispatcher ctor), so util/BGS traffic never shows up.
    [HarmonyPatch(typeof(QueueDispatcher), "OnPacketReceived", new[] { typeof(IPacket), typeof(Action) })]
    internal static class RecordIncoming
    {
        private static void Prefix(IPacket packet)
        {
            try
            {
                if (packet == null) return;
                byte[] body = packet.body;
                PacketRecorder.Packet("S2C", packet.packetType, body, 0, body?.Length ?? 0);
            }
            catch (Exception e) { Plugin.Log.LogError("RecordIncoming: " + e); }
        }
    }

    // Outgoing game-server packets. EncodePacket's only caller is SendGamePacket; the result is
    // [int32 type][int32 size][body], so the body starts at offset 8. Without a connection the client drops the packet
    // (RpcController.SendData): it isn't part of the game.
    [HarmonyPatch(typeof(QueueDispatcher), nameof(QueueDispatcher.EncodePacket))]
    internal static class RecordOutgoing
    {
        private static void Postfix(QueueDispatcher __instance, int packetType, byte[] __result)
        {
            try
            {
                if (__result == null || __result.Length < 8 || !__instance.IsConnectedToGameServer()) return;
                PacketRecorder.Packet("C2S", packetType, __result, 8, __result.Length - 8);
            }
            catch (Exception e) { Plugin.Log.LogError("RecordOutgoing: " + e); }
        }
    }

    // Start a new recording per game connection, with everything we know about how the client got here.
    [HarmonyPatch(typeof(global::Network), nameof(global::Network.GotoGameServer))]
    internal static class RecordConnect
    {
        private static void Prefix(GameServerInfo info, bool reconnecting)
        {
            try
            {
                if (info == null) return;
                var mgr = GameMgr.Get();
                string game = $"\"address\":{Json.Str(info.Address)},\"port\":{info.Port},\"gameHandle\":{info.GameHandle},";
                string meta =
                    $"\"clientHandle\":{info.ClientHandle}," +
                    $"\"auroraPassword\":{Json.Str(info.AuroraPassword)},\"version\":{Json.Str(info.Version)}," +
                    $"\"mission\":{info.Mission},\"brawlLibraryItemId\":{info.BrawlLibraryItemId}," +
                    $"\"spectatorPassword\":{Json.Str(info.SpectatorPassword)},\"spectatorMode\":{(info.SpectatorMode ? "true" : "false")}," +
                    $"\"reconnecting\":{(reconnecting ? "true" : "false")}," +
                    $"\"nextGameType\":{Json.Str(mgr?.GetNextGameType().ToString())}," +
                    $"\"nextFormatType\":{Json.Str(mgr?.GetNextFormatType().ToString())}," +
                    $"\"nextMissionId\":{(mgr != null ? mgr.GetNextMissionId() : 0)}," +
                    $"\"nextSpectator\":{(mgr != null && mgr.IsNextSpectator() ? "true" : "false")}," +
                    $"\"nextReconnect\":{(mgr != null && mgr.IsNextReconnect() ? "true" : "false")}," +
                    $"\"clientVersion\":{Json.Str(global::Network.ProductVersion())}";
                // The local replay server's games (LocalServer's join) are replays being watched.
                bool local = info.AuroraPassword == "local" || info.Address == Plugin.LocalServerHost.Value;
                // Every spectator join (GameMgr.SpectateGame, Network.SpectateSecondPlayer) sets SpectatorMode.
                PacketRecorder.StartSession(game, meta, info.GameHandle, local, info.SpectatorMode,
                                            OtherMode(mgr?.GetNextGameType().ToString()));
            }
            catch (Exception e) { Plugin.Log.LogError("RecordConnect: " + e); }
        }

        /// <summary>The game type if it is a mode other than Battlegrounds (the scan's test, hsserver.catalog.is_battlegrounds),
        /// else null. The client sets it before every connection it makes (GameMgr: queue, party, friendly lobby, both kinds of
        /// reconnect, a game handed over at login), the last two from what the server says. A missing type, an unknown one
        /// or a number this client has no name for counts as Battlegrounds: no game of the player's is lost over it.</summary>
        private static string OtherMode(string gameType) =>
            gameType == null || !gameType.StartsWith("GT_") || gameType == "GT_UNKNOWN" || gameType.StartsWith("GT_BATTLEGROUNDS")
                ? null : gameType;
    }
}
