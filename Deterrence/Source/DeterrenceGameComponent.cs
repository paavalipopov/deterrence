using System;
using System.Collections.Generic;
using System.Linq;
using RimWorld;
using Verse;
using Verse.AI.Group;

namespace Deterrence
{
    public class DeterrenceGameComponent : GameComponent
    {
        public const int SampleInterval = 2500;
        private readonly DeterrenceLedger globalLedger = new DeterrenceLedger(true);
        private List<DeterrenceLedger> factionLedgers = new List<DeterrenceLedger>();
        private readonly Dictionary<string, ResolvedFaction> factionRuntime = new Dictionary<string, ResolvedFaction>();

        internal sealed class ResolvedFaction
        {
            internal DeterrenceSettings Settings;
            internal DeterrenceLedger Ledger;
        }

        private int lastSampleTick = -1;
        private bool sampling;
        private List<GearSnapshot> gearSnapshots = new List<GearSnapshot>();
        private readonly Dictionary<int, GearSnapshot> gearByPawn = new Dictionary<int, GearSnapshot>();
        private List<WealthSample> wealthHistory = new List<WealthSample>();
        private readonly Dictionary<int, WealthSample> lastHistory = new Dictionary<int, WealthSample>();
        public int HistoryRevision { get; private set; }
        public int LedgerRevision { get; private set; }
        private readonly Dictionary<int, double> surfaceWealth = new Dictionary<int, double>();
        public Thing TargetFor(int thingId) => globalLedger.TargetFor(thingId);
        public double SurfaceDiscountFor(Map map)
            => SurfaceDiscountFor(map, DeterrenceMod.Settings.SmoothedSurfaceMultiplier);
        internal double SurfaceDiscountFor(Map map, float multiplier) => SourceMath.SurfaceDiscount(
            surfaceWealth.TryGetValue(map.uniqueID, out var value) ? value : 0, multiplier);
        public IEnumerable<OrganStockValues> OrganStockFor(int mapId) => globalLedger.OrganStockFor(mapId);
        // Tagged prisoner organs anywhere in the game. Each map sample keeps the ones it holds.
        private readonly HashSet<Thing> trackedOrgans = new HashSet<Thing>();
        internal void TrackOrgan(Thing thing) { if (thing != null && !thing.Destroyed) trackedOrgans.Add(thing); }
        private List<int> creditedDeaths = new List<int>();
        private List<RaidRecord> raids = new List<RaidRecord>();
        private readonly Dictionary<int, RaidRecord> raidByMember = new Dictionary<int, RaidRecord>();
        private readonly HashSet<int> deathIds = new HashSet<int>();

        public DeterrenceGameComponent(Game game) { }
        public IEnumerable<LedgerEntry> Entries => globalLedger.Entries;
        public static double Now => Find.TickManager.TicksGame / 60000.0;
        public IEnumerable<WealthSample> HistoryFor(Map map) => wealthHistory.Where(s => s.MapId == map.uniqueID);

        public double CreditFor(Map map) => globalLedger.CreditFor(map);

        // Credit seen by a faction profile, with that faction's own dead weighted when the setting applies.
        internal double CreditFor(Map map, ResolvedFaction profile, Faction faction)
        {
            var ledger = profile?.Ledger ?? globalLedger;
            var settings = profile?.Settings ?? DeterrenceMod.Settings;
            return faction == null ? ledger.CreditFor(map)
                : ledger.CreditFor(map, faction.loadID, DeterrenceMod.Settings.OwnDeadWeight, settings.RemainsGrowth);
        }

        internal ResolvedFaction FactionSettingsFor(string factionKey)
        {
            if (!DeterrenceMod.Settings.FactionOverridesEnabled || string.IsNullOrEmpty(factionKey)) return null;
            return factionRuntime.TryGetValue(factionKey, out var scope) ? scope : null;
        }

        private void ResolveFactions(DeterrenceSettings global, double day)
        {
            factionRuntime.Clear();
            var availableLedgers = factionLedgers.Where(ledger => ledger != null && !string.IsNullOrEmpty(ledger.ProfileId))
                .GroupBy(ledger => ledger.ProfileId).ToDictionary(group => group.Key, group => group.First());
            var observedLedgers = new List<DeterrenceLedger>();
            foreach (var profile in global.FactionOverrides)
            {
                if (profile.Count == 0 || DefDatabase<FactionDef>.GetNamedSilentFail(profile.FactionKey) == null) continue;
                var ledger = globalLedger;
                if (profile.HasLedgerOverrides)
                {
                    if (!availableLedgers.TryGetValue(profile.Id, out ledger)) ledger = globalLedger.Branch(profile.Id, day);
                    observedLedgers.Add(ledger);
                }
                factionRuntime.Add(profile.FactionKey, new ResolvedFaction { Settings = profile.Resolve(global), Ledger = ledger });
            }
            factionLedgers = observedLedgers;
        }

        public override void ExposeData()
        {
            globalLedger.ExposeEntries("antiwealthEntries");
            Scribe_Collections.Look(ref factionLedgers, "antiwealthFactionLedgers", LookMode.Deep);
            Scribe_Values.Look(ref lastSampleTick, "antiwealthLastSampleTick", -1);
            Scribe_Collections.Look(ref gearSnapshots, "antiwealthGearSnapshots", LookMode.Deep);
            Scribe_Collections.Look(ref wealthHistory, "antiwealthWealthHistory", LookMode.Deep);
            Scribe_Collections.Look(ref creditedDeaths, "antiwealthCreditedDeaths", LookMode.Value);
            Scribe_Collections.Look(ref raids, "deterrenceRaids", LookMode.Deep);
            if (Scribe.mode == LoadSaveMode.PostLoadInit)
            {
                factionLedgers = factionLedgers ?? new List<DeterrenceLedger>();
                LedgerRevision++;
                gearSnapshots = gearSnapshots ?? new List<GearSnapshot>();
                gearByPawn.Clear();
                gearSnapshots.RemoveAll(s => s == null);
                foreach (var snapshot in gearSnapshots.ToArray())
                {
                    if (gearByPawn.ContainsKey(snapshot.PawnId)) gearSnapshots.Remove(snapshot);
                    else gearByPawn.Add(snapshot.PawnId, snapshot);
                }
                wealthHistory = wealthHistory ?? new List<WealthSample>();
                wealthHistory.RemoveAll(s => s == null || !CreditMath.Finite(s.Day));
                lastHistory.Clear();
                foreach (var sample in wealthHistory.OrderBy(s => s.Day)) lastHistory[sample.MapId] = sample;
                deathIds.Clear();
                creditedDeaths = creditedDeaths ?? new List<int>();
                foreach (int id in creditedDeaths) deathIds.Add(id);
                raids = raids ?? new List<RaidRecord>();
                IndexRaids();
                HistoryRevision++;
            }
        }

        public override void FinalizeInit()
        {
            FindTaggedOrgans();
            // Loading a save never awards extra time or resets an existing recovery curve.
            Refresh(true);
        }

        // Scan once after loading. Harvests, splits and spawns register later organs.
        private void FindTaggedOrgans()
        {
            var found = new List<Thing>();
            foreach (var map in Find.Maps)
                ThingOwnerUtility.GetAllThingsRecursively(map, ThingRequest.ForGroup(ThingRequestGroup.HaulableEver),
                    found, false, holder => true, true);
            foreach (var caravan in Find.WorldObjects.Caravans)
                found.AddRange(RimWorld.Planet.CaravanInventoryUtility.AllInventoryItems(caravan));
            foreach (var thing in found)
                if (thing.TryGetComp<CompPrisonerOrgan>()?.HarvestedLocallyFromPrisoner == true) TrackOrgan(thing);
        }

        public override void GameComponentTick()
        {
            int tick = Find.TickManager.TicksGame;
            if (lastSampleTick < 0 || tick - lastSampleTick >= SampleInterval) Refresh();
        }

        public void Refresh(bool forceHistory = false)
        {
            if (sampling || Current.Game == null || Find.TickManager == null) return;
            sampling = true;
            try
            {
                var settings = DeterrenceMod.Settings;
                settings.Sanitize();
                double day = Now;
                trackedOrgans.RemoveWhere(thing => thing.Destroyed);
                var samples = Find.Maps.Where(map => map.IsPlayerHome && !map.Disposed && !map.IsPocketMap)
                    .Select(map => new MapDeterrenceSources(map, trackedOrgans)).ToArray();
                globalLedger.BeginSample(day);
                foreach (var sample in samples) globalLedger.ObserveMap(sample, day, settings);
                globalLedger.FinishSample(day, settings);
                ResolveFactions(settings, day);
                var scopes = factionRuntime.Values.Where(scope => scope.Ledger != globalLedger).ToArray();
                foreach (var scope in scopes) scope.Ledger.BeginSample(day);
                bool countSurfaces = settings.SmoothedSurfaceMultiplier < 1
                    || factionRuntime.Values.Any(scope => scope.Settings.SmoothedSurfaceMultiplier < 1);
                surfaceWealth.Clear();
                foreach (var sample in samples)
                {
                    foreach (var scope in scopes) scope.Ledger.ObserveMap(sample, day, scope.Settings);
                    if (countSurfaces) surfaceWealth[sample.Map.uniqueID] = SurfaceWealth.Count(sample.Map);
                }
                foreach (var scope in scopes) scope.Ledger.FinishSample(day, scope.Settings);
                LedgerRevision++;
                lastSampleTick = Find.TickManager.TicksGame;
                RecordHistory(day, forceHistory);
                CleanGearSnapshots();
            }
            finally { sampling = false; }
        }

        internal static bool IsBuried(Corpse corpse)
        {
            for (var holder = corpse.ParentHolder; holder != null; holder = holder.ParentHolder)
                if (holder is Building_Grave) return true;
            return false;
        }

        internal static bool IsKeptOrgan(Thing thing, Map map)
        {
            if (thing == null || thing.Destroyed || thing.MapHeld != map || !thing.SpawnedOrAnyParentSpawned
                || thing.TryGetComp<CompPrisonerOrgan>()?.HarvestedLocallyFromPrisoner != true) return false;
            for (var holder = thing.ParentHolder; holder != null; holder = holder.ParentHolder)
                if (holder is Pawn pawn && pawn.Faction != Faction.OfPlayer) return false;
            return true;
        }

        internal static double GearValue(Pawn pawn)
        {
            if (pawn == null || !pawn.RaceProps.Humanlike) return 0;
            double value = 0;
            if (pawn.equipment != null)
                foreach (var item in pawn.equipment.AllEquipmentListForReading)
                    value += CreditMath.Positive(item.MarketValue) * item.stackCount;
            if (pawn.apparel != null)
                foreach (var item in pawn.apparel.WornApparel)
                    value += CreditMath.Positive(item.MarketValue) * item.stackCount;
            return value;
        }

        internal void CaptureDownedGear(Pawn pawn)
        {
            if (pawn?.MapHeld == null || !pawn.MapHeld.IsPlayerHome || !pawn.RaceProps.Humanlike || !Eligible(pawn)) return;
            if (gearByPawn.ContainsKey(pawn.thingIDNumber)) return;
            var snapshot = new GearSnapshot { PawnId = pawn.thingIDNumber, Value = GearValue(pawn) };
            gearSnapshots.Add(snapshot); gearByPawn.Add(snapshot.PawnId, snapshot);
        }

        internal double GearForDeath(Pawn pawn)
            => gearByPawn.TryGetValue(pawn.thingIDNumber, out var snapshot) ? snapshot.Value : GearValue(pawn);

        internal void ForgetGear(int pawnId)
        {
            if (!gearByPawn.TryGetValue(pawnId, out var snapshot)) return;
            gearByPawn.Remove(pawnId); gearSnapshots.Remove(snapshot);
        }

        private void CleanGearSnapshots()
        {
            if (gearSnapshots.Count == 0) return;
            var present = new HashSet<int>(Find.Maps.Where(m => m.IsPlayerHome)
                .SelectMany(m => m.mapPawns.AllPawns).Where(p => p.Downed && !p.Dead).Select(p => p.thingIDNumber));
            foreach (var snapshot in gearSnapshots.ToArray())
                if (!present.Contains(snapshot.PawnId)) ForgetGear(snapshot.PawnId);
        }

        private void RecordHistory(double day, bool force)
        {
            foreach (var map in Find.Maps)
            {
                if (!map.IsPlayerHome || map.Disposed || map.IsPocketMap) continue;
                lastHistory.TryGetValue(map.uniqueID, out var previous);
                if (previous != null && !HistoryMath.Due(previous.Day, day, force)) continue;
                var sample = new WealthSample
                {
                    MapId = map.uniqueID, Day = (float)day,
                    Economy = map.wealthWatcher.WealthTotal,
                    VanillaThreat = map.wealthWatcher.WealthItems + 0.5f * map.wealthWatcher.WealthBuildings + map.wealthWatcher.WealthPawns,
                    SurfaceDiscount = Find.Storyteller.difficulty.fixedWealthMode ? 0 : (float)SurfaceDiscountFor(map),
                    AdjustedThreat = map.PlayerWealthForStoryteller,
                    Deterrence = (float)CreditFor(map)
                };
                if (previous != null && HistoryMath.SameTimestamp(sample.Day, previous.Day))
                {
                    previous.Economy = sample.Economy; previous.VanillaThreat = sample.VanillaThreat;
                    previous.SurfaceDiscount = sample.SurfaceDiscount;
                    previous.AdjustedThreat = sample.AdjustedThreat; previous.Deterrence = sample.Deterrence;
                }
                else { wealthHistory.Add(sample); lastHistory[map.uniqueID] = sample; }
                HistoryRevision++;
            }
        }

        internal static bool Eligible(Pawn pawn)
        {
            if (pawn == null || pawn.Faction == Faction.OfPlayer) return false;
            if (pawn.Faction != null && pawn.Faction.HostileTo(Faction.OfPlayer)) return true;
            // Only wild animals count through madness or scaria.
            if (!pawn.RaceProps.Animal || pawn.Faction != null) return false;
            string mental = pawn.MentalStateDef?.defName;
            if (mental == "Manhunter" || mental == "ManhunterPermanent") return true;
            return pawn.health.hediffSet.hediffs.Any(h => h.def.defName == "Scaria");
        }

        // A body counts if the Warnings meter already holds it or would admit it, as on the next refresh.
        internal static bool CountsAsRemains(Corpse corpse)
        {
            var pawn = corpse?.InnerPawn;
            if (pawn == null) return false;
            var component = Current.Game?.GetComponent<DeterrenceGameComponent>();
            return component?.globalLedger.TracksBody(pawn.thingIDNumber, corpse.thingIDNumber) == true || EligibleRemains(pawn);
        }

        // Unrecorded bodies, such as those from before the mod was enabled, use status at death.
        // Older humanlike bodies infer that status from current relations when first observed.
        internal static bool EligibleRemains(Pawn pawn)
            => pawn.RaceProps.Humanlike ? BurialRecord.ForCorpse(pawn).Status == BurialStatus.Hostile : Eligible(pawn);

        private bool RecordAct(Map map, string note, string sourceKey, Func<DeterrenceSettings, double> amountFor,
            out double globalAmount)
        {
            double day = Now;
            var global = DeterrenceMod.Settings;
            globalAmount = amountFor(global);
            bool awarded = globalLedger.AddReputation(map, note, globalAmount, sourceKey, global, day);
            if (awarded) LedgerRevision++;
            else globalAmount = 0;
            foreach (var scope in factionRuntime.Values)
                if (scope.Ledger != globalLedger)
                    awarded |= scope.Ledger.AddReputation(map, note, amountFor(scope.Settings), sourceKey, scope.Settings, day);
            return awarded;
        }

        private bool RecordFixedAct(Map map, string note, string sourceKey, out double globalAmount)
        {
            int population = map.mapPawns.FreeColonistsCount;
            return RecordAct(map, note, sourceKey, settings =>
                settings.Rule(sourceKey, settings.LegacyDefault(sourceKey)).AmountFor(population), out globalAmount);
        }

        internal double RegisterRitual(Map map, string name)
        {
            RecordFixedAct(map, "Ritual: " + name, "bump:ritual", out double globalAmount);
            return globalAmount;
        }

        // Victories away from home credit every colony.
        internal void RegisterVictoryAbroad(string note, string sourceKey)
        {
            foreach (var map in Find.Maps.Where(map => map.IsPlayerHome).ToList())
                RecordFixedAct(map, note, sourceKey, out _);
        }

        internal void RegisterSurgery(Pawn pawn, Map map, string sourceKey)
        {
            if (pawn == null || map == null || sourceKey == null) return;
            string label = sourceKey == "bump:organ" ? "Prisoner organ harvest"
                : sourceKey == "bump:failedSurgery" ? "Failed prisoner removal surgery" : "Prisoner amputation";
            RecordFixedAct(map, label + ": " + pawn.LabelShort, sourceKey, out _);
        }

        internal void RegisterExecution(Pawn pawn, Map map)
        {
            if (pawn == null || map == null || deathIds.Contains(pawn.thingIDNumber)) return;
            if (RecordFixedAct(map, "Prisoner execution: " + pawn.LabelShort, "bump:execution", out _))
            {
                deathIds.Add(pawn.thingIDNumber);
                creditedDeaths.Add(pawn.thingIDNumber);
            }
        }

        // Eligibility and original gear are captured before death clears mental/guest state.
        // Follow hostile groups on colony maps until every member is beaten or one gets away.
        internal void NotifyRaiderLost(Lord lord, Map map, Pawn pawn, PawnLostCondition condition)
        {
            if (lord?.faction == null || pawn == null || map == null || !map.IsPlayerHome || !lord.faction.HostileTo(Faction.OfPlayer)) return;
            var raid = raids.Find(r => r.LordId == lord.loadID);
            if (raid == null)
            {
                raids.RemoveAll(r => Now - r.Day > 30);
                IndexRaids();
                raid = new RaidRecord { LordId = lord.loadID, MapId = map.uniqueID, FactionName = lord.faction.Name, Day = Now };
                raids.Add(raid);
            }
            if (!raid.Members.Contains(pawn.thingIDNumber)) raid.Members.Add(pawn.thingIDNumber);
            raidByMember[pawn.thingIDNumber] = raid;
            if (!RaidRecord.Beaten(condition)) raid.Escaped = true;

            // The last member is gone and nobody escaped: reward the deaths so far.
            if (lord.ownedPawns.Count > 0 || raid.Escaped || raid.Wiped) return;
            raid.Wiped = true;
            AwardWipedRaid(map, raid, raid.Gains);
        }

        // Deaths of a wiped raid's downed members, after it ended, add their share too.
        private void NoteRaidDeath(Pawn pawn, Map map, double gain)
        {
            if (gain <= 0 || !raidByMember.TryGetValue(pawn.thingIDNumber, out var raid)) return;
            raid.Gains += gain;
            if (raid.Wiped) AwardWipedRaid(map, raid, gain);
        }

        private void AwardWipedRaid(Map map, RaidRecord raid, double gains)
        {
            if (gains <= 0) return;
            RecordAct(map, "Raid wiped out: " + raid.FactionName, "bump:raidWiped", settings =>
            {
                var rule = settings.Rule("bump:raidWiped", 0.5f);
                return rule.Enabled ? gains * rule.BaseAmount : 0;
            }, out _);
        }

        private void IndexRaids()
        {
            raids.RemoveAll(r => r == null);
            raidByMember.Clear();
            foreach (var raid in raids)
                foreach (int member in raid.Members) raidByMember[member] = raid;
        }

        internal void RegisterDeath(Pawn pawn, Map map, float combatPower, double gearValue, bool wasPrisoner)
        {
            if (pawn == null || !pawn.Dead || map == null || !map.IsPlayerHome) return;
            string kind = DeterrenceSettings.RemainsKey(pawn).Substring(8);
            if (!wasPrisoner && !deathIds.Contains(pawn.thingIDNumber))
            {
                int population = map.mapPawns.FreeColonistsCount;
                string sourceKey = "bump:" + kind;
                if (RecordAct(map, "Hostile death: " + pawn.LabelShort, sourceKey, settings =>
                    SourceMath.DeathBump(combatPower, settings.Rule(sourceKey, settings.LegacyDefault(sourceKey)), population,
                        pawn.RaceProps.Humanlike && settings.IncludeHumanGear ? gearValue : 0, settings.HumanGearFraction), out double gain))
                {
                    deathIds.Add(pawn.thingIDNumber);
                    creditedDeaths.Add(pawn.thingIDNumber);
                    NoteRaidDeath(pawn, map, gain);
                }
            }
            double day = Now;
            globalLedger.RegisterBody(pawn, map, combatPower, kind, DeterrenceMod.Settings, day);
            foreach (var scope in factionRuntime.Values)
                if (scope.Ledger != globalLedger) scope.Ledger.RegisterBody(pawn, map, combatPower, kind, scope.Settings, day);
            LedgerRevision++;
        }
    }
}
