using System.Collections.Generic;
using HarmonyLib;
using RimWorld;
using Verse;
using Verse.AI.Group;

namespace Deterrence
{
    // A hostile group on a colony map, followed until every member is beaten or one gets away.
    internal sealed class RaidRecord : IExposable
    {
        internal int LordId = -1, MapId = -1;
        internal string FactionName;
        internal double Gains, Day;
        internal bool Escaped, Wiped;
        internal List<int> Members = new List<int>();

        public void ExposeData()
        {
            Scribe_Values.Look(ref LordId, "lord", -1);
            Scribe_Values.Look(ref MapId, "map", -1);
            Scribe_Values.Look(ref FactionName, "faction");
            Scribe_Values.Look(ref Gains, "gains");
            Scribe_Values.Look(ref Day, "day");
            Scribe_Values.Look(ref Escaped, "escaped");
            Scribe_Values.Look(ref Wiped, "wiped");
            Scribe_Collections.Look(ref Members, "members", LookMode.Value);
            if (Scribe.mode == LoadSaveMode.PostLoadInit && Members == null) Members = new List<int>();
        }

        // Killed, downed, captured and enslaved members are beaten; any other loss lets the group off.
        internal static bool Beaten(PawnLostCondition condition)
            => condition == PawnLostCondition.Killed || condition == PawnLostCondition.Incapped
                || condition == PawnLostCondition.MadePrisoner || condition == PawnLostCondition.MadeSlave;
    }

    // The group may be removed when its last member is lost, so read its map first.
    [HarmonyPatch(typeof(Lord), "Notify_PawnLost")]
    public static class RaidLossPatch
    {
        public static void Prefix(Lord __instance, out Map __state) => __state = __instance.Map;

        public static void Postfix(Lord __instance, Pawn pawn, PawnLostCondition cond, Map __state)
            => Current.Game?.GetComponent<DeterrenceGameComponent>()?.NotifyRaiderLost(__instance, __state, pawn, cond);
    }
}
