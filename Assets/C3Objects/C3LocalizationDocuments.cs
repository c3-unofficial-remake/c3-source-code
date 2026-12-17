// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3Lua;

namespace C3Objects
{
    // Where the original's text is: every locale's tables as files, and the
    // English tables a locale's text is matched against.
    [C3LuaRecord(Columns = true)]
    internal struct C3TextsRow
    {
        public string DefaultLocale;
        public C3LocaleRow[] Locales;
        public string[] English;
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3LocaleRow
    {
        public string Locale;
        // The codepage the locale's own tables are written in.
        public int CodePage;
        public C3TextTableRow[] Tables;
        // Texts a data package adds, over the tables'.
        public C3TextRow[] Texts;
    }

    // One text of a table: units, upgrades, misc or gui.
    [C3LuaRecord(Columns = true)]
    internal struct C3TextRow
    {
        public string Table;
        public string Key;
        public string Text;
    }

    // A text table by what it is for; File is null where the locale has none.
    [C3LuaRecord(Columns = true)]
    internal struct C3TextTableRow
    {
        public string Role;
        public string File;
    }
}
