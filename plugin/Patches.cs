using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;

namespace HsPuzzleBridge
{
    /// <summary>
    /// Applies the plugin's Harmony patches. Harmony's own PatchAll stops at the first class whose game method is gone
    /// (a game update renamed it), so games weren't recorded either when a replay's patch no longer fitted, and the error
    /// went to Unity's log, not BepInEx's. The recorder's patches come first here and need no other. The replays'
    /// patches are all on or all off: a replay without its find-game patch would queue for a real game, and a Replays
    /// button without the recorder would open a page that gets no games.
    ///
    /// The private members the replays' code reaches for (fields, methods) are looked up by static fields, which C# fills
    /// at a class's first use: by then the patches were on, and a renamed member threw inside the player's real
    /// matches (the turn timer, the power history, every spell). So every class of the plugin is initialised here, before
    /// the first replay patch. Look private members up in static readonly fields only, and they are covered.
    /// </summary>
    internal static class Patches
    {
        /// <summary>The replays' patches are on. Without them Plugin runs none of the replays' code.</summary>
        public static bool ReplaysWork { get; private set; }

        public static void Apply(string id)
        {
            var harmony = new Harmony(id);
            var recorder = new[] { typeof(RecordConnect), typeof(RecordIncoming), typeof(RecordOutgoing) };
            string failure = FirstFailure(recorder, type => harmony.CreateClassProcessor(type).Patch());
            if (failure != null)
            {
                Plugin.Log.LogError("Games aren't recorded: the game has changed, the plugin needs an update. " + failure);
                return;
            }
            // An id of their own: a failure takes them all off and leaves the recorder's alone.
            var replays = new Harmony(id + ".replays");
            var types = AccessTools.GetTypesFromAssembly(typeof(Patches).Assembly);
            failure = FirstFailure(types, FindMembers)
                      ?? FirstFailure(types.Except(recorder), type => replays.CreateClassProcessor(type).Patch());
            ReplaysWork = failure == null;
            if (ReplaysWork) return;
            replays.UnpatchSelf();
            Plugin.Log.LogError("Games are recorded, but replays can't be watched: the game has changed, the plugin needs an update. " + failure);
        }

        private static string FirstFailure(IEnumerable<Type> types, Action<Type> step)
        {
            foreach (var type in types)
                try { step(type); }
                catch (Exception e) { return $"{type.Name}: {e}"; }
            return null;
        }

        /// <summary>Fills the class's static fields; throws when one of them looks up a member the game no longer has
        /// (a field's lookup throws by itself, a method's only gives null).</summary>
        private static void FindMembers(Type type)
        {
            if (type.ContainsGenericParameters) return;
            RuntimeHelpers.RunClassConstructor(type.TypeHandle);
            foreach (var field in type.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                if (field.IsInitOnly && typeof(MemberInfo).IsAssignableFrom(field.FieldType) && field.GetValue(null) == null)
                    throw new MissingMemberException($"the member {field.Name} stands for was not found");
        }
    }
}
