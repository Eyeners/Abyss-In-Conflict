#if CLIENT
using System;
using System.Linq;
using Barotrauma;
using Microsoft.Xna.Framework;

namespace AIC.Components
{
    internal sealed partial class FleetHeadquartersUI
    {
        private Location boardPort;
        private GUIListBox postingList;

        private static string JobText(string key, params object[] fields)
        {
            string value = T("jobs." + key).Value;
            for (int i = 0; i < fields.Length; i++)
                value = value.Replace("[" + i + "]", fields[i]?.ToString() ?? "");
            return value;
        }

        private static string JobSite(Location location) =>
            FleetCampaign.VisibleOnMap(location) ? location.DisplayName.Value : "—";

        private static string ServiceDetails(StationOffer offer)
        {
            var other = RelayCampaign.At(offer.Other);
            if (offer.Service == StationService.Freight)
            {
                string item = ItemPrefab.Prefabs.TryGet(offer.Item.ToIdentifier(), out var prefab)
                    ? prefab.Name.Value : offer.Item;
                return JobText("pickup", JobSite(other), item, offer.Pieces, Marks(offer.Price).Value);
            }
            return offer.Service == StationService.Beacon ?
                JobText("lane", JobSite(RelayCampaign.At(offer.Issuer)), JobSite(other)) : JobText("watch");
        }

        private static string ContractReport(FleetRecord ship)
        {
            if (ship.Dispatch is StationOffer offer)
                return JobText(ship.Collected ? "loaded" : "active", offer.Title, Marks(offer.Fee).Value, ship.DispatchTime);
            if (ship.DispatchResult.Length == 0) return "";
            if (ship.DispatchResult == "jobpaid") return JobText("paid", Marks(ship.LastFee).Value);
            return TextManager.Get("aic.hq.result." + ship.DispatchResult).Value;
        }

        private void OpenStationBoard(FleetRecord ship, Location issuer, float scroll = 0)
        {
            CloseMenu();
            if (issuer == null || !FleetCampaign.VisibleOnMap(issuer) || !Mine(ship)) return;
            boardPort = issuer;
            int width = Math.Min(GUI.IntScale(740), (int)(GUI.Canvas.Rect.Width * .9f));
            int height = Math.Min(GUI.IntScale(560), (int)(GUI.Canvas.Rect.Height * .84f));
            var layout = new RectTransform(new Point(width, height), dialog.RectTransform, Anchor.Center, Pivot.Center)
                { IsFixedSize = true };
            commandMenu = new GUIFrame(layout, style: "UpgradeUIFrame");
            var accent = new Color(143, 204, 184);
            var board = commandMenu;
            bool local = FleetCampaign.SafePort(issuer) && FleetMarkets.IsOwnedPort(issuer);
            int index = issuer.LocationIndex;
            Label(board, JobSite(issuer) + "  ·  " + JobText(local ? "local" : "board"),
                .033f,.015f,.66f,.075f,true).AutoScaleVertical = true;
            Button(board, T("jobs.refresh"),.705f,.024f,.13f,.06f,() =>
            {
                FleetNetwork.Refresh();
                OpenStationBoard(Selected, issuer, postingList?.BarScroll ?? 0);
            });
            Button(board, TextManager.Get("close"),.845f,.024f,.12f,.06f,CloseMenu);
            string status = FleetMap.FleetName(ship) + "  ·  " + Marks(ship.Wallet).Value;
            if (FleetCommandContracts.Hired(ship)) status += "  ·  " + JobText("term", ship.ContractShifts);
            if (ship.Dispatch != null || ship.Order != FleetOrder.None || ship.Mode == FleetMode.Explore)
                status += "  ·  " + JobText("current", ship.Dispatch?.Title ??
                    (ship.Order == FleetOrder.None ? T("mode." + ship.Mode).Value : T("order." + ship.Order).Value));
            var statusLine = Label(board, status, .034f,.087f,.93f,.064f);
            statusLine.TextColor = accent;
            statusLine.AutoScaleVertical = true;
            DrawCatalogDivider(board,.03f,.161f,.94f);
            var list = postingList = new GUIListBox(Box(board,.027f,.18f,.946f,.713f),style:"GUIListBoxNoBorder");
            int count = 0;
            void Row(string heading, string detail, string info, Action action = null, string error = null)
            {
                count++;
                int h = GUI.IntScale(108);
                var row = new GUIFrame(new RectTransform(new Vector2(1f,0), list.Content.RectTransform,
                    minSize:new Point(0,h), maxSize:new Point(int.MaxValue,h)), style:null);
                float span = action == null ? .95f : .725f;
                Label(row,heading,.02f,.025f,span,.28f,true).AutoScaleVertical = true;
                Label(row,detail,.02f,.323f,span,.31f).AutoScaleVertical = true;
                string reason = error == null ? "" : TextManager.Get("aic.hq.result." + error).Value;
                var line = Label(row,reason.Length == 0 ? info : reason,.02f,.631f,.954f,.307f);
                line.AutoScaleVertical = true;
                line.TextColor = reason.Length == 0 ? accent : GUIStyle.Orange;
                if (action != null)
                {
                    bool review = error != null && GameMain.NetworkMember?.IsClient == true;
                    var button = Button(row,T(error == null ? "jobs.take" : review ? "jobs.review" : "jobs.blocked"),
                        .76f,.123f,.213f,.388f,action);
                    button.Enabled = error == null || review;
                    button.ToolTip = reason.Length == 0 ? detail + "\n" + info : reason + "\n" + info;
                }
                DrawCatalogDivider(row,.012f,.979f,.969f);
            }

            if (local)
            {
                FleetCampaign.StationApproach(ship, issuer, out int travel, out int cost);
                foreach (var (mission, key) in FleetCampaign.LocalAssignments(issuer))
                {
                    string error = FleetCampaign.OrderError(ship, FleetOrder.Work, index, -1, key);
                    int space = mission is MineralMission mineral ? mineral.resourceAmounts.Values.Sum() : 0;
                    string details = space > 0 ? JobText("onsite", travel + 2, Marks(cost).Value, space) :
                        JobText("localpay", travel + 2, Marks(cost).Value);
                    string name = mission.Name.Value;
                    if (mission is NestMission && mission.Prefab.Tags.Contains("nestmission_playeroutpost".ToIdentifier()))
                    {
                        int danger = FleetMarkets.NestDanger(issuer);
                        if (danger >= 0)
                            name += "  ·  " + JobText(danger >= 10 ? "nesthigh" : danger >= 3 ? "nestmid" : "nestlow", danger);
                    }
                    int servicePayout = FleetCampaign.StationWorkFee(mission) + Math.Max(0, mission.GetReward(null));
                    int priorTravel = ship.Order == FleetOrder.Work && ship.OrderLocation == index && ship.OrderShip == key
                        ? ship.WorkTravelExpenses : 0;
                    int expectedPayout = (int)Math.Clamp((long)servicePayout + priorTravel + cost, 0, int.MaxValue);
                    string settlement = JobText("settlement", Marks(expectedPayout).Value, Marks(servicePayout).Value);
                    if (FleetCampaign.AssignedFleet(issuer, key) is FleetRecord assigned)
                        Row(name, details, JobText("taken", FleetMap.FleetName(assigned)));
                    else Row(name, details, settlement,
                        () => Send("order",ship.Id,FleetOrder.Work.ToString(),index,-1,key), error);
                }
                string refusal = FleetCampaign.OrderError(ship, FleetOrder.Work, index, -1, "");
                Row(JobText("queue"),JobText("queuedetail"), count == 0
                    ? JobText("wait", travel, Marks(cost).Value) : JobText("localpay", travel+2, Marks(cost).Value),
                    () => Send("order", ship.Id, FleetOrder.Work.ToString(), index), refusal);
            }
            else
            {
                foreach (var job in FleetCampaign.OpenPostings(issuer))
                {
                    string error = FleetCampaign.PostingError(ship, job, out int shifts, out int expenses);
                    int payout = FleetCampaign.PostingPayout(job, expenses);
                    string heading = job.Title + "   ·   " + JobText("fee", Marks(Math.Max(0, payout - expenses)).Value);
                    string quote = JobText("estimate", shifts, Marks(expenses).Value, Marks(payout - expenses).Value);
                    if (error != null && shifts > 0) heading += "   ·   " + JobText("duration", shifts);
                    Row(heading, ServiceDetails(job), quote,
                        () => Send("dispatch", ship.Id, location:index, target:job.Id), error);
                }
                foreach (var assigned in FleetCampaign.Ships.Where(s => s.Dispatch?.Issuer == index))
                {
                    var job = assigned.Dispatch;
                    if (job.Service == StationService.Freight && !FleetCampaign.VisibleOnMap(RelayCampaign.At(job.Other))) continue;
                    Row(job.Title,ServiceDetails(job),JobText("taken",FleetMap.FleetName(assigned)));
                }
                if (count == 0)
                {
                    string reason = FleetCampaign.RaiderSite(issuer) ? "raiders" :
                        FleetCampaign.LairSite(issuer) ? "nestsite" : FleetCampaign.LairFringe(issuer) ? "nestfringe" :
                        !FleetCampaign.SafePort(issuer) ? "unsafe" :
                        issuer.Faction?.IsFactionHostile == true ? "closed" : "empty";
                    Row(JobText(FleetCampaign.SafePort(issuer) ? "board" : "threat"),JobText(reason),"");
                }
            }

            foreach (var (mission, category) in FleetCampaign.CivilianTraffic(RelayCampaign.Map))
            {
                if (mission.Destination != issuer && mission.OriginLocation != issuer) continue;
                if (!FleetCampaign.VisibleOnMap(mission.OriginLocation) || !FleetCampaign.VisibleOnMap(mission.Destination)) continue;
                string goods = TextManager.Get("aic.fleet.commodity." + category).Value;
                int eta = Math.Max(0,(mission.GetWorldStepsUntilDestinationReached() ?? 0) -
                    FleetCampaign.UncommittedSteps(RelayCampaign.Map));
                Row(JobText("traffic", goods),JobSite(mission.OriginLocation) + "  →  " + JobSite(mission.Destination),
                    JobText("inbound", eta));
            }
            list.BarScroll = scroll;
            string footer = local ? JobText("localhint") : JobText("refreshin", FleetCampaign.QuoteRemaining);
            if (ship.Dispatch != null) footer = JobText("cancelhint");
            Label(board,footer,.036f,.903f,.93f,.079f).AutoScaleVertical = true;
        }
    }
}
#endif
