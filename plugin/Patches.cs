using System;
using System.Linq;
using HarmonyLib;

namespace HsPuzzleBridge
{
    /// <summary>
    /// Applies the plugin's Harmony patches. Harmony's own PatchAll stops at the first class whose game method is gone
    /// (a game update renamed it), so games weren't recorded either when a replay's patch no longer fitted, and the error
    /// went to Unity's log, not BepInEx's. The recorder's patches come first here and need no other. Nothing is patched
    /// after a failure, as before: a replay without its find-game patch would queue for a real game, and a Replays
    /// button without the recorder would open a page that gets no games.
    /// </summary>
    internal static class Patches
    {
        public static void Apply(string id)
        {
            var harmony = new Harmony(id);
            var recorder = new[] { typeof(RecordConnect), typeof(RecordIncoming), typeof(RecordOutgoing) };
            if (!recorder.All(type => Apply(harmony, type)))
                Plugin.Log.LogError("Games aren't recorded: the game has changed, the plugin needs an update");
            else if (!AccessTools.GetTypesFromAssembly(typeof(Patches).Assembly).Except(recorder).All(type => Apply(harmony, type)))
                Plugin.Log.LogError("Games are recorded, but replays can't be watched: the game has changed, the plugin needs an update");
        }

        private static bool Apply(Harmony harmony, Type type)
        {
            try
            {
                harmony.CreateClassProcessor(type).Patch();
                return true;
            }
            catch (Exception e)
            {
                Plugin.Log.LogError($"Patch {type.Name} failed: {e}");
                return false;
            }
        }
    }
}
