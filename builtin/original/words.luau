--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- The original's words for what the engine has an enum for: each table
-- gives a word, lowered, its member. C# never sees the word, but for a
-- domain the data names by the word itself.
local Enums = require "@lib/enums"

local Blend, Culling, Format =
   Enums.MaterialBlendMode, Enums.MaterialFaceCulling, Enums.MaterialTextureFormat
local Min, Mag, Wrap, Quality =
   Enums.TextureMinFilter, Enums.TextureMagFilter, Enums.TextureWrap, Enums.TextureFilteringQuality
local Action, Light = Enums.AnimationCycleActionType, Enums.LightStyle
local Upgrade = Enums.UpgradeEffectType
local Propagation = Enums.ProjectilePropagation
local Palette = Enums.EditorPaletteCategory

-- A domain whose members the engine names as the original does: each by
-- its lowered name, but for the ones renamed.
local function lowered<T>(members: { [string]: T }, renamed: { [string]: T }?): { [string]: T }
   local words: { [string]: T } = {}
   for word, member in pairs(renamed or {}) do
      words[word] = member
   end
   for name, member in pairs(members) do
      local taken = false
      for _, other in pairs(renamed or {}) do
         taken = taken or other == member
      end
      if not taken then
         words[string.lower(name)] = member
      end
   end
   return words
end

-- A domain the data names by the original's own words.
local function own(words: { string }): { [string]: string }
   local named: { [string]: string } = {}
   for _, word in ipairs(words) do
      named[word] = word
   end
   return named
end

return {
   blend = {
      bmopaque = Blend.Opaque,
      bmalphatest50 = Blend.AlphaTest50,
      bmalphatest100 = Blend.AlphaTest100,
      bmtransparency = Blend.Transparency,
      bmadditive = Blend.Additive,
      -- One file of the original spells a mode with a stray prefix.
      ["w bmalphatest50"] = Blend.AlphaTest50,
   },
   culling = {
      fcbufferdefault = Culling.BufferDefault,
      fccull = Culling.Cull,
      fcnocull = Culling.NoCull,
   },
   texture_format = { tfdefault = Format.Default, tfrgba = Format.Rgba, tfalpha = Format.Alpha },
   min_filter = {
      milinear = Min.Linear,
      minearest = Min.Nearest,
      milinearmipmaplinear = Min.LinearMipmapLinear,
      milinearmipmapnearest = Min.LinearMipmapNearest,
      minearestmipmaplinear = Min.NearestMipmapLinear,
      minearestmipmapnearest = Min.NearestMipmapNearest,
   },
   mag_filter = { malinear = Mag.Linear, manearest = Mag.Nearest },
   wrap = { twboth = Wrap.Both, twnone = Wrap.None },
   quality = { tfisotropic = Quality.Isotropic, tfanisotropic16x = Quality.Anisotropic16x },
   action = {
      none = Action.None,
      actanimation = Action.Animation,
      actexecutestate = Action.ExecuteState,
      acttrackpoint = Action.TrackPoint,
   },
   light_style = { lsparallel = Light.Parallel },
   resource = lowered(Enums.ResourceKind),
   palette = lowered(Palette, { diplomatic = Palette.Diplomacy }),
   usage = lowered(Enums.ObjectUsage, {
      artdepo = Enums.ObjectUsage.ArtilleryDepot,
      mcannon = Enums.ObjectUsage.MultiBarrelCannon,
      dipcenter = Enums.ObjectUsage.DiplomaticCenter,
      hardhorse = Enums.ObjectUsage.HeavyHorse,
   }),
   medium = lowered(Enums.ObjectMedium, { fly = Enums.ObjectMedium.Air }),
   weapon_kind = lowered(Enums.WeaponKind, {
      cannister = Enums.WeaponKind.Canister,
      mortarball = Enums.WeaponKind.MortarShell,
   }),
   explosion_medium = lowered(Enums.ExplosionMedium),
   propagation = lowered(
      Propagation,
      { random1 = Propagation.Debris, randomsimulate = Propagation.Simulated }
   ),
   -- The sound library's indices; a cue's id is its index's word.
   sound = own {
      "none",
      "bldmil",
      "bldsto",
      "bldmar",
      "bldpor",
      "bldswa",
      "bldsga",
      "bldwwa",
      "bldwga",
      "bldtow",
      "bldgol",
      "bldiro",
      "bldcoa",
      "bldcen",
      "bldhou",
      "bldbla",
      "bldbar",
      "bldba2",
      "bldaca",
      "bldsta",
      "bldart",
      "blddip",
      "bldtem",
      "bldcentur",
      "bldtemtur",
      "bldblg",
      "selectpeasant",
      "selectship",
      "drummer",
      "bagpiper",
      "construct",
      "cancel",
      "btnclick",
      "upgcen",
      "upgaca",
      "upgbar",
      "upgba2",
      "upgsta",
      "upgbla",
      "upgtow",
      "upgart",
      "upgmil",
      "upgpor",
      "upgmine",
      "musket",
      "sabre",
      "pike",
      "bayonete",
      "cavsword",
      "arrow",
      "firearrow",
      "arrowimpact",
      "deathart",
      "deathbld",
      "deathinf",
      "deathcav",
      "burn",
      "explcannon",
      "explhowitzer",
      "shotcannon",
      "shotcannoncannister",
      "shothowitzer",
      "shotmulticannon",
      "shotmortar",
      "shotship",
      "walkpea",
      "walkpeastone",
      "walkinfcloth",
      "walkinfmetal",
      "walkcavfast",
      "walkcavslow",
      "walkartmortar",
      "walkartwheels",
      "walkboat",
      "walkship",
      "watersplash",
      "workstone",
      "workwood",
      "workconstruct",
      "mortarballhitground",
      "cannonballhitbuilding",
      "cannonballhitship",
      "deathship",
      "group_sabre_small",
      "group_sabre_medium",
      "group_sabre_large",
      "officer",
      "alarm",
   },
   upgrade = {
      none = Upgrade.None,
      lifeperc = Upgrade.LifePercent,
      damage = Upgrade.Damage,
      damageperc = Upgrade.DamagePercent,
      protection = Upgrade.Protection,
      shield = Upgrade.Shield,
      enableunit = Upgrade.EnableUnit,
      effectfood = Upgrade.FoodEfficiency,
      effectfoodperc = Upgrade.FoodEfficiencyPercent,
      effectwood = Upgrade.WoodEfficiency,
      effectwoodperc = Upgrade.WoodEfficiencyPercent,
      effectstone = Upgrade.StoneEfficiency,
      effectstoneperc = Upgrade.StoneEfficiencyPercent,
      priceperc = Upgrade.PricePercent,
      buildtimeperc = Upgrade.BuildTimePercent,
      attpauseperc = Upgrade.AttackPausePercent,
      attrangeperc = Upgrade.AttackRangePercent,
      attdispertionperc = Upgrade.AttackDispersionPercent,
      healing = Upgrade.Healing,
      fishingperc = Upgrade.FishingPercent,
      geology = Upgrade.Geology,
      balloon = Upgrade.Balloon,
      speedperc = Upgrade.SpeedPercent,
      fieldlifeperc = Upgrade.FieldLifePercent,
      single_inside = Upgrade.HostCapacity,
      single_inside_mine = Upgrade.MineCapacity,
      single_attpauseperc = Upgrade.HostAttackPausePercent,
      single_buildgate = Upgrade.BuildGate,
   },
}
