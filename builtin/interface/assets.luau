--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- The game's own interface art, beside the original's in the HUD's
-- catalog (icons/README.txt). Where the original's interface catalog
-- failed, the asset stage already says why, and there is no HUD to add to.
local data: C3AssetData = ...
local hud = data.hud :: C3HudRow?
if hud then
   local textures, materials =
      hud.textures :: { C3UiTextureRow }, hud.materials :: { C3UiMaterialRow }
   textures[#textures + 1] =
      { lib_texture_name = "interface_icons", image = "@interface/icons/controlgroups.bmp" }
   materials[#materials + 1] = {
      name = "icons.control.controlgroups",
      texture_name = "interface_icons",
      coordinates = { image_width = 46, image_height = 46, x = 0, y = 0, width = 46, height = 46 },
   }
end
