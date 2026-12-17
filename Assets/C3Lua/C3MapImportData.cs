// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3Lua;

namespace C3World
{
    [C3LuaRecord(Columns = true, Push = true)]
    internal struct C3MapImportData
    {
        public C3MapCountryIndex[] Countries;
        public C3MapMemberIndex[] Members;
        public C3MapUpgradeIndex[] Upgrades;
        public C3MapFormationIndex[] Formations;
        public C3MapMarkerIndex[] ScenarioMarkers;
    }

    [C3LuaRecord(Columns = true, Push = true)]
    internal struct C3MapCountryIndex
    {
        public int Index;
        public string NationId;
    }

    [C3LuaRecord(Columns = true, Push = true)]
    internal struct C3MapMemberIndex
    {
        public string NationId;
        public int MemberIndex;
        public string ObjectSid;
    }

    [C3LuaRecord(Columns = true, Push = true)]
    internal struct C3MapUpgradeIndex
    {
        public string NationId;
        public int Slot;
        public string UpgradeId;
    }

    [C3LuaRecord(Columns = true, Push = true)]
    internal struct C3MapFormationIndex
    {
        public int Index;
        public string FormationId;
    }

    [C3LuaRecord(Columns = true, Push = true)]
    internal struct C3MapMarkerIndex
    {
        public int Index;
        public string PropName;
    }
}
