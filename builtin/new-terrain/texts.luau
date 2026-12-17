--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- The generator's name; the mod's own texts name its forest types and
-- sizes. Where those names start in lower case, ours name them as every
-- other choice reads, from a capital letter.
local texts: { [string]: { [string]: string } } = ...

texts.en["new-terrain.generator"] = "New Terrain"
texts.cs["new-terrain.generator"] = "Nový terén"
texts.pl["new-terrain.generator"] = "Nowy teren"
texts.tu["new-terrain.generator"] = "Yeni Arazi"
texts.uk["new-terrain.generator"] = "Новий рельєф"

texts.uk["randommap.foreststype.1"] = "Тайга"
texts.uk["randommap.foreststype.2"] = "Чорний ліс"
texts.uk["randommap.foreststype.3"] = "Сільська місцевість"
texts.uk["map.size.big"] = "Середній 1.5x"
texts.uk["map.size.verylarge"] = "Дуже великий 3x"
texts.pl["map.size.big"] = "Średni 1.5x"
texts.tu["randommap.foreststype.3"] = "Kırsal bölge"
