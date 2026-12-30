using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using HarmonyLib;

namespace AIC.Components
{
    internal static partial class FleetCampaign
    {
#if CLIENT
        private static readonly Func<Map, Location, bool> InFog =
            AccessTools.MethodDelegate<Func<Map, Location, bool>>(AccessTools.Method(typeof(Map), "IsInFogOfWar"));
        private static readonly AccessTools.FieldRef<Map, bool[,]> FogTiles =
            AccessTools.FieldRefAccess<Map, bool[,]>("tileDiscovered");
#endif

        internal static bool VisibleOnMap(Location location)
        {
            if (location == null || RelayCampaign.Map is not Map map) return false;
            if (location.Discovered) return true;
#if CLIENT
            return FogTiles(map) != null && !InFog(map, location);
#else
            // DedicatedServer has no tileDiscovered. Reconstruct vanilla RemoveFogOfWar:
            // visits reveal a quarter-tile radius around the port and its immediate neighbors.
            const float tile = 512f;
            int x = (int)MathF.Floor(location.MapPosition.X / tile);
            int y = (int)MathF.Floor(location.MapPosition.Y / tile);
            bool Reveals(Location site)
            {
                var p = site.MapPosition / tile;
                return p.X >= x - .25f && p.X < x + 1.25f && p.Y >= y - .25f && p.Y < y + 1.25f;
            }
            registries.TryGetValue(map, out var state);
            foreach (var site in map.Locations)
            {
                if (site.Visited || site == map.StartLocation || site == map.CurrentLocation)
                {
                    if (Reveals(site)) return true;
                    foreach (var link in site.Connections)
                        if (link.OtherLocation(site) is Location neighbor && Reveals(neighbor)) return true;
                }
                else if (state?.Surveyed.Contains(site.LocationIndex) == true && Reveals(site)) return true;
            }
            return false;
#endif
        }

        internal static bool VisibleRoute(Location a, Location b) => VisibleOnMap(a) || VisibleOnMap(b);

        private static string MarketBiome(FleetRecord ship) => ship.Merchant ? ship.TradeBiome : "";
        private static bool Controlled(FleetRecord ship) => ship != null && (ship.PlayerOwned || FleetCommandContracts.Hired(ship));
        private static Location PositionAfterLeg(FleetRecord ship) => RelayCampaign.At(ship.Port >= 0 ? ship.Port : ship.To);

        internal static bool TrySetMode(FleetRecord ship, FleetMode mode)
        {
            if (GameMain.NetworkMember?.IsClient == true || !Controlled(ship) || !Enum.IsDefined(typeof(FleetMode), mode) ||
                (mode == FleetMode.Explore && (ship.Merchant || !ship.PlayerOwned))) return false;
            if (ship.Mode == mode) return true;
            ReleaseOrder(ship);
            ship.Mode = mode;
            Changed();
            return true;
        }

        internal static bool TrySetTradeBiome(FleetRecord ship, string biome)
        {
            if (GameMain.NetworkMember?.IsClient == true || ship?.PlayerOwned != true || !ship.Merchant ||
                string.IsNullOrWhiteSpace(biome) || RelayCampaign.Map is not Map map) return false;
            if (!map.Locations.Any(p => VisibleOnMap(p) && SafePort(p) && p.Biome?.Identifier.Value == biome)) return false;
            ship.TradeBiome = biome;
            ReleaseOrder(ship);
            Changed();
            return true;
        }

        private static string ValidateOrder(FleetRecord ship, FleetOrder order, int location = -1, int other = -1,
            string targetShip = null, bool checkTravelFunds = true)
        {
            if (!Controlled(ship)) return "denied";
            if (order == FleetOrder.None) return null;
            if (RelayCampaign.Map is not Map map || PositionAfterLeg(ship) is not Location origin) return "position";
            var target = RelayCampaign.At(location);
            var neighbor = RelayCampaign.At(other);
            if (order == FleetOrder.Intercept)
            {
                var raid = NativeFleetDamage.TargetRaid(map, targetShip);
                if (ship.Merchant || ship.Damage.Immobilized || ship.CrewLossMask == 15) return "disabledship";
                if (raid == null || raid.Locations[1] != target) return "raidgone";
                var edge = raid.Locations[0].GetConnection(target);
                if (FleetCommandContracts.Hired(ship) && FleetCommandContracts.Strength(ship) * 2 <
                    FleetCommandContracts.RaidStrength(raid, edge, NativeFleetDamage.Get(raid))) return "contractrisk";
                return origin == target || CommandRoutes(ship, origin, checkTravelFunds).ContainsKey(target) ||
                    (ship.Port < 0 && Connection(map,ship.From,ship.To) == edge) ? null : "noroute";
            }
            if (order == FleetOrder.Follow)
            {
                var leader = Find(targetShip);
                if (leader == null || leader == ship || leader.CrewLossMask == 15 || leader.Order == FleetOrder.Follow ||
                    (leader.EscortId.Length > 0 && leader.EscortId != ship.Id) || leader.Job == FleetJob.Escort ||
                    ship.EscortId.Length > 0 || ship.Merchant) return "escortbusy";
                target = PositionAfterLeg(leader);
            }
            else if (order == FleetOrder.Assist)
            {
                var leader = Find(targetShip);
                if (leader == null || leader == ship || leader.Damage.Worst == 0 && leader.Activity != FleetActivity.Distress ||
                    leader.CrewLossMask == 15 || ship.Merchant) return "noassist";
                if (leader.Port >= 0)
                {
                    target = RelayCampaign.At(leader.Port);
                    neighbor = null;
                }
                else
                {
                    target = RelayCampaign.At(leader.From);
                    neighbor = RelayCampaign.At(leader.To);
                    if (target == null || neighbor == null || Connection(map, leader.From, leader.To) == null) return "targetgone";
                }
            }
            else if (order == FleetOrder.Salvage)
            {
                var wreck = FleetWrecks.Active(map).FirstOrDefault(candidate => candidate.Id == targetShip);
                if (wreck == null || wreck.Value <= 0) return "targetgone";
                if (ship.Occupied >= ship.Capacity) return "fullhold";
                var route = map.Connections.FirstOrDefault(connection => connection.LevelData?.Seed == wreck.Route);
                if (route == null || route.Locked) return "targetgone";
                var a = route.Locations[0];
                var b = route.Locations[1];
                if (target != a && target != b || neighbor != a && neighbor != b || target == neighbor) return "targetgone";
                if (route.OtherLocation(target) != neighbor) return "targetgone";
            }
            if (target == null) return "targetgone";
            // Native DrawConnection draws a lane when either end is visible.
            bool edgeOrder = order is FleetOrder.RepairBeacon or FleetOrder.PatrolRelay or FleetOrder.Salvage ||
                order == FleetOrder.Assist && neighbor != null;
            bool visible = edgeOrder ? VisibleRoute(target, neighbor) : VisibleOnMap(target);
            if (order == FleetOrder.Follow && Find(targetShip) is { Port: < 0 } moving)
                visible = VisibleRoute(RelayCampaign.At(moving.From), target);
            if (!visible) return "unknownport";
            if (target.IsRadiated()) return "radiated";
            if (!FleetCommandContracts.Accepts(ship, order, target, neighbor)) return "contractrisk";
            if (edgeOrder && (neighbor == null || neighbor == target)) return "targetgone";
            var connection = neighbor == null ? null : target.GetConnection(neighbor);
            if (order == FleetOrder.RepairBeacon && BeaconReserved(connection, ship)) return "jobtaken";
            if (order == FleetOrder.Work)
            {
                string required = string.IsNullOrEmpty(targetShip) ? null : targetShip;
                bool continuing = ship.Order == FleetOrder.Work && ship.OrderLocation == target.LocationIndex &&
                    ship.OrderShip == (targetShip ?? "");
                // A standing order can be placed before the next job appears.
                if (StationJobAvailability(ship, target, out _, required, continuing) is string refusal &&
                    !(required == null && refusal == "nojob")) return refusal;
                if (StationApproach(ship, target, out int shifts, out int expenses) is string blocked) return blocked;
                if (FleetCommandContracts.Hired(ship) && ship.ContractShifts < shifts + 2) return "jobterm";
                return null;
            }
            bool available = order switch
            {
                FleetOrder.Move or FleetOrder.Follow => true,
                FleetOrder.Guard => SafePort(target),
                FleetOrder.RepairPort => SafePort(target) && FleetMarkets.CanRepair(ship, target),
                FleetOrder.PatrolRelay => RelayCampaign.Find(connection)?.Active == true,
                FleetOrder.RepairBeacon => NeedsRepair(connection),
                FleetOrder.Salvage => targetShip != null && FleetWrecks.OnRoute(connection).Any(w => w.Id == targetShip && w.Value > 0),
                FleetOrder.Assist => Find(targetShip) is FleetRecord helperTarget &&
                    (helperTarget.Damage.Worst > 0 || helperTarget.Activity == FleetActivity.Distress),
                _ => false
            };
            if (!available) return order switch
            {
                FleetOrder.Guard => "unsafeport",
                FleetOrder.RepairPort => "norepair",
                FleetOrder.PatrolRelay or FleetOrder.RepairBeacon => "relaystate",
                _ => "targetgone"
            };
            if (edgeOrder && (connection == null || connection.Locked)) return "noroute";
            if (target == origin || edgeOrder && neighbor == origin) return null;
            var routes = CommandRoutes(ship, origin, checkTravelFunds);
            return routes.ContainsKey(target) || edgeOrder && routes.ContainsKey(neighbor) ? null : "noroute";
        }

        internal static string OrderError(FleetRecord ship, FleetOrder order, int location, int other, string targetShip)
        {
            string error = ValidateOrder(ship, order, location, other, targetShip);
            if (error == "noroute" && ValidateOrder(ship, order, location, other, targetShip, false) == null)
                return "shipfunds";
            return error;
        }

        internal static string TryOrder(FleetRecord ship, FleetOrder order, int location, int other, string targetShip)
        {
            if (GameMain.NetworkMember?.IsClient == true) return "denied";
            string error = OrderError(ship, order, location, other, targetShip);
            if (error != null) return error;
            if (order == FleetOrder.Intercept)
                targetShip = NativeFleetDamage.InterceptIdentity(RelayCampaign.Map, targetShip);
            if (ship.Mode == FleetMode.Command && ship.Order == order && ship.OrderLocation == location &&
                ship.OrderOther == other && ship.OrderShip == (targetShip ?? "")) return "ordered";
            Location workPort = null;
            int travelBudget = 0;
            int heldWorkBudget = 0;
            bool keepWorkReserve = false;
            if (order == FleetOrder.Work)
            {
                workPort = RelayCampaign.At(location);
                string routeError = StationApproach(ship, workPort, out _, out travelBudget);
                if (routeError != null) return routeError;
                keepWorkReserve = ship.Order == FleetOrder.Work && ship.OrderLocation == location;
                int previousBudget = keepWorkReserve ? ship.WorkTravelBudget : 0;
                heldWorkBudget = keepWorkReserve ? Math.Max(previousBudget, travelBudget) : travelBudget;
                int additionalBudget = heldWorkBudget - previousBudget;
                if (!FleetMarkets.ReserveContractFunds(workPort, additionalBudget)) return "jobfunds";
                if (keepWorkReserve) ship.WorkTravelBudget = 0;
            }
            ReleaseOrder(ship);
            if (order == FleetOrder.Work)
            {
                ship.WorkTravelBudget = heldWorkBudget;
                ship.WorkTravelExpenses = 0;
                ship.WorkTravelFunded = 0;
            }
            ship.Mode = FleetMode.Command;
            ship.Order = order;
            ship.OrderLocation = location;
            ship.OrderOther = other;
            ship.OrderShip = targetShip ?? "";
            if (order == FleetOrder.Work) ship.DispatchResult = "";
            if (order == FleetOrder.Intercept)
                NativeFleetDamage.AimIntercept(RelayCampaign.Map, ship, NativeFleetDamage.TargetRaid(RelayCampaign.Map, ship.OrderShip));
            Changed();
            return "ordered";
        }

        internal static void ReleaseOrder(FleetRecord ship)
        {
            bool returnFromWorksite = ship.Port < 0 && ship.LaneWorkAtMidpoint &&
                ship.Activity is FleetActivity.Working or FleetActivity.Holding;
            FinishDispatch(ship, "jobcancelled");
            RefundWorkTravelBudget(ship);
            if (EscortPartner(ship) is FleetRecord partner)
            {
                var carrier = ship.Job == FleetJob.Escort ? partner : ship;
                EndEscort(carrier, carrier == ship ? partner : ship);
            }
            ship.Mode = FleetMode.Free;
            ship.Order = FleetOrder.None;
            ship.OrderLocation = ship.OrderOther = -1;
            ship.OrderShip = ship.WorkMission = ship.Target = "";
            ship.WorkTravelExpenses = 0;
            ship.WorkTravelFunded = 0;
            ship.BeaconWorkReady = false;
            ship.Job = FleetJob.None;
            ship.Destination = -1;
            if (returnFromWorksite) FleetCampaign.ReturnFromLaneWorksite(ship);
            else
            {
                if (ship.LaneWorkAtMidpoint && ship.Activity == FleetActivity.Sailing)
                    FleetCampaign.ContinueLaneCrossing(ship);
                else ship.LaneWorkAtMidpoint = false;
                if (ship.Port >= 0) ship.Wait(FleetActivity.Signing, 1);
                else if (ship.Activity != FleetActivity.Distress && ship.Activity != FleetActivity.Sailing)
                    ship.Wait(FleetActivity.Sailing, 1);
            }
        }

        private static Dictionary<Location, Passage> CommandRoutes(FleetRecord ship, Location origin,
            bool checkTravelFunds = true, bool exploring = false)
        {
            int funds = int.MaxValue;
            if (checkTravelFunds)
                funds = (int)Math.Min(int.MaxValue, (long)ship.Wallet + AvailableTravelBudget(ship));
            return Routes(origin, funds, ship.Damage.PassageMultiplier,
                commanded: true, frontier: exploring, ship: ship);
        }

        private static Location ApproachEdge(Location here, Dictionary<Location, Passage> routes, int a, int b)
        {
            var first = RelayCampaign.At(a);
            var second = RelayCampaign.At(b);
            if (here == first) return second;
            if (here == second) return first;
            return second != null && routes.TryGetValue(second, out var viaSecond) &&
                (first == null || !routes.TryGetValue(first, out var viaFirst) || viaSecond.Cost < viaFirst.Cost)
                ? second : first;
        }

        private static Location OrderDestination(FleetRecord ship, Location here, Dictionary<Location, Passage> routes)
        {
            if (ship.Dispatch != null) return RelayCampaign.At(ship.Destination);
            if (ship.Mode == FleetMode.Explore)
                return routes.Where(p => !p.Key.Discovered &&
                        !Ships.Any(s => s != ship && s.Mode == FleetMode.Explore && s.Destination == p.Key.LocationIndex))
                    .OrderBy(p => p.Value.Cost).ThenBy(p => p.Key.LocationIndex).Select(p => p.Key).FirstOrDefault();
            if (ship.Order == FleetOrder.Follow)
                return Find(ship.OrderShip) is FleetRecord leader ? PositionAfterLeg(leader) : null;
            if (ship.Order == FleetOrder.Assist && Find(ship.OrderShip) is FleetRecord assisted)
            {
                if (assisted.Port >= 0) return RelayCampaign.At(assisted.Port);
                return ApproachEdge(here, routes, assisted.From, assisted.To);
            }
            if (ship.Order == FleetOrder.Salvage && ship.OrderShip.Length == 0)
                return RelayCampaign.At(ship.OrderLocation);
            if (ship.Order == FleetOrder.Intercept)
            {
                var raid = NativeFleetDamage.TargetRaid(RelayCampaign.Map, ship.OrderShip);
                if (raid == null || !NativeFleetDamage.EligibleTarget(raid)) return null;
                // Sail out from the downstream end to meet the incoming ship.
                return NativeFleetDamage.Rendezvous(RelayCampaign.Map, raid, here);
            }
            if (ship.Order == FleetOrder.None) return null;
            if (ship.Order is FleetOrder.RepairBeacon or FleetOrder.PatrolRelay or FleetOrder.Salvage)
            {
                return ApproachEdge(here, routes, ship.OrderLocation, ship.OrderOther);
            }
            return RelayCampaign.At(ship.OrderLocation);
        }

        internal static IReadOnlyList<LocationConnection> OrderRoute(FleetRecord ship)
        {
            var path = new List<LocationConnection>();
            if (ship == null || PositionAfterLeg(ship) is not Location origin) return path;
            bool localMarket = ship.Merchant && origin.Biome?.Identifier.Value == ship.TradeBiome;
            var routes = ship.Directed ? CommandRoutes(ship, origin, exploring: ship.Mode == FleetMode.Explore) :
                Routes(origin, ship.Wallet, ship.Damage.PassageMultiplier, localMarket ? ship.TradeBiome : "",
                    commanded: true, ship: ship);
            var target = ship.Directed ? OrderDestination(ship, origin, routes) : RelayCampaign.At(ship.Destination);
            var assignedEdge = Connection(RelayCampaign.Map, ship.OrderLocation, ship.OrderOther);
            if (assignedEdge != null && (ship.Order is FleetOrder.RepairBeacon or FleetOrder.PatrolRelay or FleetOrder.Salvage) &&
                assignedEdge == origin.GetConnection(target))
                path.Add(assignedEdge);
            else while (target != null && routes.TryGetValue(target, out var step))
            {
                path.Add(step.Previous.GetConnection(target));
                target = step.Previous;
            }
            path.Reverse();
            if (ship.Dispatch is { Service: StationService.Freight } offer && !ship.Collected &&
                RelayCampaign.At(offer.Start) is Location supplier && (origin == supplier || routes.ContainsKey(supplier)) &&
                Connection(RelayCampaign.Map, offer.Start, offer.End) is LocationConnection delivery)
                path.Add(delivery);
            return path;
        }

        private static void LandDirected(FleetRecord ship, Location port)
        {
            ship.Port = ship.From = port.LocationIndex;
            ship.To = -1;
            ship.Job = FleetJob.None;
            ship.Wait(FleetActivity.Holding, 1);
            if (SafePort(port))
            {
                FleetMarkets.ProvisionVisitors(ship, port);
                FleetMarkets.Provision(ship, port);
            }
        }

        private static void DirectedShift(Map map, FleetRecord ship, Location port)
        {
            if (ship.Damage.Worst > 0 && SafePort(port) && FleetMarkets.CanRepair(ship, port))
                FleetMarkets.Repair(ship, port);
            if (ship.Mode == FleetMode.Command && ship.Order == FleetOrder.RepairPort &&
                ship.OrderLocation == port.LocationIndex &&
                (ship.Damage.Worst == 0 || !FleetMarkets.CanRepair(ship, port)))
            {
                ship.Order = FleetOrder.None;
                ship.OrderLocation = ship.OrderOther = -1;
                ship.Wait(FleetActivity.Holding, 1);
                return;
            }
            if (ship.Order == FleetOrder.Work && ship.OrderShip.Length > 0 && ship.OrderLocation != port.LocationIndex &&
                OrderError(ship, FleetOrder.Work, ship.OrderLocation, -1, ship.OrderShip) is string reason)
            {
                // A single assignment should not tie up a vessel at a closed
                // route or send it on another leg once the player has finished.
                EndAssignment(ship, reason);
                return;
            }
            if (ship.Damage.Immobilized || ship.CrewLossMask == 15) return;
            if (ship.Mode == FleetMode.Command && ship.OrderLocation == port.LocationIndex && ship.Order == FleetOrder.Work)
            {
                WorkAtStation(map, ship, port);
                return;
            }
            if (ship.Mode == FleetMode.Command && ship.Order == FleetOrder.Assist &&
                Find(ship.OrderShip) is FleetRecord assisted)
            {
                if (assisted.Activity == FleetActivity.Distress && ship.Job == FleetJob.Rescue &&
                    ship.Activity == FleetActivity.Working)
                {
                    if (--ship.Remaining <= 0)
                    {
                        var rescueRoute = Connection(map, ship.JobStart, ship.JobEnd);
                        if (rescueRoute != null && CompleteRescue(map, ship, rescueRoute))
                        {
                            ship.Job = FleetJob.None;
                            ship.Target = "";
                            ship.Order = FleetOrder.None;
                            ship.OrderShip = "";
                            ship.Wait(FleetActivity.Holding, 1);
                        }
                        else ship.Wait(FleetActivity.Working, 1);
                    }
                    return;
                }
                if (assisted.Activity == FleetActivity.Distress && ship.Port >= 0)
                {
                    var distressRoute = Connection(map, assisted.From, assisted.To);
                    if (distressRoute != null && (ship.Port == assisted.From || ship.Port == assisted.To))
                    {
                        var opposite = distressRoute.OtherLocation(port);
                        ship.JobStart = port.LocationIndex;
                        ship.JobEnd = opposite.LocationIndex;
                        ship.Job = FleetJob.Rescue;
                        ship.Target = assisted.Id + "/" + assisted.DistressSerial;
                        if (SailToLaneWorksite(ship, port, opposite)) ship.PreviousPort = port.LocationIndex;
                        return;
                    }
                }
                bool onAssistedRoute = ship.Port < 0 && assisted.Port < 0 &&
                    Connection(map, ship.From, ship.To) == Connection(map, assisted.From, assisted.To);
                bool besideAssistedRoute = assisted.Port < 0 && (ship.Port == assisted.From || ship.Port == assisted.To);
                if (assisted.Port == ship.Port && assisted.Activity != FleetActivity.Distress || onAssistedRoute || besideAssistedRoute)
                {
                    bool repaired = assisted.Damage.AssistRepair(ship);
                    if (!repaired || assisted.Damage.Worst == 0)
                    {
                        ship.Order = FleetOrder.None;
                        ship.OrderShip = "";
                    }
                    ship.Wait(FleetActivity.Holding, 1);
                    return;
                }
            }
            var other = RelayCampaign.At(ship.OrderOther);
            if (ship.Mode == FleetMode.Command && ship.Order is (FleetOrder.RepairBeacon or FleetOrder.PatrolRelay or FleetOrder.Salvage))
            {
                var route = other?.GetConnection(RelayCampaign.At(ship.OrderLocation));
                bool returningFromSalvage = ship.Order == FleetOrder.Salvage && ship.OrderShip.Length == 0;
                if ((ship.Order == FleetOrder.RepairBeacon && !NeedsRepair(route)) ||
                    (ship.Order == FleetOrder.PatrolRelay && RelayCampaign.Find(route)?.Active != true) ||
                    (ship.Order == FleetOrder.Salvage && !returningFromSalvage &&
                     !FleetWrecks.OnRoute(route).Any(w => w.Id == ship.OrderShip && w.Value > 0)))
                { ship.Order = FleetOrder.None; return; }
                if (ship.Order == FleetOrder.RepairBeacon && ship.BeaconWorkReady)
                {
                    if (ship.Activity != FleetActivity.Working) ship.Wait(FleetActivity.Working, 2);
                    if (--ship.Remaining == 0)
                    {
                        route.LevelData.IsBeaconActive = true;
                        ship.BeaconWorkReady = false;
                        MarkMapChanged();
                        ship.Order = FleetOrder.None;
                        ship.Wait(FleetActivity.Holding, 1);
                    }
                    return;
                }
                if (ship.Order == FleetOrder.Salvage && ship.BeaconWorkReady && !returningFromSalvage)
                {
                    if (ship.Activity != FleetActivity.Working) ship.Wait(FleetActivity.Working, 2);
                    if (--ship.Remaining == 0)
                    {
                        var wreck = FleetWrecks.OnRoute(route).FirstOrDefault(w => w.Id == ship.OrderShip);
                        if (wreck != null) FleetWrecks.Lift(ship, wreck, Math.Min(wreck.Value, 1200));
                        ship.BeaconWorkReady = false;
                        MarkMapChanged();
                        var salvagePort = SafePort(port) ? port : CommandRoutes(ship, port).Where(pair => SafePort(pair.Key))
                            .OrderBy(pair => pair.Value.Cost).ThenBy(pair => pair.Key.LocationIndex)
                            .Select(pair => pair.Key).FirstOrDefault();
                        if (salvagePort == null)
                        {
                            ship.Order = FleetOrder.None;
                            ship.OrderShip = "";
                        }
                        else if (salvagePort == port)
                        {
                            ship.Order = FleetOrder.None;
                            ship.OrderShip = "";
                            FleetMarkets.Sell(ship, port);
                        }
                        else
                        {
                            ship.OrderLocation = salvagePort.LocationIndex;
                            ship.OrderOther = -1;
                            ship.OrderShip = "";
                        }
                        ship.Wait(FleetActivity.Holding, 1);
                    }
                    return;
                }
                if (returningFromSalvage && ship.OrderLocation == port.LocationIndex)
                {
                    FleetMarkets.Sell(ship, port);
                    ship.Order = FleetOrder.None;
                    ship.OrderLocation = ship.OrderOther = -1;
                    ship.OrderShip = "";
                    ship.Wait(FleetActivity.Holding, 1);
                    return;
                }
            }
            // Free fleets can be several unknown legs away. Only exploration stops at the first frontier.
            var routes = CommandRoutes(ship, port, exploring: ship.Mode == FleetMode.Explore);
            var destination = OrderDestination(ship, port, routes);
            if (destination == null)
            {
                if (ship.Order is FleetOrder.Follow or FleetOrder.Intercept) ship.Order = FleetOrder.None;
                ship.Wait(FleetActivity.Holding, 1);
                return;
            }
            if (ship.Order == FleetOrder.Follow && Find(ship.OrderShip) is FleetRecord leader && leader.Port == ship.Port &&
                leader.EscortId.Length == 0 && leader.Job != FleetJob.Escort)
            {
                leader.EscortId = ship.Id;
                ship.Job = FleetJob.Escort;
                ship.Target = leader.Id;
                Follow(leader, ship);
                return;
            }
            ship.Destination = destination.LocationIndex;
            if (destination == port)
            {
                if (ship.Order == FleetOrder.Move) ship.Order = FleetOrder.None;
                ship.Wait(FleetActivity.Holding, 1);
                return;
            }
            var edge = port.GetConnection(destination);
            if (ship.Order is (FleetOrder.RepairBeacon or FleetOrder.PatrolRelay or FleetOrder.Salvage) &&
                (ship.Order != FleetOrder.Salvage || ship.OrderShip.Length > 0) && edge != null &&
                Connection(map, ship.OrderLocation, ship.OrderOther) == edge)
            {
                bool laneWork = ship.Order is FleetOrder.RepairBeacon or FleetOrder.PatrolRelay or FleetOrder.Salvage;
                if ((laneWork ? FleetCampaign.SailToLaneWorksite(ship, port, destination) : Sail(ship, port, destination)))
                    ship.PreviousPort = port.LocationIndex;
                return;
            }
            if (routes.TryGetValue(destination, out var path) && Sail(ship, port, path.First))
                ship.PreviousPort = port.LocationIndex;
            else if (ship.Order == FleetOrder.Work && ship.OrderShip.Length > 0)
                EndAssignment(ship, "noroute");
        }

        private static readonly Identifier playerMining = "miningmission_playeroutpost".ToIdentifier();

        // Home & Harbor auto-selects both local jobs. They can also be in the live
        // outpost round. Only an explicit Work order may take over those assignments.
        private static bool StationAssignment(Mission mission) =>
            mission is NestMission && mission.Prefab.Tags.Contains(playerNest) ||
            mission is MineralMission && mission.Prefab.Tags.Contains(playerMining);

        private static bool LocalStationJob(Mission m, Location port) =>
            m is (NestMission or MineralMission) && !m.Completed && !m.Failed && !m.Expired &&
            m.Locations is { Length: >= 2 } ends && ends[0] == port && ends[1] == port;

        internal static IEnumerable<(Mission Mission, string Key)> LocalAssignments(Location port) =>
            NativeFleetDamage.BoardMissions(port).Where(m => LocalStationJob(m, port))
                .Select(m => (m, NestKey(RelayCampaign.Map, m)));

        internal static FleetRecord AssignedFleet(Location port, string key, FleetRecord except = null) =>
            Ships.FirstOrDefault(s => s != except &&
                (s.WorkMission == key && s.Port == port.LocationIndex ||
                 s.Order == FleetOrder.Work && s.OrderLocation == port.LocationIndex && s.OrderShip == key ||
                 s.Job == FleetJob.Nest && s.JobStart == port.LocationIndex && s.Target == key));

        private static bool ReservedByOther(FleetRecord ship, Location port, string key) =>
            AssignedFleet(port, key, ship) != null;

        private static string StationJobError(FleetRecord ship, Location port, Mission mission, string key,
            bool continuing)
        {
            bool live = GameMain.GameSession?.Missions.Contains(mission) == true;
            if (live && mission.State > 0) return "jobplayer";
            if (!StationAssignment(mission) && (live || port.SelectedMissions.Contains(mission))) return "jobplayer";
            if (ReservedByOther(ship, port, key)) return "jobtaken";
            if (!FleetCommandContracts.AcceptsWork(ship, mission)) return "contractrisk";
            if (mission is MineralMission mining && mining.resourceAmounts.Values.Sum() > ship.Capacity - ship.Occupied)
                return "jobcargo";
            if (FleetCommandContracts.Hired(ship) &&
                ship.ContractHome != port.LocationIndex && !FleetMarkets.IsOwnedPort(RelayCampaign.At(ship.ContractHome)))
                return "jobfunds";
            if (StationApproach(ship, port, out _, out int remainingTravel) is string routeError) return routeError;
            int priorTravel = continuing ? Math.Max(0, ship.WorkTravelExpenses - ship.WorkTravelFunded) : 0;
            int uncoveredTravel = continuing ? Math.Max(0, remainingTravel - ship.WorkTravelBudget) : 0;
            long payout = (long)StationWorkFee(mission) + priorTravel + uncoveredTravel;
            long fundsRequired = payout + (continuing ? 0 : remainingTravel);
            int refundAfterRelease = !continuing && ship.Order == FleetOrder.Work &&
                ship.OrderLocation == port.LocationIndex ? ship.WorkTravelBudget : 0;
            int availableFunds = (int)Math.Min(int.MaxValue,
                (long)FleetMarkets.ContractFundsAvailable(port) + refundAfterRelease);
            if (payout > int.MaxValue || fundsRequired > availableFunds ||
                !FleetMarkets.ContractPaymentFitsWallet(ship, (int)payout)) return "jobfunds";
            return null;
        }

        // Preview and authoritative execution must select from exactly the same jobs.
        internal static string StationJobAvailability(FleetRecord ship, Location port, out Mission job,
            string required = null, bool continuing = false)
        {
            job = null;
            if (!Controlled(ship)) return "denied";
            if (!SafePort(port) || !FleetMarkets.IsOwnedPort(port)) return "ownport";
            string reason = null;
            foreach (var (candidate, key) in LocalAssignments(port))
            {
                if (required != null && required != key) continue;
                string error = StationJobError(ship, port, candidate, key, continuing);
                if (error != null)
                {
                    reason ??= error;
                    continue;
                }
                job = candidate;
                return null;
            }
            return reason ?? (required == null ? "nojob" : "jobgone");
        }

        private static void EndAssignment(FleetRecord ship, string result)
        {
            RefundWorkTravelBudget(ship);
            ship.Order = FleetOrder.None;
            ship.OrderShip = ship.WorkMission = "";
            ship.OrderLocation = ship.OrderOther = ship.Destination = -1;
            ship.DispatchResult = result;
            ship.LastFee = 0;
            ship.WorkTravelExpenses = 0;
            ship.WorkTravelFunded = 0;
            ship.Wait(FleetActivity.Holding, 1);
        }

        private static void RefundWorkTravelBudget(FleetRecord ship)
        {
            if (ship == null || ship.WorkTravelBudget <= 0) return;
            int amount = ship.WorkTravelBudget;
            ship.WorkTravelBudget = 0;
            var port = RelayCampaign.At(ship.OrderLocation);
            int refunded = FleetMarkets.RefundContractFunds(port, amount);
            if (refunded < amount)
                ReturnStationPayment(port, amount - refunded, ownerOnly: FleetMarkets.IsOwnedPort(port));
        }

        private static void WorkAtStation(Map map, FleetRecord ship, Location port)
        {
            bool single = ship.OrderShip.Length > 0;
            string required = ship.WorkMission.Length > 0 ? ship.WorkMission : single ? ship.OrderShip : null;
            string refusal = StationJobAvailability(ship, port, out var mission, required, continuing: true);
            if (mission != null && ship.WorkMission.Length == 0)
            {
                ship.WorkMission = NestKey(map, mission);
                ship.Wait(FleetActivity.Working, 2);
            }
            if (mission != null && --ship.Remaining > 0) return;
            ship.WorkMission = "";
            if (mission == null)
            {
                if (single) EndAssignment(ship, refusal ?? "jobdone");
                else ship.Wait(FleetActivity.Holding, 1);
                return;
            }
            long payment = (long)StationWorkFee(mission) +
                Math.Max(0, ship.WorkTravelExpenses - ship.WorkTravelFunded);
            if (payment > int.MaxValue || !FleetMarkets.PayContract(port, ship, (int)payment))
            {
                if (single) EndAssignment(ship, "jobfunds");
                else
                {
                    ship.DispatchResult = "jobfunds";
                    ship.Wait(FleetActivity.Holding, 1);
                }
                return;
            }
            RefundWorkTravelBudget(ship);
            ship.WorkTravelExpenses = 0;
            ship.WorkTravelFunded = 0;
            if (single) EndAssignment(ship, "jobdone");
            else ship.Wait(FleetActivity.Holding, 1);
            // Keep the live mission index stable for network events. EndMissions
            // must not award it to the player again or overwrite the fleet result.
            if (GameMain.GameSession?.Missions.Contains(mission) == true)
            {
                settledStationJobs.GetValue(mission, _ => new object());
                mission.State = 1;
            }
            port.DeselectMission(mission);
            mission.Completed = true;
            if (mission is MineralMission mining)
            {
                foreach (var (mineral, count) in mining.resourceAmounts)
                {
                    int kept = count - (int)MathF.Round(count * mining.resourceHandoverAmount);
                    if (kept <= 0) continue;
                    var delivery = (port.LocationIndex, mineral);
                    ship.MiningDeliveries[delivery] = ship.MiningDeliveries.GetValueOrDefault(delivery) + kept;
                }
                UnloadMiningDeliveries(ship, port);
            }
            int reward = Math.Max(0, mission.GetReward(null));
            ship.Wallet += Math.Min(int.MaxValue - ship.Wallet, reward);
            mission.ApplyActions(mission.Prefab.ActionsOnComplete);
            port.SetAvailableMissions(port.AvailableMissions.Where(m => m != mission).ToList());
#if CLIENT
            map.RemoveMissionIcon(mission);
#endif
            MarkMapChanged();
        }

        // Station assignments pay 200 marks per work shift, plus the approach costs.
        internal static int StationWorkFee(Mission mission) => mission is NestMission ? NestFee(mission) : 400;

        private static void UnloadMiningDeliveries(FleetRecord ship, Location port)
        {
            if (!FleetMarkets.IsOwnedPort(port)) return;
            foreach (var (delivery, amount) in ship.MiningDeliveries.Where(p => p.Key.Port == port.LocationIndex).ToArray())
            {
                if (!ItemPrefab.Prefabs.TryGet(delivery.Mineral, out var item)) continue;
                int remaining = amount;
                // Transfer a full lot in one update and split only when the station is nearly full.
                int batch = amount;
                while (batch > 0)
                {
                    if (FleetCrates.ChangeWarehouseStock(port, item, batch))
                    {
                        remaining -= batch;
                        batch = Math.Min(batch, remaining);
                    }
                    else batch /= 2;
                }
                if (remaining == 0) ship.MiningDeliveries.Remove(delivery);
                else ship.MiningDeliveries[delivery] = remaining;
            }
        }

        private static void MarkMapChanged()
        {
#if SERVER
            if (GameMain.GameSession?.Campaign is MultiPlayerCampaign campaign)
                campaign.IncrementLastUpdateIdForFlag(MultiPlayerCampaign.NetFlags.MapAndMissions);
#endif
        }

        private static void Reveal(Map map, Registry state, Location location)
        {
            state.Surveyed.Add(location.LocationIndex);
            map.Discover(location, checkTalents: false);
#if CLIENT
            clearSurveyFog?.Invoke(map, location, false);
#endif
            if (GameMain.NetworkMember?.IsClient != true) MarkMapChanged();
        }

#if CLIENT
        private static readonly Action<Map, Location, bool> clearSurveyFog =
            AccessTools.MethodDelegate<Action<Map, Location, bool>>(AccessTools.Method(typeof(Map), "RemoveFogOfWar"));
#endif

        private static bool TransferMerchant(FleetRecord ship, Location here)
        {
            if (!ship.Merchant || ship.TradeBiome.Length == 0 || here.Biome?.Identifier.Value == ship.TradeBiome) return false;
            var choice = Routes(here, ship.Wallet, ship.Damage.PassageMultiplier, commanded: true, ship: ship)
                .Where(p => SafePort(p.Key) && p.Key.Biome?.Identifier.Value == ship.TradeBiome)
                .OrderBy(p => p.Value.Cost).ThenBy(p => p.Key.LocationIndex).FirstOrDefault();
            if (choice.Key != null)
            {
                ship.Destination = choice.Key.LocationIndex;
                ship.Job = FleetJob.Relocate;
                if (Sail(ship, here, choice.Value.First)) return true;
            }
            LandDirected(ship, here);
            return true;
        }
    }
}
