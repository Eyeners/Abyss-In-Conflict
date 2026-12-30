#if CLIENT
using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using Microsoft.Xna.Framework;

namespace AIC.Components
{
    internal sealed partial class FleetHeadquartersUI
    {
        private string modelKey;
        private int funding = 1;
        private bool repairKit;
        private FleetKind buildKind = FleetKind.Independent;
        private IReadOnlyList<FleetModels.BuildModel> models;

        private void NewList(LocalizedString heading)
        {
            Label(fleetPanel, heading, .05f,.025f,.90f,.059f,true);
            fleetList = new GUIListBox(Box(fleetPanel,.035f,.10f,.93f,.87f),style:"GUIListBoxNoBorder");
        }

        private void AddRow(string key, LocalizedString title, LocalizedString subtitle)
        {
            int height = GUI.IntScale(62);
            var row = new GUIFrame(new RectTransform(new Vector2(1,0), fleetList.Content.RectTransform,
                minSize:new Point(0,height),maxSize:new Point(int.MaxValue,height)),style:"ListBoxElement") { UserData=key };
            Label(row,title,.045f,.06f,.91f,.45f);
            Label(row,subtitle,.045f,.53f,.91f,.37f);
        }

        private void SelectRow(string key,float scroll,Action<string> choose)
        {
            if (key != null) fleetList.Select(key, GUIListBox.Force.Yes, GUIListBox.AutoScroll.Disabled);
            fleetList.BarScroll = scroll;
            fleetList.OnSelected = (_, data) => { if(data is string id && id != key) choose(id); return true; };
        }

        private static string KnownContractLocation(FleetRecord ship)
        {
            if (ship.Port >= 0) return RelayCampaign.At(ship.Port)?.DisplayName.Value ?? "";
            var destination = RelayCampaign.At(ship.To);
            var origin = RelayCampaign.At(ship.From);
            var knownEnd = FleetCampaign.VisibleOnMap(destination) ? destination :
                FleetCampaign.VisibleOnMap(origin) ? origin : null;
            if (knownEnd == null) return TextManager.Get("aic.fleet.sailing").Value;
            return TextManager.Get("aic.fleet.sailing").Value + " → " + knownEnd.DisplayName.Value;
        }

        private static string ContractStatus(FleetRecord ship)
        {
            if (ship.Activity != FleetActivity.Sailing) return FleetMap.Status(ship);
            string remaining = TextManager.GetWithVariable("aic.fleet.statusshifts", "[count]", ship.Remaining.ToString()).Value;
            return (FleetMap.FleetName(ship) + " " + FleetMap.ModelName(ship.Model)).TrimEnd() + "\n" +
                TextManager.Get("aic.fleet.sailing").Value + "\n" + remaining;
        }

        private static LocalizedString HullClass(SubmarineClass type, int tier) =>
            TextManager.Get("submarineclass." + type) + "  · " + TextManager.Get("submarinetier." + tier);

        private void Construction(float scroll)
        {
            models ??= FleetModels.Buildable(port);
            NewList(T("models"));
            var model = models.FirstOrDefault(m=>m.Key==modelKey) ?? models.FirstOrDefault();
            modelKey = model?.Key;
            foreach (var hull in models) AddRow(hull.Key,hull.Name,HullClass(hull.Class,hull.Tier));
            SelectRow(modelKey,scroll,id => { modelKey=id; RedrawPanels(); });
            var pending = FleetCampaign.CommissionPending(port);
            if (pending != null)
            {
                Label(ordersPanel,T("currentorder") + "  · " + FleetMap.ModelName(pending.Model) + "  · " +
                    T("pending").Value.Replace("[n]",pending.Remaining.ToString()), .045f,.84f,.91f,.05f);
                Button(ordersPanel, T("cancelbuild"), .66f, .91f, .29f, .06f, ConfirmCancelBuild);
            }
            if (model == null)
            {
                Label(ordersPanel,T("nomodels"),.045f,.04f,.91f,.08f);
                return;
            }

            Label(ordersPanel,model.Name,.045f,.025f,.91f,.07f,true);
            Label(ordersPanel,HullClass(model.Class,model.Tier) + "  · " + T("capacity").Value.Replace("[n]",model.Capacity.ToString()),
                .045f,.108f,.91f,.058f);
            Label(ordersPanel,T("role"),.045f,.205f,.43f,.045f);
            var availableRoles = Enum.GetValues<FleetKind>();
            var roles = DropDown(Box(ordersPanel,.045f,.258f,.43f,.06f), T("role"), availableRoles.Length);
            foreach (var role in availableRoles) roles.AddItem(T(role.ToString().ToLowerInvariant()),role);
            roles.SelectItem(buildKind);
            roles.OnSelected = (_,data) => { if (data is FleetKind kind && kind!=buildKind) { buildKind=kind; RedrawPanels(); } return true; };
            Label(ordersPanel,T("startup"),.525f,.205f,.43f,.045f);
            var amounts = DropDown(Box(ordersPanel,.525f,.258f,.43f,.06f),T("startup"),3);
            int firstAvailable = -1;
            for (int i=0;i<3;i++)
            {
                var offer = FleetHeadquarters.Quote(port,model,buildKind,i);
                if (offer == null) continue;
                if (firstAvailable < 0) firstAvailable = i;
                amounts.AddItem(Marks(offer.StartingFunds),i);
            }
            if (firstAvailable < 0)
            {
                amounts.Enabled = false;
                Label(ordersPanel,T("noquote"),.045f,.44f,.91f,.075f);
                Button(ordersPanel,T("placeorder"),.045f,.74f,.91f,.073f,()=>{}).Enabled = false;
                return;
            }
            if (FleetHeadquarters.Quote(port,model,buildKind,funding) == null) funding=firstAvailable;
            amounts.SelectItem((object)funding);
            amounts.OnSelected = (_,data) => { if (data is int index && index!=funding) { funding=index; RedrawPanels(); } return true; };

            var kitPrice = FleetHeadquarters.Quote(port,model,buildKind,funding,true)?.RepairCost ?? 0;
            bool kitAvailable = model.Capacity >= 3 && kitPrice > 0;
            repairKit &= kitAvailable;
            var kit = new GUITickBox(Box(ordersPanel,.045f,.35f,.91f,.058f), T("repairkit") + "  · " + Marks(kitPrice))
                { Selected = repairKit, Enabled = kitAvailable, ToolTip = T("repairkitcontents") };
            kit.OnSelected = tick => { repairKit=tick.Selected; RedrawPanels(); return true; };
            var quote = FleetHeadquarters.Quote(port,model,buildKind,funding,repairKit);
            Label(ordersPanel,T(FleetHeadquarters.HasShipyard(port) ? "build" : "commission"),.045f,.425f,.91f,.055f,true);
            Label(ordersPanel,T("price") + "  " + Marks(quote.Price),.045f,.49f,.435f,.055f);
            Label(ordersPanel,T("duration").Value.Replace("[n]",quote.Shifts.ToString()),.525f,.49f,.43f,.055f);
            Label(ordersPanel,T("materials").Value.Replace("[n]",quote.Materials.ToString()),.045f,.57f,.435f,.055f);
            Label(ordersPanel,T("startup") + "  " + Marks(quote.StartingFunds),.525f,.57f,.43f,.055f);
            Button(ordersPanel,T("placeorder"),.045f,.74f,.91f,.073f,()=>
                Send("build", value:buildKind.ToString(), location:funding, other:repairKit ? 1 : 0, target:model.Key)).Enabled=pending==null;
        }

        private void ConfirmCancelBuild()
        {
            var prompt = new GUIMessageBox(T("cancelbuild.title"), T("cancelbuild.prompt"),
                new[] { T("cancelbuild.confirm"), TextManager.Get("cancel") });
            prompt.Buttons[0].OnClicked = (_, _) =>
            {
                prompt.Close();
                Send("cancelbuild");
                return true;
            };
            prompt.Buttons[1].OnClicked = (_, _) => { prompt.Close(); return true; };
        }
        private void Contracts(float scroll)
        {
            var choices = FleetCommandContracts.Candidates(port).ToList();
            var selected = choices.FirstOrDefault(s=>s.Id==hireId) ?? choices.FirstOrDefault();
            hireId = selected?.Id;
            NewList(T("availablecontracts"));
            foreach (var candidate in choices)
                AddRow(candidate.Id,FleetMap.FleetName(candidate),FleetMap.ModelName(candidate.Model) + "  · " +
                    KnownContractLocation(candidate));
            SelectRow(hireId,scroll,id => { hireId=id; RedrawPanels(); });
            if (selected == null) { Label(ordersPanel,T("nohire"),.045f,.035f,.91f,.09f); return; }
            Label(ordersPanel,FleetMap.FleetName(selected),.045f,.035f,.91f,.07f,true);
            Label(ordersPanel,ContractStatus(selected),.045f,.13f,.91f,.19f);
            Label(ordersPanel,T("term"),.045f,.39f,.91f,.05f);
            var terms = DropDown(Box(ordersPanel,.045f,.46f,.55f,.07f),T("term"),3);
            foreach (int duration in new[]{4,8,12})
                terms.AddItem(T("duration").Value.Replace("[n]",duration.ToString()),duration);
            terms.SelectItem((object)term);
            terms.OnSelected = (_,value)=> { if(value is int n && n!=term) { term=n; RedrawPanels(); } return true; };
            Label(ordersPanel,T("price") + "  " + Marks(FleetCommandContracts.Quote(selected,term)),.045f,.61f,.91f,.06f);
            Button(ordersPanel,T("hire"),.045f,.75f,.55f,.073f,()=>Send("hire",selected.Id,location:term));
        }
    }
}
#endif

