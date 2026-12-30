using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;

namespace AIC.Components
{
    internal enum RelayUpgrade : byte { Basic, Fishery, Armed, Current, Survey }

    internal static class RelayUpgrades
    {
        internal const int Cost = 2000;
        internal static int Speed(RelayUpgrade type) => type == RelayUpgrade.Current ? 5 : 2;
        internal static int Toll(RelayUpgrade type) => type switch
        {
            RelayUpgrade.Fishery => 800,
            RelayUpgrade.Armed or RelayUpgrade.Survey => 1500,
            RelayUpgrade.Current => 3000,
            _ => 1000
        };
    }

    public sealed partial class RelayCampaign
    {
        internal static string Refit(int homeIndex, int otherIndex, RelayUpgrade expected, RelayUpgrade choice)
        {
            var home = At(homeIndex);
            var other = At(otherIndex);
            var station = other == null ? null : Find(home?.GetConnection(other));
            if (GameMain.NetworkMember?.IsClient == true || station?.Active != true || station.Home != homeIndex ||
                Map.CurrentLocation != home || !Level.IsLoadedOutpost || Level.Loaded.StartLocation != home ||
                ((IEnumerable<Location>)ownedLocations.Invoke(null, null))?.Contains(home) != true)
                return "请在所属站点改装已运营的中继站。";
            if (choice <= RelayUpgrade.Basic || choice > RelayUpgrade.Survey || expected != station.Upgrade || choice == expected)
                return "站型已变更或该模块已安装。";
            if (!GameMain.GameSession.Campaign.Bank.TryDeduct(RelayUpgrades.Cost))
                return $"战役公款不足，改装需要 {RelayUpgrades.Cost} 马克。";

            // A shift already spent in port must still settle at its original speed and toll.
            int through = Map.WorldStepCount + CampaignMode.GetElapsedWholeWorldStepsInCurrentRound();
            for (int step = Map.WorldStepCount; step < through; step++)
                station.PriorUpgrades.TryAdd(step, station.Upgrade);
            station.Upgrade = choice;
            RelayNetwork.Changed();
            return "中继站改装完成。";
        }
    }
}
