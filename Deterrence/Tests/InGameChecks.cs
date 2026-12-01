// Compile as a separate test mod. Runs one check, named by DETERRENCE_CHECK, in a -quicktest game with a result path.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Verse.AI.Group;
using Deterrence;

namespace DeterrenceTests
{
    public sealed class InGameChecks : GameComponent
    {
        private static string Result => Environment.GetEnvironmentVariable("DETERRENCE_TEST_RESULT");
        private static string CheckName => Environment.GetEnvironmentVariable("DETERRENCE_CHECK");
        private static bool SettingOff => Environment.GetEnvironmentVariable("DETERRENCE_SETTING_OFF") == "1";
        private static readonly List<string> lines = new List<string>();
        private static readonly Type RaidPoints = AccessTools.TypeByName("Deterrence.FactionRaidPoints");
        private static int stage;
        private static int organId = -1, carrierId = -1;
        private static double organCredit;

        public InGameChecks(Game game) { }

        public override void StartedNewGame()
        {
            if (!string.IsNullOrEmpty(Result) && GenCommandLine.CommandLineArgPassed("quicktest"))
                LongEventHandler.ExecuteWhenFinished(Run);
        }

        public override void LoadedGame()
        {
            if (!string.IsNullOrEmpty(Result) && stage > 0) LongEventHandler.ExecuteWhenFinished(Run);
        }

        // Record a passed check, or stop the run with its label.
        private static void Check(bool value, string label)
        {
            if (!value) throw new InvalidOperationException(label);
            lines.Add("PASS " + label);
            Log.Message("[Deterrence test] PASS " + label);
        }

        private static void Measure(string key, object value)
        {
            string text = "MEASURE " + key + "=" + Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture);
            lines.Add(text);
            Log.Message("[Deterrence test] " + text);
        }

        private static void Finish(string state)
        {
            File.WriteAllLines(Result, lines.Concat(new[] { state }).ToArray());
            Application.Quit();
        }

        private static void Run()
        {
            try
            {
                switch (CheckName)
                {
                    case "smart": Smart(); break;
                    case "arrivals": Arrivals(); break;
                    case "retreat": Retreat(); break;
                    case "organ": Organ(); break;
                    case "surface": Surface(); break;
                    case "victory": Victory(); break;
                    default: throw new InvalidOperationException("Unknown check " + CheckName);
                }
            }
            catch (Exception e) { Log.Error(e.ToString()); Finish("FAILED: " + e); }
        }

        private static DeterrenceGameComponent Ledger => Current.Game.GetComponent<DeterrenceGameComponent>();
        private static DeterrenceSettings Settings => DeterrenceMod.Settings;

        private static double RatioFor(Map map, Faction faction)
            => (double)AccessTools.Method(RaidPoints, "RatioFor").Invoke(null, new object[] { map, faction });

        private static double RegisterRitual(Map map)
            => (double)AccessTools.Method(typeof(DeterrenceGameComponent), "RegisterRitual").Invoke(Ledger, new object[] { map, "Test ritual" });

        private static Faction Hostile(string defName = "Pirate")
            => Find.FactionManager.AllFactionsListForReading.FirstOrDefault(f => f.def.defName == defName && f.HostileTo(Faction.OfPlayer))
               ?? Find.FactionManager.AllFactionsListForReading.First(f => f.def.humanlikeFaction && !f.Hidden && !f.IsPlayer
                   && f.HostileTo(Faction.OfPlayer) && f.def.autoFlee);

        private static Pawn SpawnAt(PawnKindDef kind, Faction faction, Map map, IntVec3 cell)
        {
            var pawn = PawnGenerator.GeneratePawn(kind, faction);
            GenSpawn.Spawn(pawn, cell, map);
            return pawn;
        }

        private static IntVec3 EdgeCell(Map map)
        {
            if (!CellFinder.TryFindRandomEdgeCellWith(c => c.Standable(map) && !c.Fogged(map), map, 0, out var cell))
                cell = CellFinder.RandomCell(map);
            return cell;
        }

        private static Pawn SpawnColonist(Map map) => SpawnAt(Faction.OfPlayer.def.basicMemberKind, Faction.OfPlayer, map, EdgeCell(map));

        // Add Reputation through the mod's ritual credit until the colony's ratio is near zero.
        private static double MakeHeavyDeterrence(Map map)
        {
            for (int i = 0; i < 40 && RatioFor(map, null) > 0.02; i++) RegisterRitual(map);
            double r = RatioFor(map, null);
            Measure("colonyRatio", r.ToString("F4"));
            Measure("colonyCredit", Ledger.CreditFor(map).ToString("F0"));
            return r;
        }

        private static void Tick(int count)
        {
            for (int i = 0; i < count; i++) Find.TickManager.DoSingleTick();
        }

        // Smart preset: an infestation and a waster pirate raid get points that differ from Global.
        private static float infestationPoints = float.NaN, raidPoints = float.NaN;
        private static void RecordInfestation(IncidentParms parms) => infestationPoints = parms.points;
        private static void RecordRaid(IncidentParms parms) => raidPoints = parms.points;

        private static void Smart()
        {
            var map = Find.CurrentMap;
            var smart = AccessTools.Method(typeof(SettingsPreset), "CreateSmart").Invoke(null, null);
            AccessTools.Method(typeof(SettingsPreset), "LoadInto").Invoke(smart, new object[] { Settings });
            Check(Settings.FactionOverridesEnabled && Settings.FactionOverrides.Any(p => p.FactionKey == "PirateWaster")
                && Settings.FactionOverrides.Any(p => p.FactionKey == "Insect"), "Smart preset loads waster and insect profiles");

            // Branch the profile ledgers now, before any deterrence exists to copy.
            Ledger.Refresh();

            // Keep raids from being called off, which would hide their points.
            Settings.ArrivalFrequency = false;
            var harmony = new Harmony("local.deterrence.ingame.smart");
            harmony.Patch(AccessTools.Method(typeof(IncidentWorker_Infestation), "TryExecuteWorker"),
                prefix: new HarmonyMethod(typeof(InGameChecks), nameof(RecordInfestation)));
            harmony.Patch(AccessTools.Method(typeof(IncidentWorker_RaidEnemy), "ResolveRaidStrategy"),
                prefix: new HarmonyMethod(typeof(InGameChecks), nameof(RecordRaid)));

            // Deterrence the profiles ignore: remains and Reputation (insects), toxic fallout (waster pirates).
            var pirates = Hostile();
            for (int i = 0; i < 6; i++) SpawnAt(PawnKindDefOf.Villager, pirates, map, EdgeCell(map)).Kill(null);
            RegisterRitual(map);
            map.gameConditionManager.RegisterCondition(GameConditionMaker.MakeCondition(GameConditionDefOf.ToxicFallout, 20 * GenDate.TicksPerDay));
            Ledger.Refresh();
            Find.TickManager.DebugSetTicksGame(Find.TickManager.TicksGame + 2 * GenDate.TicksPerDay);
            Ledger.Refresh();

            // Raise wealth well above the credit so points stay above the strategy floor.
            double credit = Ledger.CreditFor(map);
            for (int i = 0; i < 30; i++)
            {
                var gold = ThingMaker.MakeThing(ThingDefOf.Gold);
                gold.stackCount = gold.def.stackLimit;
                GenPlace.TryPlaceThing(gold, map.Center, map, ThingPlaceMode.Near);
            }
            map.wealthWatcher.ForceRecount();
            Measure("globalCredit", credit.ToString("F0"));
            Measure("threatWealth", map.PlayerWealthForStoryteller.ToString("F0"));
            Check(credit > 0, "Global ledger holds remains, Reputation and toxic fallout");

            var infestation = StorytellerUtility.DefaultParmsNow(IncidentCategoryDefOf.ThreatBig, map);
            float infestationBudget = infestation.points;
            infestation.forced = true;
            bool infested = DefDatabase<IncidentDef>.GetNamed("Infestation").Worker.TryExecute(infestation);
            Measure("infestation.global", infestationBudget.ToString("F1"));
            Measure("infestation.points", infestationPoints.ToString("F1"));
            Measure("infestation.spawned", infested);
            Check(!float.IsNaN(infestationPoints) && infestationPoints > infestationBudget * 1.01f,
                "infestation points exceed Global because insects ignore remains and Reputation");

            var wasterDef = DefDatabase<FactionDef>.GetNamed("PirateWaster");
            var waster = Find.FactionManager.FirstFactionOfDef(wasterDef);
            if (waster == null)
            {
                waster = FactionGenerator.NewGeneratedFaction(new FactionGeneratorParms(wasterDef));
                Find.FactionManager.Add(waster);
                Measure("wasterFactionCreated", true);
            }
            float wasterBudget = FireRaid(map, waster);
            Measure("wasterRaid.global", wasterBudget.ToString("F1"));
            Measure("wasterRaid.points", raidPoints.ToString("F1"));
            Check(!float.IsNaN(raidPoints) && raidPoints > wasterBudget * 1.01f,
                "waster pirate raid points exceed Global because they ignore toxic fallout");

            float pirateBudget = FireRaid(map, pirates);
            Measure("pirateRaid.global", pirateBudget.ToString("F1"));
            Measure("pirateRaid.points", raidPoints.ToString("F1"));
            Check(Math.Abs(raidPoints - pirateBudget) < 0.01f, "control: a pirate raid without a profile keeps Global points");
            Finish("SUCCESS");
        }

        private static float FireRaid(Map map, Faction faction)
        {
            raidPoints = float.NaN;
            var parms = StorytellerUtility.DefaultParmsNow(IncidentCategoryDefOf.ThreatBig, map);
            float budget = parms.points;
            parms.faction = faction;
            parms.forced = true;
            IncidentDefOf.RaidEnemy.Worker.TryExecute(parms);
            return budget;
        }

        // Deter outsider arrivals: fire storyteller incidents and match each skip to its log line.
        private static int skipMessages, skipMessagesOutside;
        private static bool firing;
        private static void CountSkip(string text)
        {
            if (text == null || !text.StartsWith("[Deterrence] Skipped")) return;
            if (firing) skipMessages++; else skipMessagesOutside++;
        }

        private static void Arrivals()
        {
            var map = Find.CurrentMap;
            Prefs.DevMode = true;
            Settings.ArrivalFrequency = !SettingOff;
            new Harmony("local.deterrence.ingame.arrivals").Patch(AccessTools.Method(typeof(Log), "Message", new[] { typeof(string) }),
                postfix: new HarmonyMethod(typeof(InGameChecks), nameof(CountSkip)));
            Measure("arrivalFrequency", Settings.ArrivalFrequency);
            Measure("raidStrength", Settings.RaidSkipStrength);
            Measure("visitorStrength", Settings.VisitorSkipStrength);
            Measure("exponent", Settings.SkipExponent);
            MakeHeavyDeterrence(map);
            var pirates = Hostile();
            Measure("pirateRatio", RatioFor(map, pirates).ToString("F4"));

            const int runs = 40;
            int totalSkips = 0, mismatched = 0;
            foreach (var name in new[] { "RaidEnemy", "TraderCaravanArrival", "VisitorGroup", "TravelerGroup", "WandererJoin" })
            {
                var def = DefDatabase<IncidentDef>.GetNamed(name);
                int succeeded = 0, skipped = 0, other = 0;
                for (int i = 0; i < runs; i++)
                {
                    // A new tick gives the seeded skip roll a new seed.
                    Tick(1);
                    var pawnsBefore = new HashSet<Pawn>(map.mapPawns.AllPawns);
                    var thingsBefore = new HashSet<Thing>(map.listerThings.AllThings);
                    var parms = StorytellerUtility.DefaultParmsNow(def.category, map);
                    parms.forced = true;
                    if (name == "RaidEnemy") parms.faction = pirates;
                    int before = skipMessages;
                    firing = true;
                    bool ok;
                    try { ok = Find.Storyteller.TryFire(new FiringIncident(def, null, parms)); }
                    finally { firing = false; }
                    bool skip = skipMessages > before;
                    if (skip && ok) mismatched++;
                    if (ok) succeeded++; else if (skip) skipped++; else other++;
                    if (!ok && skip && parms.faction != null && parms.faction.PlayerRelationKind == FactionRelationKind.Ally) mismatched++;

                    // Remove the arrivals so every incident starts from the same colony.
                    foreach (var thing in map.listerThings.AllThings.Where(t => !thingsBefore.Contains(t) && (t is Skyfaller || t is Pawn)).ToList())
                        if (!thing.Destroyed) thing.Destroy();
                    foreach (var pawn in map.mapPawns.AllPawns.Where(p => !pawnsBefore.Contains(p)).ToList())
                        if (!pawn.Destroyed) pawn.Destroy();
                }
                totalSkips += skipped;
                Measure(name + ".fired", runs);
                Measure(name + ".succeeded", succeeded);
                Measure(name + ".skipped", skipped);
                Measure(name + ".otherFailures", other);
            }
            Measure("skipMessages", skipMessages);
            Measure("skipMessagesOutside", skipMessagesOutside);
            Check(mismatched == 0, "every skip log line belongs to an incident that did not happen");
            Check(skipMessages == totalSkips, "each skipped incident has exactly one log line");
            if (SettingOff) Check(totalSkips == 0, "with the setting off nothing is skipped");
            else Check(totalSkips > 0, "with heavy deterrence some arrivals are skipped");
            Finish("SUCCESS");
        }

        // Raiders retreat sooner: kill raiders one by one and record the loss that starts the flight.
        private static void Retreat()
        {
            var map = Find.CurrentMap;
            Settings.RaiderRetreat = !SettingOff;
            Measure("raiderRetreat", Settings.RaiderRetreat);
            Measure("retreatStrength", Settings.RetreatStrength);
            Measure("exponent", Settings.SkipExponent);
            MakeHeavyDeterrence(map);
            var pirates = Hostile();
            Check(pirates.def.autoFlee && !pirates.neverFlee, "test faction is allowed to flee");
            var fractionField = AccessTools.Field(typeof(Trigger_FractionPawnsLost), "fraction");

            const int raids = 20, size = 10;
            int matched = 0, totalLosses = 0;
            for (int raid = 0; raid < raids; raid++)
            {
                var pawns = Enumerable.Range(0, size).Select(_ => SpawnAt(PawnKindDefOf.Villager, pirates, map, EdgeCell(map))).ToList();
                var lord = LordMaker.MakeNewLord(pirates, new LordJob_AssaultColony(pirates, false, true, false, false, false), map, pawns);
                var trigger = lord.Graph.transitions.SelectMany(t => t.triggers).OfType<Trigger_FractionPawnsLost>().First();
                float vanilla = (float)fractionField.GetValue(trigger);
                double r = RatioFor(map, pirates);
                double threshold = Settings.RaiderRetreat ? SourceMath.RetreatPoint(vanilla, r, Settings.RetreatStrength, Settings.SkipExponent) : vanilla;
                int losses = 0;
                foreach (var pawn in pawns)
                {
                    pawn.Kill(null);
                    losses++;
                    if (lord.CurLordToil is LordToil_PanicFlee) break;
                }
                bool fled = lord.CurLordToil is LordToil_PanicFlee;
                // The trigger fires once losses reach size x threshold.
                bool expected = fled && losses >= size * threshold - 1e-4 && losses - 1 < size * threshold + 1e-4;
                if (expected) matched++;
                totalLosses += losses;
                Measure("raid" + raid, "vanilla=" + vanilla.ToString("F3") + ";r=" + r.ToString("F4") + ";threshold=" + threshold.ToString("F3")
                    + ";losses=" + losses + ";fled=" + fled);
                foreach (var pawn in pawns.Where(p => !p.Destroyed)) pawn.Destroy();
                foreach (var corpse in map.listerThings.ThingsInGroup(ThingRequestGroup.Corpse).ToList()) corpse.Destroy();
            }
            Measure("meanLosses", ((double)totalLosses / raids).ToString("F2"));
            Check(matched == raids, "every raid fled at the loss its threshold predicts");
            Finish("SUCCESS");
        }

        // Prisoner organ: harvest, save and reload, send out with a caravan, reload while away, and bring it back.
        private static double OrganStock(Map map)
        {
            Ledger.Refresh();
            return Ledger.Entries.Where(e => e.Key == "organs:" + map.uniqueID).Sum(e => e.Balance);
        }

        private static void Organ()
        {
            var map = Find.AnyPlayerHomeMap;
            if (stage == 0)
            {
                var doctor = map.mapPawns.FreeColonistsSpawned.First();
                var enemy = Hostile();
                Thing organ = null;
                for (int attempt = 0; attempt < 20 && organ == null; attempt++)
                {
                    var before = new HashSet<Thing>(map.listerThings.AllThings);
                    var prisoner = SpawnAt(PawnKindDefOf.Villager, enemy, map, CellFinder.RandomClosewalkCellNear(doctor.Position, map, 5));
                    prisoner.guest.SetGuestStatus(Faction.OfPlayer, GuestStatus.Prisoner);
                    var kidney = prisoner.health.hediffSet.GetNotMissingParts().First(p => p.def.defName == "Kidney");
                    RecipeDefOf.RemoveBodyPart.Worker.ApplyOnPawn(prisoner, kidney, doctor, new List<Thing>(), null);
                    organ = map.listerThings.AllThings.FirstOrDefault(t => !before.Contains(t) && t.def.defName == "Kidney");
                    Measure("harvestAttempt" + attempt, organ != null);
                }
                Check(organ != null && organ.TryGetComp<CompPrisonerOrgan>()?.HarvestedLocallyFromPrisoner == true,
                    "harvested organ is tagged as local prisoner stock");
                organCredit = OrganStock(map);
                Measure("stock.afterHarvest", organCredit.ToString("F2"));
                Check(organCredit > 0, "harvested organ counts under Warnings");
                organId = organ.thingIDNumber;
                carrierId = doctor.thingIDNumber;
                stage = 1;
                SaveAndLoad("DeterrenceOrganHarvested");
                return;
            }
            if (stage == 1)
            {
                var organ = map.listerThings.AllThings.First(t => t.thingIDNumber == organId);
                double reloaded = OrganStock(map);
                Measure("stock.afterReload", reloaded.ToString("F2"));
                Check(Math.Abs(reloaded - organCredit) < 0.01, "organ keeps counting after save and reload");

                var carrier = map.mapPawns.FreeColonistsSpawned.First(p => p.thingIDNumber == carrierId);
                organ.DeSpawn();
                Check(carrier.inventory.innerContainer.TryAdd(organ), "colonist carries the organ");
                CaravanMaker.MakeCaravan(new[] { carrier }, Faction.OfPlayer, map.Tile, true);
                double away = OrganStock(map);
                Measure("stock.whileAway", away.ToString("F2"));
                Check(away < 0.01, "organ stops counting while the caravan is away");
                stage = 2;
                SaveAndLoad("DeterrenceOrganAway");
                return;
            }
            var caravan = Find.WorldObjects.Caravans.First(c => c.PawnsListForReading.Any(p => p.thingIDNumber == carrierId));
            var held = CaravanInventoryUtility.AllInventoryItems(caravan).First(t => t.thingIDNumber == organId);
            Check(held.TryGetComp<CompPrisonerOrgan>()?.HarvestedLocallyFromPrisoner == true, "organ keeps its tag in a saved caravan");
            CaravanEnterMapUtility.Enter(caravan, map, CaravanEnterMode.Edge, CaravanDropInventoryMode.DoNotDrop);
            double carried = OrganStock(map);
            Measure("stock.carriedHome", carried.ToString("F2"));
            Check(Math.Abs(carried - organCredit) < 0.01, "organ counts again when the caravan returns");
            var returned = map.mapPawns.FreeColonistsSpawned.First(p => p.thingIDNumber == carrierId);
            Check(returned.inventory.innerContainer.TryDrop(held, returned.Position, map, ThingPlaceMode.Near, out _), "colonist drops the organ");
            double dropped = OrganStock(map);
            Measure("stock.dropped", dropped.ToString("F2"));
            Check(Math.Abs(dropped - organCredit) < 0.01, "dropped organ keeps counting");
            GameDataSaveLoader.SaveGame("DeterrenceOrganReturned");
            Finish("SUCCESS");
        }

        private static void SaveAndLoad(string name)
        {
            GameDataSaveLoader.SaveGame(name);
            LongEventHandler.QueueLongEvent(() => GameDataSaveLoader.LoadGame(name), "LoadingLongEvent", false, null);
        }

        // Surface discount: the floor table matches the per-cell lookup it replaced (git af50cc7^).
        private static double OldCount(Map map)
        {
            var floors = new HashSet<TerrainDef>(DefDatabase<TerrainDef>.AllDefsListForReading
                .Where(t => t.smoothedTerrain != null).Select(t => t.smoothedTerrain));
            var walls = new HashSet<ThingDef>(DefDatabase<ThingDef>.AllDefsListForReading
                .Where(t => t.building?.smoothedThing != null).Select(t => t.building.smoothedThing));
            foreach (var def in DefDatabase<ThingDef>.AllDefsListForReading)
                if (def.building?.unsmoothedThing != null) walls.Add(def);
            var values = AccessTools.Field(typeof(WealthWatcher), "cachedTerrainMarketValue").GetValue(null) as float[];
            double FloorValue(TerrainDef terrain)
            {
                if (terrain == null || !floors.Contains(terrain)) return 0;
                return CreditMath.Positive(values != null && terrain.index < values.Length
                    ? values[terrain.index] : terrain.GetStatValueAbstract(StatDefOf.MarketValue));
            }
            double value = 0;
            for (int index = 0; index < map.cellIndices.NumGridCells; index++)
            {
                if (!map.fogGrid.IsFogged(index)) value += FloorValue(map.terrainGrid.TopTerrainAt(index));
                value += FloorValue(map.terrainGrid.FoundationAt(index));
            }
            foreach (var thing in map.listerThings.ThingsInGroup(ThingRequestGroup.BuildingArtificial))
                if (thing.Faction == Faction.OfPlayer && walls.Contains(thing.def))
                    value += CreditMath.Positive(thing.GetStatValue(StatDefOf.MarketValueIgnoreHp));
            value *= 0.5;
            foreach (var pocket in Find.World.pocketMaps)
                if (pocket.HasMap && pocket.sourceMap == map) value += OldCount(pocket.Map);
            return value;
        }

        private static void Surface()
        {
            var map = Find.CurrentMap;
            map.wealthWatcher.ForceRecount();
            Measure("before.new", SurfaceWealth.Count(map).ToString("F4"));
            Measure("before.old", OldCount(map).ToString("F4"));

            // Smooth floors in the open and under fog, and place player-owned smoothed walls.
            var smooth = DefDatabase<TerrainDef>.AllDefsListForReading.Where(t => t.smoothedTerrain != null).ToList();
            int open = 0, fogged = 0;
            foreach (var cell in map.AllCells)
            {
                var top = map.terrainGrid.TerrainAt(cell);
                if (open < 60 && !cell.Fogged(map) && cell.GetEdifice(map) == null && top.smoothedTerrain == null)
                {
                    map.terrainGrid.SetTerrain(cell, smooth[open % smooth.Count].smoothedTerrain);
                    open++;
                }
                else if (fogged < 30 && cell.Fogged(map) && top.smoothedTerrain != null)
                {
                    map.terrainGrid.SetTerrain(cell, top.smoothedTerrain);
                    fogged++;
                }
            }
            var wallDef = DefDatabase<ThingDef>.AllDefsListForReading.First(t => t.building?.unsmoothedThing != null);
            int walls = 0;
            foreach (var cell in GenRadial.RadialCellsAround(map.Center, 20, true))
            {
                if (walls >= 10 || !cell.Standable(map) || cell.GetFirstPawn(map) != null || cell.GetFirstItem(map) != null) continue;
                var wall = GenSpawn.Spawn(ThingMaker.MakeThing(wallDef), cell, map);
                wall.SetFaction(Faction.OfPlayer);
                walls++;
            }
            map.wealthWatcher.ForceRecount();
            Measure("smoothedOpen", open);
            Measure("smoothedFogged", fogged);
            Measure("smoothedWalls", walls + " " + wallDef.defName);

            double now = SurfaceWealth.Count(map), old = OldCount(map);
            Measure("after.new", now.ToString("F4"));
            Measure("after.old", old.ToString("F4"));
            Check(open > 0 && walls > 0 && old > 0, "map holds smoothed floors and walls");
            Check(Math.Abs(now - old) <= 1e-6 * Math.Max(1, old), "floor table count matches the per-cell lookup");

            Settings.SmoothedSurfaceMultiplier = 0.4f;
            Ledger.Refresh();
            double discount = Ledger.SurfaceDiscountFor(map);
            Measure("discount", discount.ToString("F4"));
            Check(Math.Abs(discount - old * 0.6) <= 1e-6 * Math.Max(1, old), "surface discount equals the old count x (1 - multiplier)");
            Finish("SUCCESS");
        }

        // Victories abroad: destroy a faction base, clear a quest outpost and visit an enemy-free site.
        private static int SharesOf(Map map, string sourceKey)
            => Ledger.Entries.Where(e => e.Key == "reputation:violence:" + map.uniqueID).SelectMany(e => e.Shares).Count(s => s.SourceKey == sourceKey);

        private static void CheckShares(List<Map> homes, string sourceKey, int expected, string label)
        {
            foreach (var home in homes) Measure("map" + home.uniqueID + "." + sourceKey, SharesOf(home, sourceKey));
            Check(homes.All(home => SharesOf(home, sourceKey) == expected), label);
        }

        private static void KillHostiles(Map map)
        {
            foreach (var pawn in map.mapPawns.AllPawnsSpawned.Where(p => p.Faction != null && p.Faction.HostileTo(Faction.OfPlayer)).ToList())
                pawn.Kill(null);
        }

        private static bool TickUntil(Func<bool> done, int limit)
        {
            for (int i = 0; i < limit && !done(); i++) Find.TickManager.DoSingleTick();
            return done();
        }

        private static void Victory()
        {
            Prefs.DevMode = true;
            var first = Find.AnyPlayerHomeMap;
            var tile = TileFinder.RandomSettlementTileFor(Faction.OfPlayer, false, null);
            SettleUtility.AddNewHome(tile, Faction.OfPlayer);
            var second = GetOrGenerateMapUtility.GetOrGenerateMap(tile, null, null);
            SpawnColonist(second);
            var homes = Find.Maps.Where(m => m.IsPlayerHome).ToList();
            Measure("homeMaps", string.Join(",", homes.Select(m => m.uniqueID.ToString()).ToArray()));
            Check(homes.Count == 2, "two colonies exist");

            // Faction base: generate its map, defeat the defenders and let the game destroy it.
            var settlement = Find.WorldObjects.Settlements.First(s => s.Faction != null && !s.Faction.IsPlayer
                && s.Faction.def.humanlikeFaction && s.Faction.HostileTo(Faction.OfPlayer));
            var baseMap = GetOrGenerateMapUtility.GetOrGenerateMap(settlement.Tile, null, null);
            SpawnColonist(baseMap);
            int defenders = baseMap.mapPawns.AllPawnsSpawned.Count(p => p.Faction == settlement.Faction);
            Measure("baseDefenders", defenders);
            KillHostiles(baseMap);
            bool byGame = TickUntil(() => settlement.Destroyed, 3000);
            if (!byGame) SettlementDefeatUtility.CheckDefeated(settlement);
            Measure("baseDestroyedByGameTick", byGame);
            Check(defenders > 0 && settlement.Destroyed, "faction base destroyed after its defenders fell");
            CheckShares(homes, "bump:baseDestroyed", 1, "every colony gains Reputation once for the destroyed base");

            // Quest outpost: accept a bandit camp quest, defeat its enemies.
            var sitesBefore = new HashSet<Site>(Find.WorldObjects.Sites);
            var quest = QuestUtility.GenerateQuestAndMakeAvailable(DefDatabase<QuestScriptDef>.GetNamed("OpportunitySite_BanditCamp"), 800);
            quest.Accept(null);
            var outpost = Find.WorldObjects.Sites.FirstOrDefault(s => !sitesBefore.Contains(s));
            Measure("outpostFromQuest", outpost != null);
            if (outpost == null)
            {
                outpost = SiteMaker.MakeSite(DefDatabase<SitePartDef>.GetNamed("Outpost"), TileFinder.RandomSettlementTileFor(Faction.OfPlayer, false, null),
                    Hostile(), true, 800f, null);
                Find.WorldObjects.Add(outpost);
            }
            Measure("outpostParts", string.Join(",", outpost.parts.Select(p => p.def.defName).ToArray()));
            var outpostMap = GetOrGenerateMapUtility.GetOrGenerateMap(outpost.Tile, null, null);
            SpawnColonist(outpostMap);
            int enemies = outpostMap.mapPawns.AllPawnsSpawned.Count(p => p.Faction != null && p.Faction.HostileTo(Faction.OfPlayer));
            Measure("outpostEnemies", enemies);
            KillHostiles(outpostMap);
            var signal = AccessTools.Field(typeof(Site), "allEnemiesDefeatedSignalSent");
            bool cleared = TickUntil(() => (bool)signal.GetValue(outpost), 3000);
            if (!cleared) AccessTools.Method(typeof(Site), "CheckAllEnemiesDefeated").Invoke(outpost, null);
            Measure("outpostClearedByGameTick", cleared);
            Check(enemies > 0 && (bool)signal.GetValue(outpost), "outpost reports all enemies defeated");
            CheckShares(homes, "bump:siteCleared", 1, "every colony gains Reputation once for the cleared outpost");

            // Enemy-free site: visiting it sends the same signal but earns nothing.
            var lump = SiteMaker.MakeSite(DefDatabase<SitePartDef>.GetNamed("PreciousLump"), TileFinder.RandomSettlementTileFor(Faction.OfPlayer, false, null),
                null, true, null, null);
            Find.WorldObjects.Add(lump);
            var lumpMap = GetOrGenerateMapUtility.GetOrGenerateMap(lump.Tile, null, null);
            SpawnColonist(lumpMap);
            int lumpHostiles = lumpMap.mapPawns.AllPawnsSpawned.Count(p => p.Faction != null && p.Faction.HostileTo(Faction.OfPlayer));
            Measure("lumpHostiles", lumpHostiles);
            bool visited = TickUntil(() => (bool)signal.GetValue(lump), 3000);
            if (!visited) AccessTools.Method(typeof(Site), "CheckAllEnemiesDefeated").Invoke(lump, null);
            Measure("lumpSignalByGameTick", visited);
            Check(lumpHostiles == 0 && (bool)signal.GetValue(lump), "enemy-free site sends its all-enemies-defeated signal");
            CheckShares(homes, "bump:siteCleared", 1, "the enemy-free site adds no Reputation");

            // Further ticks never award a victory twice.
            Tick(2500);
            CheckShares(homes, "bump:baseDestroyed", 1, "base Reputation stays at one share after more ticks");
            CheckShares(homes, "bump:siteCleared", 1, "site Reputation stays at one share after more ticks");
            GameDataSaveLoader.SaveGame("DeterrenceVictories");
            Finish("SUCCESS");
        }
    }
}
