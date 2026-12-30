using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Xml.Linq;
using Barotrauma;
using HarmonyLib;

namespace AIC.Components
{
    internal static class RelayTraffic
    {
        // The DLC's EconomyHooks.OnMoneySpentAtLocation converts marks to wealth at 100:1.
        private const int MarksPerWealth = 100;
        private static readonly Identifier WealthId = "wealth".ToIdentifier();
        private static readonly Identifier DebtKey = "aic_currentrelay_tolls_due".ToIdentifier();
        private static ConditionalWeakTable<Mission, object> settledLegs = new();
        private static MethodInfo getData, tryGetResource;
        private static PropertyInfo resources, wallet, owned, amount, minimum;

        internal static void Install(Harmony harmony)
        {
            Type data = AccessTools.TypeByName("HomeAndHarbor.PersistentOutpostData");
            Type manager = AccessTools.TypeByName("HomeAndHarbor.ResourceManager");
            Type resource = AccessTools.TypeByName("HomeAndHarbor.Resource");
            getData = AccessTools.Method(data, "GetPersistentOutpostData", new[] { typeof(Location) });
            tryGetResource = AccessTools.Method(manager, "TryGetResource");
            resources = AccessTools.Property(data, "ResourceManager");
            wallet = AccessTools.Property(data, "OutpostWalletBalance");
            owned = AccessTools.Property(data, "IsPlayerOwned");
            amount = AccessTools.Property(resource, "Amount");
            minimum = AccessTools.Property(resource, "MinAmount");
            settledLegs = new();

            HarmonyMethod Hook(string name) => new HarmonyMethod(typeof(RelayTraffic), name);
            harmony.Patch(AccessTools.Method(typeof(Mission), "ProgressWorld"), prefix: Hook(nameof(BeforeStep)));
            harmony.Patch(AccessTools.Method(typeof(Mission), "GetWorldStepsUntilDestinationReached"), prefix: Hook(nameof(BeforeEta)));
#if CLIENT
            harmony.Patch(AccessTools.Method(typeof(Map), "DrawConnection"), transpiler: Hook(nameof(AddLegTooltip)));
            harmony.Patch(AccessTools.PropertyGetter(typeof(Map.MissionIcon), "TargetPositionBetweenLocations"),
                postfix: Hook(nameof(AfterIconPosition)));
#endif
            harmony.Patch(AccessTools.Method(typeof(Mission), "ApplyActionsOnComplete"), postfix: Hook(nameof(AfterComplete)));
            harmony.Patch(AccessTools.Method(typeof(Mission), "ApplyActionsOnFailure"), postfix: Hook(nameof(AfterFail)));
            harmony.Patch(AccessTools.Method(AccessTools.TypeByName("HomeAndHarbor.EconomyHooks"), "OnProgressWorld"),
                postfix: Hook(nameof(CollectOutstanding)));
        }

        private static bool IsMovingFleet(Mission mission) =>
            mission is SubmarineEncounterMission &&
            mission.Prefab.TimeLimitWorldSteps > 0 &&
            !mission.PathToDestination.IsDefaultOrEmpty &&
            mission.PathToDestination.Length >= 2;

        private static RelayRecord CurrentRelay(Mission mission) =>
            mission.Locations is { Length: >= 2 } endpoints && endpoints[1] != null
                ? RelayCampaign.Find(endpoints[0]?.GetConnection(endpoints[1])) : null;

        // A shift starts at the map's committed step. Construction that finishes during this
        // round only accelerates shifts starting at or after the commissioning boundary.
        internal static float SpeedAt(RelayRecord relay, int step, Mission mission)
        {
            if (relay == null || (!relay.Active && relay.ActiveFromStep == 0) || step < relay.ActiveFromStep) return 1f;
            var upgrade = relay.UpgradeAtStep(step);
            return upgrade == RelayUpgrade.Armed && NativeFleetDamage.HostileTraffic(mission)
                ? .5f : RelayUpgrades.Speed(upgrade);
        }

        private static int LegShifts(RelayRecord relay, int step, float distance, Mission mission)
        {
            if (distance <= 0f) return 0;
            if (relay == null || (!relay.Active && relay.ActiveFromStep == 0)) return (int)Math.Ceiling(distance);
            int shifts = Math.Clamp(relay.ActiveFromStep - step, 0, (int)Math.Ceiling(distance));
            distance -= shifts;
            while (distance > 0 && relay.PriorUpgrades.ContainsKey(step + shifts))
            {
                distance -= SpeedAt(relay, step + shifts, mission);
                shifts++;
            }
            return distance <= 0 ? shifts : shifts + (int)Math.Ceiling(distance / SpeedAt(relay, step + shifts, mission));
        }

        private static int ConsumeShift(Map map, Mission mission, RelayRecord relay, int remaining)
        {
            float fraction = NativeFleetDamage.Fraction(map, mission);
            float distance = Math.Min(remaining, fraction + SpeedAt(relay, map.WorldStepCount, mission));
            int whole = (int)distance;
            if (distance - whole != fraction)
            {
                NativeFleetDamage.SetFraction(map, mission, distance > whole);
                FleetCampaign.Changed();
            }
            return whole;
        }

        private static bool BeforeStep(Mission __instance, bool __0)
        {
            if (GameMain.NetworkMember?.IsClient == true || __instance.Completed || __instance.Failed) return true;
            // A short forward transition grants a whole step even if the live clock never ticked.
            // Test the unmodified interval first. Completed raids exit vanilla ProgressWorld early.
            if (__instance is SubmarineEncounterMission raid && RelayCampaign.Map is Map world)
            {
                if (!NativeFleetDamage.BeginNativeStep(world, raid)) return false;
                // Map passes progressExpiry=false for the round location and played missions.
                if (__0 && NativeFleetDamage.ResolveRemoteDefense(world, raid)) return false;
                if (FleetCampaign.UncommittedSteps(world) == 0) NativeFleetDamage.Crossings(world, raid, 1);
                if (__instance.Completed) return true;
            }
            if (IsMovingFleet(__instance) && RelayCampaign.Map is Map map)
            {
                int remaining = __instance.Prefab.TimeLimitWorldSteps - __instance.WorldStepsSinceUnlocked;
                // Vanilla unconditionally adds one before checking expiry/arrival.
                // Cancel that increment on the first half, including the final unit.
                if (remaining > 0)
                    __instance.WorldStepsSinceUnlocked += ConsumeShift(map, __instance, CurrentRelay(__instance), remaining) - 1;
            }
            NativeFleetDamage.Advance(__instance);
            return true;
        }

        private static bool BeforeEta(Mission __instance, ref int? __result)
        {
            var map = RelayCampaign.Map;
            if (map == null || !IsMovingFleet(__instance)) return true;
            var path = __instance.PathToDestination;
            int duration = __instance.Prefab.TimeLimitWorldSteps;
            int remaining = Math.Max(0, duration - __instance.WorldStepsSinceUnlocked);
            // Map.DrawConnection subtracts uncommitted whole shifts from this ETA itself.
            int step = map.WorldStepCount;
            int eta = LegShifts(CurrentRelay(__instance), step, remaining - NativeFleetDamage.Fraction(map, __instance), __instance);
            int end = __instance.Locations is { Length: >= 2 } endpoints ? path.IndexOf(endpoints[1]) : -1;
            if (end >= 0 && __instance.MorePathToDestinationRemaining)
            {
                for (int i = end + 1; i < path.Length; i++)
                {
                    var relay = RelayCampaign.Find(path[i - 1].GetConnection(path[i]));
                    eta += LegShifts(relay, step + eta, duration, __instance);
                }
            }
            __result = eta;
            return false;
        }

#if CLIENT
        private static void AfterIconPosition(Map.MissionIcon __instance, ref float __result)
        {
            Mission mission = __instance.Mission;
            if (!IsMovingFleet(mission) || RelayCampaign.Map is not Map map) return;
            int elapsed = CampaignMode.GetElapsedWholeWorldStepsInCurrentRound();
            var relay = CurrentRelay(mission);
            float progress = mission.WorldStepsSinceUnlocked + NativeFleetDamage.Fraction(map, mission);
            for (int i = 0; i < elapsed; i++) progress += SpeedAt(relay, map.WorldStepCount + i, mission);
            __result = Math.Clamp(progress / mission.Prefab.TimeLimitWorldSteps, 0f, 1f);
        }

        // Attach this leg's ETA to the mission tooltip that DrawConnection actually passes to RichString.Rich.
        private static IEnumerable<CodeInstruction> AddLegTooltip(IEnumerable<CodeInstruction> instructions)
        {
            var code = instructions.ToList();
            var getter = AccessTools.Method(typeof(Mission), "GetWorldStepsUntilDestinationReached");
            int eta = code.FindIndex(i => i.Calls(getter));
            int rich = code.FindIndex(eta + 1, i => i.operand is MethodInfo m &&
                m.DeclaringType == typeof(RichString) && m.Name == nameof(RichString.Rich));
            if (eta < 1 || rich < 2 || !code[eta - 1].IsLdloc() || code[rich - 1].opcode != OpCodes.Ldnull)
                throw new InvalidOperationException("Fleet arrival tooltip layout has changed.");
            code.InsertRange(rich - 1, new[] { new CodeInstruction(code[eta - 1].opcode, code[eta - 1].operand),
                new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(RelayTraffic), nameof(AppendLegEta))) });
            return code;
        }

        private static LocalizedString AppendLegEta(LocalizedString tooltip, Mission mission)
        {
            if (!IsMovingFleet(mission) || !mission.Prefab.ShowArrivalTime || RelayCampaign.Map == null) return tooltip;
            var relay = CurrentRelay(mission);
            if (relay?.Active != true) return tooltip;
            int step = RelayCampaign.Map.WorldStepCount;
            int elapsed = CampaignMode.GetElapsedWholeWorldStepsInCurrentRound();
            int remaining = Math.Max(0, mission.Prefab.TimeLimitWorldSteps - mission.WorldStepsSinceUnlocked);
            int shifts = Math.Max(0, LegShifts(relay, step, remaining - NativeFleetDamage.Fraction(RelayCampaign.Map, mission), mission) - elapsed);
            return tooltip + "\n" + TextManager.GetWithVariables("aic.relay.legarrival",
                ("[speed]", SpeedAt(relay, step + elapsed, mission).ToString("0.#")), ("[shifts]", shifts.ToString()));
        }
#endif

        // "Failure" for a coalition convoy means the player did not destroy it. Follow the
        // prefab's actual continue-path condition for both the last leg and intermediate ones.
        private static void AfterComplete(Mission __instance) => OnArrival(__instance, MissionPrefab.CompletionCondition.OnlyWhenCompleted);
        private static void AfterFail(Mission __instance) => OnArrival(__instance, MissionPrefab.CompletionCondition.OnlyWhenFailed);

        private static void OnArrival(Mission mission, MissionPrefab.CompletionCondition outcome)
        {
            if (GameMain.NetworkMember?.IsClient == true || !IsMovingFleet(mission) || mission.OriginLocation == null ||
                settledLegs.TryGetValue(mission, out _)) return;
            var condition = mission.Prefab.ContinuePathCondition;
            if (condition != MissionPrefab.CompletionCondition.Always && condition != outcome) return;
            var campaign = GameMain.GameSession?.Campaign;
            var relay = CurrentRelay(mission);
            if (campaign == null || relay?.Active != true || campaign.Map.WorldStepCount < relay.ActiveFromStep) return;
            int payer = mission.OriginLocation.LocationIndex;
            if (payer < 0 || payer >= campaign.Map.Locations.Count) return;
            settledLegs.Add(mission, new object());
            int ownerIndex = relay.Home;
            var debts = ReadDebts(campaign);
            var account = debts.Elements("due").FirstOrDefault(e => (int)e.Attribute("from") == payer && (int)e.Attribute("to") == relay.Home);
            bool playerOwnedBoth = (uint)ownerIndex < campaign.Map.Locations.Count &&
                getData.Invoke(null, new object[] { campaign.Map.Locations[payer] }) is object payerData &&
                getData.Invoke(null, new object[] { campaign.Map.Locations[ownerIndex] }) is object ownerData &&
                (bool)owned.GetValue(payerData) && (bool)owned.GetValue(ownerData);
            if (payer == relay.Home || playerOwnedBoth)
            {
                account?.Remove();
                SaveDebts(campaign, debts);
                return;
            }
            if (account == null)
            {
                account = new XElement("due", new XAttribute("from", payer), new XAttribute("to", relay.Home));
                debts.Add(account);
            }
            int toll = RelayUpgrades.Toll(relay.UpgradeAtStep(campaign.Map.WorldStepCount));
            account.SetAttributeValue("marks", ((long?)account.Attribute("marks") ?? 0L) + toll);
            Settle(campaign, account);
            SaveDebts(campaign, debts);
        }

        private static XElement ReadDebts(CampaignMode campaign)
        {
            string value = campaign.CampaignMetadata.GetString(DebtKey, "");
            return string.IsNullOrEmpty(value) ? new XElement("tolls") : XElement.Parse(value);
        }

        private static void SaveDebts(CampaignMode campaign, XElement debts)
        {
            if (debts.HasElements) campaign.CampaignMetadata.SetValue(DebtKey, debts.ToString(SaveOptions.DisableFormatting));
            else campaign.CampaignMetadata.RemoveValue(DebtKey);
        }

        private static void CollectOutstanding(Map __0, CampaignMode __1)
        {
            if (GameMain.NetworkMember?.IsClient == true || !__1.CampaignMetadata.HasKey(DebtKey)) return;
            var debts = ReadDebts(__1);
            foreach (var account in debts.Elements("due").ToArray()) Settle(__1, account);
            SaveDebts(__1, debts);
        }

        private static void Settle(CampaignMode campaign, XElement account)
        {
            int from = (int)account.Attribute("from"), to = (int)account.Attribute("to");
            var locations = campaign.Map.Locations;
            if ((uint)from >= locations.Count || (uint)to >= locations.Count) return;
            object payer = getData.Invoke(null, new object[] { locations[from] });
            object owner = getData.Invoke(null, new object[] { locations[to] });
            if (payer == null || owner == null) return;
            if (from == to || (bool)owned.GetValue(payer) && (bool)owned.GetValue(owner))
            {
                account.Remove();
                return;
            }
            long due = (long)account.Attribute("marks");
            int balance = (int)wallet.GetValue(owner);
            int transfer = (int)Math.Min(due, int.MaxValue / 2 - balance);
            if (transfer <= 0) return;
            if ((bool)owned.GetValue(payer))
            {
                int funds = (int)wallet.GetValue(payer);
                transfer = Math.Min(transfer, funds);
                if (transfer <= 0) return;
                wallet.SetValue(payer, funds - transfer);
            }
            else
            {
                var args = new object[] { WealthId, null };
                object manager = resources.GetValue(payer);
                if (manager == null || !(bool)tryGetResource.Invoke(manager, args)) return;
                object wealth = args[1];
                float funds = (float)amount.GetValue(wealth);
                float available = Math.Max(0f, funds - (float)minimum.GetValue(wealth));
                transfer = Math.Min(transfer, (int)Math.Floor(available * MarksPerWealth));
                if (transfer <= 0) return;
                amount.SetValue(wealth, funds - transfer / (float)MarksPerWealth);
            }
            wallet.SetValue(owner, balance + transfer);
            if (due == transfer) account.Remove();
            else account.SetAttributeValue("marks", due - transfer);
        }
    }
}
