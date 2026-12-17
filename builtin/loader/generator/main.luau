--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- The map generator stage's entry. The generator's data is the base game
-- package's alone; the host takes the table this returns and calls
-- C3.generator_config, C3.generator_library and C3.generator_pattern on
-- the main coroutine.
return require "@vanilla/generator"
