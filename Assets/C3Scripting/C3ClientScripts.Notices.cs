// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;
using C3Lua;
using C3World;
using Unity.Entities;

namespace C3Scripting
{
    // A notice the local player got, as its log shows it: the tick, its
    // message (C3LogMessage), and the definitions it names (0 for none),
    // as server.catalog.definition numbers them, and the resource
    // (C3ResourceKind) a message about one names.
    [C3LuaRecord]
    internal sealed class C3ScriptNotice
    {
        public double Tick;
        public C3LogMessage Message;
        public uint Object;
        public uint Other;
        public C3ResourceKind Resource;
    }

    internal sealed partial class C3ClientScripts
    {
        // The notices the local player got, oldest first, of those its log keeps.
        [C3ScriptFunction("notices")]
        private List<C3ScriptNotice> Notices()
        {
            EntityManager entities = Entities;
            var answer = new List<C3ScriptNotice>();
            using EntityQuery query = entities.CreateEntityQuery(ComponentType.ReadOnly<C3Notification>());
            if (query.IsEmpty) return answer;
            foreach (C3Notification notice in entities.GetBuffer<C3Notification>(query.GetSingletonEntity(), isReadOnly: true))
                answer.Add(new C3ScriptNotice
                {
                    Tick = notice.Tick, Message = notice.Message, Object = notice.Object.Value, Other = notice.OtherObject.Value,
                    Resource = notice.Resource
                });
            return answer;
        }
    }
}
