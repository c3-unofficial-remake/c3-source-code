// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using C3Lua;
using C3World;
using UnityEngine;

namespace C3Scripting
{
    // What server.room.setup seats in a hosted room's lobby: its map
    // settings and match rules by key, as -c3-map and -c3-rules take them
    // (a map naming no seed keeps the lobby's own fresh one), and its seats
    // in order. Every seat it leaves out closes.
    [C3LuaRecord(Read = true)]
    internal sealed class C3ScriptRoomSetup
    {
        public Dictionary<string, string>? Map;
        public Dictionary<string, string>? Rules;
        public List<C3ScriptRoomSeat>? Seats;
    }

    // A seat: an AI of the bot type (a type the room offers), or Open for a
    // player without one; a nation by id (drawn when left out), a team (0
    // for none) and a colour, the seat's own when left out.
    [C3LuaRecord(Read = true)]
    internal sealed class C3ScriptRoomSeat
    {
        public string? Bot;
        public string? Nation;
        public int? Team;
        public int? Color;
    }

    // The hosted room a room server's script drives.
    // Its calls raise C3LuaException with why they changed nothing.
    internal interface IC3ScriptRoom
    {
        Task Setup(C3ScriptRoomSetup setup, CancellationToken cancellationToken);
        // Starts the lobby's match; ends once it runs.
        Task Start(CancellationToken cancellationToken);
    }

    internal sealed partial class C3ServerScripts
    {
        private IC3ScriptRoom? room;

        private IC3ScriptRoom Room => room ?? throw new C3LuaException("server.room is a room server's alone.");

        // A room server's script (-c3-script), run before its lobby has any
        // match: it sets the lobby up and starts it (server.room), then plays
        // on in that match once Serve hands it over. A failure before that
        // ends the server with the configuration exit code; quit ends it with
        // its code.
        public static C3ServerScripts LaunchRoom(string gameRoot, string script, IReadOnlyDictionary<string, string> arguments,
            C3Runtime.C3UserData userData, IC3ScriptRoom room, Action<int> quit)
        {
            string path = Path.GetFullPath(script);
            if (!File.Exists(path) || !path.EndsWith(".luau", StringComparison.OrdinalIgnoreCase))
                throw new FileNotFoundException($"-c3-script names no .luau file: {path}");
            string package = Path.GetDirectoryName(path)!;
            C3ServerScripts scripts = Make(gameRoot, C3Runtime.C3AddonSet.Empty, package);
            scripts.room = room;
            scripts.quit = quit;
            scripts.userScripts = userData.Scripts;
            scripts.saves = new[] { userData.Matches, userData.Scripts, package };
            try
            {
                scripts.StartFrames();
                scripts.host!.Run("@pkg/" + Path.GetFileNameWithoutExtension(path),
                    stack => C3ScriptGlue.Push(stack, new Dictionary<string, string>(arguments, StringComparer.Ordinal)), null,
                    _ => scripts.quitting = scripts.server == null ? C3ServerExitCode.InvalidCommandLine : C3ServerExitCode.Failure);
            }
            catch
            {
                scripts.Dispose();
                throw;
            }
            Debug.Log("C3 room server script starts.");
            return scripts;
        }

        // The room's match runs: the script plays on in it.
        public void Serve(C3ServerSession session) => Attach(host!, sets!, session);

        // Seats the lobby as setup has it, before its match starts.
        [C3ScriptFunction("room.setup")]
        private Task RoomSetup(C3ScriptRoomSetup setup, CancellationToken cancellationToken)
        {
            Trusted("server.room.setup");
            return Room.Setup(setup, cancellationToken);
        }

        // Starts the lobby's match as its controller's Start does, and waits
        // until it runs.
        [C3ScriptFunction("room.start")]
        private Task RoomStart(CancellationToken cancellationToken)
        {
            Trusted("server.room.start");
            return Room.Start(cancellationToken);
        }
    }
}
