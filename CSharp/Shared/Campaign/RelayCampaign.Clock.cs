using System;
using System.Collections.Generic;
using Barotrauma;

namespace AIC.Components
{
    public sealed partial class RelayCampaign
    {
        internal const float ShiftSeconds = CampaignMode.WorldStepLengthMinutes * 60f;
        private static Map clockMap;
        private static readonly List<(LevelData Level, RelayRecord Station, float Due)> pending = new();

        private static void ScheduleConstruction(Map map, LevelData level, RelayRecord record, float now)
        {
            float due = now + record.RemainingSeconds;
            // Missions are advanced on departure, including shifts already spent at the outpost.
            record.ActiveFromStep = map.WorldStepCount + Math.Max(1, (int)Math.Ceiling(due / ShiftSeconds));
            pending.Add((level, record, due));
        }

        private static void StartConstructionClock(GameSession __instance)
        {
            pending.Clear();
            clockMap = __instance.Campaign?.Map;
            if (clockMap == null || GameMain.NetworkMember?.IsClient == true) return;
            foreach (var route in clockMap.Connections)
            {
                var station = Find(route);
                if (station == null) continue;
                if (station.Active) station.ActiveFromStep = 0;
                else ScheduleConstruction(clockMap, route.LevelData, station, __instance.RoundDuration);
            }
        }

        private static void UpdateConstructionClock(GameSession __instance)
        {
            if (!__instance.IsRunning || GameMain.NetworkMember?.IsClient == true) return;
            if (clockMap != __instance.Campaign?.Map) StartConstructionClock(__instance);
            bool completed = false;
            for (int i = pending.Count - 1; i >= 0; i--)
            {
                var (level, record, due) = pending[i];
                if (!record.Active)
                {
                    record.RemainingSeconds = Math.Max(0f, due - __instance.RoundDuration);
                    if (record.RemainingSeconds > 0f) continue;
                    record.Active = true;
                    record.ReadyToReload = true;
                    Activate(level, record);
                    completed = true;
                }
                pending.RemoveAt(i);
            }
            if (completed) RelayNetwork.Changed();
        }
    }
}
