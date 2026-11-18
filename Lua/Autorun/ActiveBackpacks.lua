-- SkillWheel owns Q dispatch. Remove the old listener when Lua is reloaded.
if CLIENT then
    Hook.Remove("think", "aic_active_backpack_hotkey")
end
