using HarmonyLib;

namespace HsPuzzleBridge
{
    /// <summary>
    /// Local replay: the effect on the next opponent's leaderboard tile when they are the odd player out
    /// (BACON_ODD_PLAYER_OUT) starts again after a jump.
    ///
    /// UpdateOddPlayerOutFx adds the hero's card to the effect's targets each time the effect starts and never takes
    /// one off; the effect reads the first. In a live game that is the same card every time. A jump destroys every
    /// card, and the tile with its effect stays: the next start against that opponent finds the destroyed card first
    /// and throws (SpellGetLeaderboardActorAction). At a turn's start that is inside a power task, whose list then
    /// never ends, and the client plays nothing more. The destroyed cards are taken off first (the client clears the
    /// targets of BACON_DIABLO_PLAYER, on the same tile, before each start).
    /// </summary>
    [HarmonyPatch(typeof(PlayerLeaderboardTeam), nameof(PlayerLeaderboardTeam.UpdateOddPlayerOutFx))]
    internal static class OddPlayerFix
    {
        private static void Prefix(PlayerLeaderboardTeam __instance)
        {
            if (!ReplaySpeed.InLocalGame) return;
            foreach (var tile in __instance.Members)
            {
                if (tile == null || tile.m_tileActor == null) continue;
                DropDestroyed(tile.m_tileActor.GetSpellIfLoaded(SpellType.BACON_ODD_PLAYER));
                DropDestroyed(tile.m_tileActor.GetSpellIfLoaded(SpellType.BACON_ODD_PLAYER_TEAMMATE));
            }
        }

        private static void DropDestroyed(Spell effect)
        {
            // Unity's == treats a destroyed card as null too.
            if (effect != null) effect.GetTargets().RemoveAll(card => card == null);
        }
    }
}
