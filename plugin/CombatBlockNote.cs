using HarmonyLib;

namespace HsPuzzleBridge
{
    /// <summary>
    /// Recorder: note when the client starts showing each top-level block of a Battlegrounds combat.
    ///
    /// The server sends a whole fight in one packet; the client then animates it block by block for 10-30 s. A
    /// replay splits the fight into its visible blocks (hsserver/combatblocks.py) and puts each on the timeline;
    /// these notes give the moment the original client began each one, so the ticks sit where the animation is.
    /// Written as {"kind":"note","text":"block TYPE SOURCE TARGET"} (HistoryBlock.Type and entity ids, as the
    /// PowerStart had them), only in real games and only while a fight is on (BgPhase.InCombat, executed tags). Every
    /// top-level block is noted (also the engine's); the server matches them to its blocks by type and source.
    /// Top-level as OpenBlocks has it: once the server leaves a block open, usually within the first fights, every
    /// later block has a parent.
    /// In a replay the same block starts end a paused walk through a combat (ReplaySpeed.OnCombatBlockStart).
    /// </summary>
    [HarmonyPatch(typeof(PowerProcessor), "StartCurrentTaskList")]
    internal static class CombatBlockNote
    {
        public const string Text = "block";

        private static void Prefix(PowerProcessor __instance)
        {
            try
            {
                var network = global::Network.Get();
                if (network == null || !network.IsConnectedToGameServer()) return;
                var list = __instance.GetCurrentTaskList();
                if (list == null || !list.IsStartOfBlock() || !OpenBlocks.IsTopLevel(list) || list.IsSubSpellTaskList()) return;
                if (!BgPhase.InCombat()) return;
                var start = list.GetBlockStart();
                if (start == null) return;
                if (LocalServer.Active)
                {
                    ReplaySpeed.OnCombatBlockStart(start); // a replay: walking a combat while paused
                    return;
                }
                int source = start.Entities != null && start.Entities.Count > 0 ? start.Entities[0] : 0;
                PacketRecorder.Note($"{Text} {(int)start.BlockType} {source} {start.Target}");
            }
            catch (System.Exception e) { Plugin.Log.LogWarning("Combat block note: " + e.Message); }
        }
    }
}
