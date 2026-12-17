// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using C3Lua;

namespace C3World
{
    // Produces the gameplay data in memory, on this machine: the data
    // packages build and change it as layers, the base game's first, whose
    // layer runs the original's scripts, transpiled to Lua, as the original
    // editor runs them, and maps their state to definitions; Lua then
    // checks and packs it (builtin/loader). Nothing is
    // stored.
    internal static class C3GameplayStage
    {
        internal readonly struct Result
        {
            public Result(C3GameplayData data, C3MapImportData imports) { Data = data; Imports = imports; }
            public C3GameplayData Data { get; }
            public C3MapImportData Imports { get; }
        }
        // What the stage's layers may take: script time in all, and memory,
        // some five times what the base game's layer holds.
        private const double LimitSeconds = 600;
        private const long MemoryBytes = 2L << 30;

        // The builtin folder.
        public static string Assets => C3Runtime.C3GameInstallation.Builtin;

        // addons: in load order, packages, whose gameplay.luau runs after
        // the base game's where they have one, and original Workshop items,
        // whose data folders the scripts read over the game's, the later
        // item's file winning.
        public static Result Load(string gameRoot, C3Runtime.C3AddonSet addons)
        {
            using C3DataStage stage = new("gameplay", addons, MemoryBytes, LimitSeconds, C3LuaRecords.Schema);
            var hostCalls = new Dictionary<string, C3DataStage.HostCall>
            {
                ["warn"] = (_, message) =>
                {
                    UnityEngine.Debug.LogWarning("C3 gameplay data: " + message);
                    return 0;
                },
                ["read"] = (stack, path) =>
                {
                    if (Read(gameRoot, addons, path) is { } content) C3Luau.Push(stack, content);
                    else C3Luau.PushNil(stack);
                    return 1;
                }
            };
            return stage.Call("run", stack =>
            {
                stage.PushLayers(stack, "gameplay.luau");
                C3Luau.Push(stack, nameof(C3GameplayData));
                return 2;
            }, stack =>
            {
                C3LuaColumns columns = new(C3Luau.Bytes(stack, -2) ?? throw stage.Drop("the stage returned no data"));
                C3GameplayData data = C3LuaRecords.ReadC3GameplayDataColumns(columns, 1)[0];
                if (!columns.AtEnd) throw new InvalidDataException("The packed gameplay data holds more than its records.");
                C3LuaColumns importColumns = new(C3Luau.Bytes(stack, -1) ?? throw stage.Drop("the stage returned no import metadata"));
                C3MapImportData imports = C3LuaRecords.ReadC3MapImportDataColumns(importColumns, 1)[0];
                if (!importColumns.AtEnd) throw new InvalidDataException("The packed import metadata holds more than its records.");
                return new Result(data, imports);
            }, hostCalls);
        }

        // A file of the original game by the path its scripts spell, from
        // the topmost of the overlaid items and the game that holds it, or
        // null. An address reads one root alone: @game/ the
        // game's and @<item id>/ that overlaid Workshop item's. An item its
        // adapter reads by address alone gives the scripts nothing.
        private static byte[]? Read(string gameRoot, C3Runtime.C3AddonSet addons, string path)
        {
            IEnumerable<string> roots = addons.Overlaid.Select(addon => addon.Directory).Append(gameRoot);
            if (C3Runtime.C3GameRoot.Split(path, out string id, out string relative))
            {
                roots = id == C3Runtime.C3GameRoot.AddressId ? new[] { gameRoot }
                    : addons.Overlaid.Where(item => item.Id == id).Select(item => item.Directory);
                path = relative;
            }
            return C3Runtime.C3FileResolver.Find(roots, path) is { } file ? File.ReadAllBytes(file) : null;
        }
    }
}
