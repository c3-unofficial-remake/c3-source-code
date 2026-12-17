// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;

namespace C3Catalogs
{
    // A component or buffer the script runtimes read:
    // the generator (C3LuaRecordGenerator) writes its typed read,
    // server.components.<Name>(id), and its Luau record, named without C3.
    [AttributeUsage(AttributeTargets.Struct)]
    public sealed class C3ScriptComponentAttribute : Attribute
    {
        // The server runtime reads it from the authoritative world.
        public bool Server { get; set; } = true;

        // The client runtime reads it from the replica, where client.unit
        // answers the object.
        public bool Client { get; set; }

        // The server runtime also writes it:
        // server.components.write.<Name>(id, fields).
        public bool Writable { get; set; }
    }
}
