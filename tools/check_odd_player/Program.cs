// Check that a replay goes on past a shop turn whose next opponent is the odd player out, after a jump.
//
// Runs the game's own leaderboard and spell code (PlayerLeaderboardTeam, Spell, SpellGetLeaderboardActorAction)
// with the plugin's patch on it, without Unity or a running game: only what Unity's engine answers is stood in for.
//
//     dotnet run --project tools/check_odd_player -- <the built com.tantrumua.replaywatcher.dll>
//
// The game elsewhere than E:\Games\Hearthstone: add -p:HearthstonePath=<folder>\ and set HEARTHSTONE to <folder>.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Serialization;
using HarmonyLib;
using HutongGames.PlayMaker;
using HutongGames.PlayMaker.Actions;
using Mono.Cecil;
using Mono.Cecil.Cil;
using UnityEngine;
using MethodBody = Mono.Cecil.Cil.MethodBody;

internal static class Program
{
    private static int Main(string[] args)
    {
        string game = Environment.GetEnvironmentVariable("HEARTHSTONE") ?? @"E:\Games\Hearthstone";
        var loaded = new Dictionary<string, Assembly>();
        AppDomain.CurrentDomain.AssemblyResolve += (_, e) =>
        {
            string name = new AssemblyName(e.Name).Name;
            if (!loaded.TryGetValue(name, out var assembly))
                loaded[name] = assembly = new[] { @"BepInEx\core", @"Hearthstone_Data\Managed" }
                    .Select(folder => Path.Combine(game, folder, name + ".dll"))
                    .Where(File.Exists).Select(Load).FirstOrDefault();
            return assembly;
        };
        return Run(Path.GetFullPath(args[0]));
    }

    // Apart from Main, as WithoutEngine is from Load: the runtime looks for a method's assemblies as it compiles it.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Run(string plugin) => Check.Run(plugin);

    // From bytes: loaded from its file, an assembly takes the untouched Unity next to it without asking here.
    private static Assembly Load(string path) =>
        Assembly.Load(Path.GetFileName(path).StartsWith("UnityEngine.") ? WithoutEngine(path) : File.ReadAllBytes(path));

    /// <summary>A Unity assembly whose calls into the engine, which isn't there, return nothing.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static byte[] WithoutEngine(string path)
    {
        using var assembly = AssemblyDefinition.ReadAssembly(path);
        foreach (var method in assembly.MainModule.GetTypes().SelectMany(t => t.Methods).Where(m => m.IsInternalCall))
        {
            method.IsInternalCall = false;
            method.IsIL = true;
            var il = (method.Body = new MethodBody(method) { InitLocals = true }).GetILProcessor();
            foreach (var o in method.Parameters.Where(p => p.IsOut && p.ParameterType.IsByReference))
            {
                il.Emit(OpCodes.Ldarg, o);
                il.Emit(OpCodes.Initobj, ((ByReferenceType)o.ParameterType).ElementType);
            }
            if (method.ReturnType.MetadataType != MetadataType.Void)
            {
                var none = new VariableDefinition(method.ReturnType);
                method.Body.Variables.Add(none);
                il.Emit(OpCodes.Ldloc, none);
            }
            il.Emit(OpCodes.Ret);
        }
        using var changed = new MemoryStream();
        assembly.Write(changed);
        return changed.ToArray();
    }
}

internal static class Check
{
    private const int Opponent = 3;
    private static readonly Dictionary<GameObject, Card> Cards = new Dictionary<GameObject, Card>();
    private static readonly Dictionary<Component, GameObject> Objects = new Dictionary<Component, GameObject>();
    private static readonly AccessTools.FieldRef<UnityEngine.Object, IntPtr> Native =
        AccessTools.FieldRefAccess<UnityEngine.Object, IntPtr>("m_CachedPtr");
    private static int _nextId = 1;
    private static bool _inReplay;
    private static int _failed, _births;
    private static GameState _state;
    private static Player _me;
    private static PlayerLeaderboardManager _board;
    private static PlayerLeaderboardTeam _team;
    private static PlayerLeaderboardCard _tile;
    private static Spell _spell;

    public static int Run(string plugin)
    {
        var harmony = new Harmony("check");
        StandInForUnity(harmony);
        var dll = Assembly.LoadFrom(plugin);
        harmony.Patch(AccessTools.PropertyGetter(dll.GetType("HsPuzzleBridge.ReplaySpeed", true), "InLocalGame"),
            new HarmonyMethod(typeof(Check), nameof(InReplay)));
        // The plugin's patches on the class under test, as Patches.Apply puts them on.
        int patches = 0;
        foreach (var type in AccessTools.GetTypesFromAssembly(dll))
            if (HarmonyMethodExtensions.GetFromType(type).Any(m => m.declaringType == typeof(PlayerLeaderboardTeam)))
                patches += harmony.CreateClassProcessor(type).Patch()?.Count ?? 0;
        Console.WriteLine($"plugin patches on the leaderboard's teams: {patches}");

        Case("replay, no jump between two turns against the same odd player", replay: true, () =>
        {
            Turn(odd: true);
            Turn(odd: false);
            Turn(odd: true);
        });
        Case("replay, a jump between them", replay: true, () =>
        {
            Turn(odd: true);
            Jump();
            Turn(odd: false);
            Turn(odd: true);
        });
        Case("replay, a jump back within the turn, then the turn again later", replay: true, () =>
        {
            Turn(odd: true);
            Jump();
            Turn(odd: true);
            Turn(odd: false);
            Jump();
            Turn(odd: true);
        });
        Case("real match: the game's list of targets is left as it is", replay: false, () =>
        {
            Turn(odd: true);
            Jump();
            int before = _spell.GetTargets().Count;
            Turn(odd: false);
            if (_spell.GetTargets().Count != before) throw new Exception("the list was changed");
        });
        Console.WriteLine(_failed == 0 ? "all passed" : $"{_failed} FAILED");
        return _failed == 0 ? 0 : 1;
    }

    private static void Case(string name, bool replay, Action play)
    {
        _inReplay = replay;
        _births = 0;
        NewLeaderboard();
        string result = "ok";
        try { play(); }
        catch (Exception e)
        {
            _failed++;
            result = "FAILED: " + e.GetType().Name + " " + e.StackTrace?.Split('\n')[0].Trim();
        }
        Console.WriteLine($"{result}  | {name} ({_births} effect(s) started)");
    }

    // ---- the game's side ----------------------------------------------------------------------------------

    private static void NewLeaderboard()
    {
        _me = Raw<Player>();
        SetField(_me, "m_tags", new TagMap());
        _state = Raw<GameState>();
        _spell = Alive<Spell>();
        SetField(_spell, "m_targets", new List<GameObject>());
        var actor = Alive<Actor>();
        SetField(actor, "m_useSharedSpellTable", true);
        SetField(actor, "m_ownedSpells", new Dictionary<SpellType, Spell> { [SpellType.BACON_ODD_PLAYER] = _spell });
        _tile = Alive<PlayerLeaderboardCard>();
        _tile.m_tileActor = actor;
        _team = Alive<PlayerLeaderboardTeam>();
        var member = Activator.CreateInstance(AccessTools.Inner(typeof(PlayerLeaderboardTeam), "PlayerData"), true);
        AccessTools.Property(member.GetType(), "Entry").SetValue(member, _tile);
        var members = (System.Collections.IList)Activator.CreateInstance(AccessTools.Field(typeof(PlayerLeaderboardTeam), "m_teamMembers").FieldType);
        members.Add(member);
        SetField(_team, "m_teamMembers", members);
        SetField(_team, "m_hasBeenShown", true);
        _board = Alive<PlayerLeaderboardManager>();
        SetField(_board, "m_teams", new List<PlayerLeaderboardTeam> { _team });
        GiveHero();
    }

    /// <summary>The tile's hero with its card, as a snapshot's full entity makes them.</summary>
    private static void GiveHero()
    {
        var hero = Raw<Entity>();
        SetField(hero, "m_tags", new TagMap());
        hero.SetTag(GAME_TAG.PLAYER_ID, Opponent);
        var card = Alive<Card>();
        var body = Alive<GameObject>();
        Objects[card] = body;
        Cards[body] = card;
        card.SetEntity(hero);
        hero.SetCard(card);
        SetField(_tile, "m_playerHeroEntity", hero);
    }

    /// <summary>The start of a shop turn (PlayerLeaderboardManager.OnTurnChanged) with this opponent next.</summary>
    private static void Turn(bool odd)
    {
        _me.SetTag(GAME_TAG.BACON_ODD_PLAYER_OUT, odd ? 1 : 0);
        _board.SetNextOpponent(Opponent);
    }

    /// <summary>A snapshot: every card is destroyed (GameState.CleanGameState) and the tile gets the new hero.</summary>
    private static void Jump()
    {
        var old = _tile.Entity.GetCard();
        Native(Objects[old]) = IntPtr.Zero;
        Native(old) = IntPtr.Zero;
        GiveHero();
    }

    // ---- what Unity's engine would answer --------------------------------------------------------------------

    private static void StandInForUnity(Harmony harmony)
    {
        void Pre(MethodBase method, string with) => harmony.Patch(method, new HarmonyMethod(typeof(Check), with));
        Pre(AccessTools.PropertyGetter(typeof(Component), "gameObject"), nameof(GetObject));
        Pre(AccessTools.Method(typeof(Spell), "GetTargetCard"), nameof(GetTargetCard));
        Pre(AccessTools.Method(typeof(GameState), "Get"), nameof(GetState));
        Pre(AccessTools.Method(typeof(GameState), "GetFriendlySidePlayer"), nameof(GetMe));
        Pre(AccessTools.Method(typeof(PlayerLeaderboardManager), "Get"), nameof(GetBoard));
        Pre(AccessTools.Method(typeof(PlayerLeaderboardTeam), "SetTilePopOutActive"), nameof(Skip));
        Pre(AccessTools.Method(typeof(Actor), "ActivateSpellDeathState", new[] { typeof(SpellType) }), nameof(Skip));
        Pre(AccessTools.Method(typeof(Spell), "ChangeState", new[] { typeof(SpellStateType) }), nameof(Effect));
        Pre(AccessTools.Method(typeof(FsmStateAction), "Finish"), nameof(Skip));
    }

    private static bool GetObject(Component __instance, ref GameObject __result) { __result = Objects[__instance]; return false; }
    private static bool GetState(ref GameState __result) { __result = _state; return false; }
    private static bool GetMe(ref Player __result) { __result = _me; return false; }
    private static bool GetBoard(ref PlayerLeaderboardManager __result) { __result = _board; return false; }
    private static bool InReplay(ref bool __result) { __result = _inReplay; return false; }
    private static bool Skip() => false;

    /// <summary>The game's method, its GetComponent answered from the check's own table.</summary>
    private static bool GetTargetCard(Spell __instance, ref Card __result)
    {
        var target = __instance.GetTarget();
        __result = target == null ? null : Cards[target];
        return false;
    }

    /// <summary>The effect starting: the step of its state machine that asks for the target's tile.</summary>
    private static bool Effect(Spell __instance)
    {
        var step = new SpellGetLeaderboardActorAction { m_WhichActor = SpellAction.Which.TARGET, m_GameObject = new FsmGameObject { UseVariable = true } };
        SetField(step, "m_spell", __instance);
        step.OnEnter();
        _births++;
        return false;
    }

    private static T Raw<T>() => (T)FormatterServices.GetUninitializedObject(typeof(T));

    private static T Alive<T>() where T : UnityEngine.Object
    {
        var o = Raw<T>();
        Native(o) = new IntPtr(_nextId++);
        return o;
    }

    private static void SetField(object o, string name, object value)
    {
        var field = AccessTools.Field(o.GetType(), name) ?? throw new MissingFieldException(o.GetType().Name, name);
        field.SetValue(o, value);
    }
}
