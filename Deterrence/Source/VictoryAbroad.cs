using System.Linq;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace Deterrence
{
    // A defeated faction base is destroyed and replaced by a destroyed settlement.
    [HarmonyPatch(typeof(SettlementDefeatUtility), "CheckDefeated")]
    public static class BaseDestroyedPatch
    {
        public static void Prefix(Settlement __0, out bool __state) => __state = __0 != null && !__0.Destroyed;

        public static void Postfix(Settlement __0, bool __state)
        {
            if (__state && __0.Destroyed)
                Current.Game?.GetComponent<DeterrenceGameComponent>()?.RegisterVictoryAbroad("Faction base destroyed: " + __0.Label, "bump:baseDestroyed");
        }
    }

    // A site is cleared when the game first signals that all its enemies are defeated.
    [HarmonyPatch(typeof(Site), "CheckAllEnemiesDefeated")]
    public static class SiteClearedPatch
    {
        private static readonly AccessTools.FieldRef<Site, bool> signalSent = AccessTools.FieldRefAccess<Site, bool>("allEnemiesDefeatedSignalSent");

        public static void Prefix(Site __instance, out bool __state) => __state = signalSent(__instance);

        public static void Postfix(Site __instance, bool __state)
        {
            if (__state || !signalSent(__instance) || !HostilesBeaten(__instance.Map)) return;
            Current.Game?.GetComponent<DeterrenceGameComponent>()?.RegisterVictoryAbroad("Site cleared: " + __instance.Label, "bump:siteCleared");
        }

        // Sites that never had enemies also send the signal, so require a beaten hostile.
        private static bool HostilesBeaten(Map map)
        {
            if (map == null) return false;
            bool Hostile(Pawn pawn) => pawn?.Faction != null && pawn.Faction.HostileTo(Faction.OfPlayer);
            return map.listerThings.ThingsInGroup(ThingRequestGroup.Corpse).OfType<Corpse>().Any(corpse => Hostile(corpse.InnerPawn))
                || map.mapPawns.AllPawnsSpawned.Any(pawn => Hostile(pawn) && (pawn.Downed || pawn.IsPrisonerOfColony));
        }
    }
}
