// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Linq;
using System.Net.Http;
using Newtonsoft.Json.Linq;

namespace C3Lobby
{
    public enum C3ChatRole { None, Moderator, Admin }

    internal enum C3ChatAction { Delete, Mute, Unmute, Ban, Unban, Assign, Remove }

    internal readonly struct C3ChatModeration
    {
        public readonly C3ChatAction Action;
        public readonly long MessageId;
        public readonly string? AccountId;
        public readonly long? Until;
        public readonly string Reason;

        public C3ChatModeration(C3ChatAction action, long messageId, string? accountId,
            long? until = null, string reason = "")
        {
            Action = action;
            MessageId = messageId;
            AccountId = accountId;
            Until = until;
            Reason = reason.Trim();
        }

        public static C3ChatRole Role(JObject response)
        {
            if ((response["roles"] ?? (response["account"] as JObject)?["roles"]) is not JArray roles)
                return C3ChatRole.None;
            if (roles.Values<string>().Contains("admin")) return C3ChatRole.Admin;
            return roles.Values<string>().Contains("moderator") ? C3ChatRole.Moderator : C3ChatRole.None;
        }

        public bool Allowed(C3ChatRole role, string caller)
        {
            if (role == C3ChatRole.None || caller.Length == 0 || caller == AccountId) return false;
            if (Action == C3ChatAction.Delete) return MessageId > 0;
            if (string.IsNullOrEmpty(AccountId)) return false;
            return Action is not (C3ChatAction.Assign or C3ChatAction.Remove) || role == C3ChatRole.Admin;
        }

        public (HttpMethod Method, string Path, JObject? Body) Request()
        {
            if (Action == C3ChatAction.Delete)
                return (HttpMethod.Delete, $"admin/chat/{MessageId}", null);
            if (Action == C3ChatAction.Ban && Reason.Length == 0)
                throw new ArgumentException("A ban requires a reason.");

            var body = new JObject();
            if (MessageId > 0) body["messageId"] = MessageId;
            if (Action is C3ChatAction.Assign or C3ChatAction.Remove)
            {
                body["action"] = "roles";
                body["roles"] = Action == C3ChatAction.Assign ? new JArray("moderator") : new JArray();
            }
            else
            {
                body["action"] = Action.ToString().ToLowerInvariant();
                if (Action is C3ChatAction.Mute or C3ChatAction.Ban)
                {
                    if (Until.HasValue) body["until"] = Until.Value;
                    if (Reason.Length != 0) body["reason"] = Reason;
                }
            }
            return (HttpMethod.Post, "admin/accounts/" + Uri.EscapeDataString(AccountId!), body);
        }
    }
}
