// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3Gameplay;
using C3Lua;
using Unity.Entities;

namespace C3Scripting
{
    internal sealed partial class C3ServerScripts
    {
        // Whether the slot treats the other as an enemy from now on; the
        // other's relation to it stays as it was.
        [C3ScriptFunction("diplomacy.set")]
        private void SetHostile(int slot, int other, bool hostile)
        {
            if (slot is < 1 or > 64 || other is < 1 or > 64)
                throw new C3LuaException($"server.diplomacy.set: no slots {slot} and {other}.");
            ulong mask = 0;
            for (int each = 1; each <= 64; each++)
                if (each == other ? hostile : each != slot && C3Diplomacy.IsHostile(Entities, (uint)slot, (uint)each))
                    mask |= 1UL << (each - 1);
            C3Diplomacy.SetEnemyMask(Entities, (uint)slot, mask);
        }

        // Whether the slot treats the other as an enemy.
        [C3ScriptFunction("diplomacy.hostile")]
        private bool Hostile(int slot, int other) => C3Diplomacy.IsHostile(Entities, (uint)slot, (uint)other);
    }
}
