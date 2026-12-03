namespace HsPuzzleBridge
{
    /// <summary>
    /// Whether a Battlegrounds fight is on, from the executed tags on the game entity. BACON_IN_COMBAT_PHASE alone
    /// is not enough: the Timewarped Tavern opens right after a fight, at the shop turn, and the server keeps that
    /// tag at 1 until the Timewarped shop is over. The fight has ended when BACON_ALT_TAVERN_IN_PROGRESS goes to 1,
    /// and stays ended for that turn: the shop closing clears BACON_ALT_TAVERN_IN_PROGRESS a moment before
    /// BACON_IN_COMBAT_PHASE (seen in every visit), which must not read as a fight. Fights are on even turns, the
    /// Timewarped Tavern on odd ones, so the remembered turn never hides a real fight.
    /// The replay server and the Power.log reader draw the same line (hsserver/gamestate.py in_combat, powerlog.py).
    /// </summary>
    internal static class BgPhase
    {
        private static int _timewarpTurn = -1;

        public static bool InCombat(Entity gameEntity)
        {
            if (gameEntity == null || gameEntity.GetTag(GAME_TAG.BACON_IN_COMBAT_PHASE) != 1) return false;
            int turn = gameEntity.GetTag(GAME_TAG.TURN);
            if (gameEntity.GetTag(GAME_TAG.BACON_ALT_TAVERN_IN_PROGRESS) != 0)
            {
                _timewarpTurn = turn;
                return false;
            }
            return turn != _timewarpTurn;
        }

        public static bool InCombat() => InCombat(GameState.Get()?.GetGameEntity());
    }
}
