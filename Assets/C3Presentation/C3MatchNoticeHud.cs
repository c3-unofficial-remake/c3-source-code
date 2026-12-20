// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Linq;
using C3Audio;
using C3Gameplay;
using C3Objects;
using C3Runtime;
using C3UI.Controls.Hud;
using C3UI.Localization;
using C3UI.Screens.UnitControl;
using C3World;
using Unity.Entities;
using UnityEngine;
using C3Replication;

namespace C3Presentation
{
    internal interface IC3MatchNoticeSink
    {
        void Notification(in C3Notification notification);
        void Log(C3LogMessage message, C3HudPlace? place = null);
        void ShowEconomyResult(C3EconomyBlockReason reason, C3ConstructionPlacementResult placement);
        void CommandRejected(in C3CommandRejection rejection);
        void SquadResult(C3SquadCreationResult result);
        void Chat(string sender, Color? colour, string text, bool alliesOnly, string time, string timeTooltip, bool notify);
        void ServerChat(string text);
        // The client dropped the lines it had, which its next server resends.
        void ChatCleared();
        void ChatHint();
        void ChatRateLimited();
        // A server command's reply or failure, in the chat.
        void CommandReplied(string text, bool failed);
        // timed: a pause resumes by itself, a resume came by itself.
        void PauseChanged(bool paused, string? player, Color? colour, bool timed);
        // off: the pause rule is Off, so wait means nothing.
        void PauseRejected(uint wait, bool off);
        void MatchEndsIn(uint? seconds);
        // Every other dropped player and the seconds until it surrenders.
        void PlayersDropped(IReadOnlyList<(string Name, uint Seconds)> players);
        void PlayerDefeated(string name, Color colour);
        // The match's host role passed to the named player.
        void HostChanged(string name, Color? colour);
        void WaitingPlayers(List<(string Name, bool Joined)>? players);
        // resumesAt: when the pause resumes by itself, on
        // Time.realtimeSinceStartupAsDouble.
        void PausePaper(bool paused, string? player, double? resumesAt);
        void SpeedChanged(float speed);
        void SpeedRejected(C3SetSpeedRejectReason reason);
        void ConnectionChanged(string name, bool connected);
        void BotIdle(string name, Color colour);
        void ServerBuildDiffers(string build);
        // The profile unlocked the achievement of this id.
        void AchievementUnlocked(string id);
        void RecordingTrouble(C3RecordingTrouble trouble);
        void Alarm(Vector2? position);
        // A ping from the team or this player's own; minimap: the point it
        // marks, 0..1 from the minimap's bottom left, none for an action.
        // cell: the unit control cell an action names, or empty.
        void Ping(string sender, Color colour, in C3PingSend ping, bool notify, string cell);
        void PingRateLimited();
        void ShowPings(IReadOnlyList<C3UI.Screens.UnitControl.C3MinimapPing> pings);
        // The HUD icon of an action ping's item, or empty.
        string PingIcon(in C3PingSend ping);
    }

    internal sealed class C3MatchNoticeHud : IC3MatchNoticeSink
    {
        private readonly C3ClientSession client;
        private readonly UnitControlView unitControl;
        private C3UnitControlLocalization? localization;
        private string localizationLocale;

        private readonly C3Process process;

        public C3MatchNoticeHud(C3Process process, C3ClientSession client, UnitControlView unitControl)
        {
            this.process = process;
            this.client = client;
            this.unitControl = unitControl;
        }

        // A finished upgrade's line also names its cell, so a click selects
        // the building it was made in and outlines the cell, as an action
        // ping's does, where this player still commands the building.
        public void Notification(in C3Notification notification) =>
            unitControl.Notify(Text(notification), C3LogMessages.Kind(notification.Message), notification.Message,
                place: notification.HasPlace
                    ? new C3HudPlace(notification.EntityId, notification.Position, UpgradeCell(notification))
                    : null);

        private string? UpgradeCell(in C3Notification notification)
        {
            if (notification.Message != C3LogMessage.UpgradeDone || notification.EntityId == 0) return null;
            C3ResearchId id = Match.ResearchOrNone(notification.Research);
            return id.IsValid ? "research:" + id : null;
        }

        public void Alarm(Vector2? position)
        {
            if (position is { } point) unitControl.RaiseMinimapAlarm(point);
            client.World.GetExistingSystemManaged<C3ClientAudioPresentationSystem>()?.PlayAlarm();
        }

        // The line takes a click as an event's line with a place does: the
        // view goes to the ping's object, or its point, and an action's cell
        // is outlined where this player commands its object.
        public void Ping(string sender, Color colour, in C3PingSend ping, bool notify, string cell)
        {
            C3HudPlace? place = ping.Plan ? MakerOf(ping, cell)
                // A HUD fact about no object points at the reader's own part
                // of the HUD alone.
                : ping.Kind == C3PingKind.Info && ping.Subject == 0 ? new C3HudPlace(0, default, cell, located: false)
                : new C3HudPlace(ping.Subject, new Vector3(ping.Point.x, 0, ping.Point.y), cell.Length > 0 ? cell : null);
            unitControl.NotifyPlayer(sender, colour, PingText(ping), place);
            if (notify) client.World.GetExistingSystemManaged<C3ClientAudioPresentationSystem>()?.PlayPing();
        }

        // A plan's line takes this player to one of its own objects that make
        // the item, if it commands one; else it takes no click.
        private C3HudPlace? MakerOf(in C3PingSend ping, string cell)
        {
            UnitControlCommandKind kind = ping.Action switch
            {
                C3PingAction.Build => UnitControlCommandKind.Build,
                C3PingAction.Produce => UnitControlCommandKind.Produce,
                _ => UnitControlCommandKind.Research
            };
            return unitControl.TryOwnMaker(new UnitControlCommand(kind, ping.Nation + "/" + ping.Item),
                out ulong maker, out Vector3 position) ? new C3HudPlace(maker, position, cell) : null;
        }

        public void PingRateLimited() => unitControl.Notify(
            unitControl.Text.Key("ui.ping.wait", "Wait before pinging again."), C3NotificationKind.Warning);

        // An action's item, or a pinged object's own kind, as its cell shows it.
        public string PingIcon(in C3PingSend ping)
        {
            C3SelectionUiSystem? ui = client.World.GetExistingSystemManaged<C3SelectionUiSystem>();
            if (ui == null) return string.Empty;
            if (ping.Kind == C3PingKind.Action) return ui.PingIcon(ping.Action, ping.Item);
            if (ping.Kind == C3PingKind.Point && ping.Subject != 0 && ResourceOf(ping.Item) is { } resource)
                return "hud-material://icons.res." + ((int)resource + 1);
            if (ping.Kind != C3PingKind.Point || ping.Subject == 0 || !Named(ping)) return string.Empty;
            bool building = C3WorldCatalogAccess.Get(client.World.EntityManager).NationUnits
                .TryGet(new C3NationUnitId(ping.Nation, ping.Item), out var unit) && unit.Definition.Building;
            return ui.PingIcon(building ? C3PingAction.Build : C3PingAction.Produce, ping.Item);
        }

        private static bool Named(in C3PingSend ping) =>
            !string.IsNullOrWhiteSpace(ping.Nation) && !string.IsNullOrWhiteSpace(ping.Item) && ping.Item != "null";

        public void ShowPings(IReadOnlyList<C3UI.Screens.UnitControl.C3MinimapPing> pings) =>
            unitControl.ShowMinimapPings(pings);

        // The ping's line, chat-like, %from% for its sender: "acme: look
        // here", "acme: Mill", "acme: I'm going to train Peasant". Items go in
        // this reader's language where its catalogs name them, else in the
        // sender's.
        internal string PingText(in C3PingSend ping)
        {
            C3WorldCatalogs catalogs = C3WorldCatalogAccess.Get(client.World.EntityManager);
            string Said(string item) => unitControl.Text.Key("ui.ping.action", "%from%: %item%").Replace("%item%", item);
            if (ping.Kind == C3PingKind.Info) return InfoText(ping);
            if (ping.Kind == C3PingKind.Point && ping.Subject != 0 && ResourceObjectName(ping.Item) is { } resource)
                return Said(resource);
            if (ping.Kind == C3PingKind.Point)
            {
                if (ping.Subject == 0 || !Named(ping) ||
                    !catalogs.NationUnits.TryGet(new C3NationUnitId(ping.Nation, ping.Item), out _))
                    return unitControl.Text.Key("ui.ping.point", "%from%: look here");
                // An object, named as the sender's side saw it and whose it
                // is to this reader.
                string name = Localization.UnitName(ping.Item).TrimEnd('.', ' ');
                string whose = Relation(ping.SubjectSlot) switch
                {
                    1 => unitControl.Text.Key("ui.ping.enemy", "Enemy %item%"),
                    2 => unitControl.Text.Key("ui.ping.allied", "Allied %item%"),
                    _ => "%item%"
                };
                return Said(whose.Replace("%item%", name));
            }
            string item = ping.Label;
            // A recording may hold an item that names nothing here.
            bool named = Named(ping);
            C3Research? research = null;
            switch (named ? ping.Action : C3PingAction.Command)
            {
                case C3PingAction.Build or C3PingAction.Produce when
                    catalogs.NationUnits.TryGet(new C3NationUnitId(ping.Nation, ping.Item), out _):
                    item = Localization.UnitName(ping.Item);
                    break;
                case C3PingAction.Research when catalogs.Research.TryGet(new C3ResearchId(ping.Nation, ping.Item),
                    out research):
                    item = Localization.ResearchName(research);
                    break;
                default:
                    named = false;
                    break;
            }
            // A name ending in an abbreviation's period would end the line
            // twice.
            item = item.TrimEnd('.', ' ');
            if (ping.Plan)
            {
                if (ping.Count > 0)
                    item = unitControl.Text.Key("ui.ping.plan_count", "%count%× %item%")
                        .Replace("%count%", ping.Count.ToString(System.Globalization.CultureInfo.InvariantCulture))
                        .Replace("%item%", item);
                return unitControl.Text.Key("ui.ping.plan", "%from%: I plan %item%").Replace("%item%", item);
            }
            // Any other cell, or an item this reader cannot name, is said as
            // it is.
            if (!named) return Said(item);
            string verb = Verb(ping, research, catalogs);
            // A teammate's object: the sender speaks to its owner, and says
            // nothing of what the owner can pay.
            if (ping.Theirs)
            {
                string owner = OwnerName(ping.SubjectSlot);
                string order = Order(verb);
                return (owner.Length > 0
                        ? unitControl.Text.Key("ui.ping.ally", "%from%: %owner%, %order% %item%").Replace("%owner%", owner)
                        : unitControl.Text.Key("ui.ping.ally_unnamed", "%from%: %order% %item%"))
                    .Replace("%order%", order).Replace("%item%", item);
            }
            string doing = Doing(verb);
            string missing = Missing(ping.Values);
            if (ping.Locked)
            {
                string stock = missing.Length == 0
                    ? unitControl.Text.Key("ui.ping.stock_enough", "I have enough resources")
                    : unitControl.Text.Key("ui.ping.stock_short", "I need %missing%").Replace("%missing%", missing);
                string needs = Needs(ping.Needs, catalogs);
                return (needs.Length > 0
                        ? unitControl.Text.Key("ui.ping.locked", "%from%: I can't %verb% %item% yet (needs %needs%); %stock%")
                            .Replace("%needs%", needs)
                        : unitControl.Text.Key("ui.ping.locked_bare", "%from%: I can't %verb% %item% yet; %stock%"))
                    .Replace("%verb%", doing).Replace("%item%", item).Replace("%stock%", stock);
            }
            // A ping that tells nothing of the sender's stock, such as a
            // cell that costs nothing, names its item alone.
            if (ping.Values.Length == 0) return Said(item);
            return (missing.Length == 0
                    ? unitControl.Text.Key("ui.ping.going", "%from%: I'm going to %verb% %item%")
                    : unitControl.Text.Key("ui.ping.short", "%from%: I don't have enough resources to %verb% %item%: %missing%")
                        .Replace("%missing%", missing))
                .Replace("%verb%", doing).Replace("%item%", item);
        }

        // The verb of an action as its item really is: a peasant builds; a
        // building trains a unit or sows a field; a building's own research
        // upgrades it, the country's researches.
        private static string Verb(in C3PingSend ping, C3Research? research, C3WorldCatalogs catalogs)
        {
            switch (ping.Action)
            {
                case C3PingAction.Build:
                    return "build";
                case C3PingAction.Research:
                    return research is { Scope: C3ResearchScope.Host } ? "upgrade" : "research";
                default:
                    return catalogs.Production.IsField(new C3NationUnitId(ping.Nation, ping.Item)) ? "sow" : "train";
            }
        }

        // The verb as the sender says it of itself, and as it asks an ally.
        private string Doing(string verb) => verb switch
        {
            "build" => unitControl.Text.Key("ui.ping.verb.build", "build"),
            "sow" => unitControl.Text.Key("ui.ping.verb.sow", "sow"),
            "research" => unitControl.Text.Key("ui.ping.verb.research", "research"),
            "upgrade" => unitControl.Text.Key("ui.ping.verb.upgrade", "upgrade"),
            _ => unitControl.Text.Key("ui.ping.verb.train", "train")
        };

        private string Order(string verb) => verb switch
        {
            "build" => unitControl.Text.Key("ui.ping.order.build", "build"),
            "sow" => unitControl.Text.Key("ui.ping.order.sow", "sow"),
            "research" => unitControl.Text.Key("ui.ping.order.research", "research"),
            "upgrade" => unitControl.Text.Key("ui.ping.order.upgrade", "upgrade"),
            _ => unitControl.Text.Key("ui.ping.order.train", "train")
        };

        // "29700 Food, 4700 Gold": only what the sender lacked; empty when
        // it lacked nothing.
        private string Missing(uint[] lacking)
        {
            var missing = new List<string>();
            for (int kind = 0; kind < lacking.Length && kind <= (int)C3ResourceKind.Coal; kind++)
                if (lacking[kind] > 0)
                    missing.Add(lacking[kind].ToString(System.Globalization.CultureInfo.InvariantCulture) + " " +
                        UnitControlTooltips.ResourceLabel(unitControl.Text, (C3ResourceKind)kind));
            return string.Join(", ", missing);
        }

        // The buildings and research the sender still lacks, in this
        // reader's language.
        private string Needs(string[] needs, C3WorldCatalogs catalogs)
        {
            var names = new List<string>();
            foreach (string need in needs)
            {
                int colon = need.IndexOf(':'), slash = need.IndexOf('/');
                if (colon < 0 || slash < colon) continue;
                string nation = need[(colon + 1)..slash], id = need[(slash + 1)..];
                if (need.StartsWith("unit:", StringComparison.Ordinal))
                    names.Add(Localization.UnitName(id).TrimEnd('.', ' '));
                else if (catalogs.Research.TryGet(new C3ResearchId(nation, id), out C3Research? research))
                    names.Add(Localization.ResearchName(research).TrimEnd('.', ' '));
            }
            return string.Join(", ", names);
        }

        // The name this reader knows the slot's player by; empty for none.
        private string OwnerName(uint slot)
        {
            if (slot == 0 || client.Bootstrap is not { } bootstrap) return string.Empty;
            foreach (WorldParticipant participant in bootstrap.Blueprint.Participants)
                if (participant.SlotId.Value == slot)
                    return unitControl.Text.PlayerName(client.Roster, participant.SlotId, participant.DisplayName,
                        process.Settings.Current);
            return string.Empty;
        }

        // A HUD fact as this reader words it.
        private string InfoText(in C3PingSend ping)
        {
            uint[] values = ping.Values;
            uint Value(int index) => index < values.Length ? values[index] : 0;
            string Number(uint value) => value.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (C3PingTopics.TryResource(ping.Item, out C3ResourceKind kind))
            {
                string resource = UnitControlTooltips.ResourceLabel(unitControl.Text, kind);
                string text = Value(1) > 0
                    ? unitControl.Text.Key("ui.ping.resource_upkeep",
                        "%from%: %Resource% %amount%, %gatherers% gathering, upkeep %upkeep%")
                    : unitControl.Text.Key("ui.ping.resource", "%from%: %Resource% %amount%, %gatherers% gathering");
                return unitControl.Text.WithResource(text, resource).Replace("%amount%", ping.Label)
                    .Replace("%gatherers%", Number(Value(0))).Replace("%upkeep%", Number(Value(1)));
            }
            if (C3PingTopics.TryStat(ping.Item, out string hint))
            {
                string stat = unitControl.Text.Key(hint, hint);
                string? unit = UnitNameOf(ping.Subject);
                return (unit == null
                        ? unitControl.Text.Key("ui.ping.stat", "%from%: %stat% %value%")
                        : unitControl.Text.Key("ui.ping.unit_stat", "%from%: %unit%, %stat% %value%").Replace("%unit%", unit))
                    .Replace("%stat%", stat).Replace("%value%", ping.Label);
            }
            return ping.Item switch
            {
                C3PingTopics.Population => unitControl.Text.Key("ui.ping.population", "%from%: population %count% of %limit%")
                    .Replace("%count%", Number(Value(0))).Replace("%limit%", Number(Value(1))),
                C3PingTopics.IdlePeasants => unitControl.Text.Key("ui.ping.idle_peasants", "%from%: %count% idle peasants")
                    .Replace("%count%", Number(Value(0))),
                C3PingTopics.IdleMines => unitControl.Text.Key("ui.ping.idle_mines", "%from%: %count% idle mines")
                    .Replace("%count%", Number(Value(0))),
                _ => unitControl.Text.Key("ui.ping.point", "%from%: look here")
            };
        }

        // The pinged object's kind as this reader's catalogs name it, while
        // its replica stands here; none otherwise.
        private string? UnitNameOf(ulong subject)
        {
            EntityManager entities = client.World.EntityManager;
            if (subject == 0 || client.World.GetExistingSystemManaged<C3ClientReplicationReceiveSystem>() is not { } replication ||
                !replication.TryGetEntity(subject, out Entity entity) || !entities.Exists(entity) ||
                !entities.HasComponent<C3NationUnitIndex>(entity) || !entities.GetComponentData<C3NationUnitIndex>(entity).IsResolved)
                return null;
            return Localization.UnitName(C3WorldCatalogAccess.IdOf(entities, entity).ObjectSid.ToString()).TrimEnd('.', ' ');
        }

        // A tree, stone or deposit by the kind the server named it.
        private string? ResourceObjectName(string item) => item switch
        {
            "surface:wood" => unitControl.Text.Key("ui.ping.object.tree", "Tree"),
            "surface:stone" => unitControl.Text.Key("ui.ping.object.stone", "Stones"),
            "deposit:gold" => unitControl.Text.Key("ui.ping.object.deposit_gold", "Gold deposit"),
            "deposit:iron" => unitControl.Text.Key("ui.ping.object.deposit_iron", "Iron deposit"),
            "deposit:coal" => unitControl.Text.Key("ui.ping.object.deposit_coal", "Coal deposit"),
            _ => null
        };

        private static C3ResourceKind? ResourceOf(string item) => item switch
        {
            "surface:wood" => C3ResourceKind.Wood,
            "surface:stone" => C3ResourceKind.Stone,
            "deposit:gold" => C3ResourceKind.Gold,
            "deposit:iron" => C3ResourceKind.Iron,
            "deposit:coal" => C3ResourceKind.Coal,
            _ => null
        };

        // An object's owner to this reader: 1 an enemy, 2 an ally, 0 its own
        // or a reader with no country.
        private int Relation(uint slot)
        {
            PlayerSlotId reader = client.PrimarySlot;
            if (!reader.IsValid || slot == 0) return 0;
            if (client.ControlledSlots.Contains(new PlayerSlotId(slot))) return 0;
            return C3Diplomacy.IsHostile(client.World.EntityManager, slot, reader.Value) ? 1 : 2;
        }

        // The locale's log.<name> text with its %s1% subject.
        private string Text(in C3Notification notification)
        {
            if (notification.Subject is C3NotificationSubject.ResourcesSent or C3NotificationSubject.ResourcesReceived)
            {
                PlayerSlotId slot = notification.PlayerSlot;
                string player = unitControl.Text.PlayerName(client.Roster, slot,
                    client.Bootstrap!.Blueprint.Participants.First(item => item.SlotId == slot).DisplayName,
                    process.Settings.Current);
                bool sent = notification.Subject == C3NotificationSubject.ResourcesSent;
                return unitControl.Text.WithResource(unitControl.Text.Key(sent ? "ui.transfer.sent_notice" : "ui.transfer.received_notice",
                        sent ? "You sent %amount% %Resource% to %name%." : "%name% sent you %amount% %Resource%."),
                        UnitControlTooltips.ResourceLabel(unitControl.Text, notification.Resource))
                    .Replace("%amount%", notification.Amount.ToString("N0",
                        new System.Globalization.NumberFormatInfo { NumberGroupSeparator = " " }))
                    .Replace("%name%", player);
            }
            // A text per resource: the resource's name declines with the
            // sentence in several locales.
            if (notification.Message == C3LogMessage.NowhereToCarry)
                return notification.Resource switch
                {
                    C3ResourceKind.Food => unitControl.Text.Key("ui.gather.nowhere_to_carry.food",
                        "Peasants have nowhere to carry food."),
                    C3ResourceKind.Wood => unitControl.Text.Key("ui.gather.nowhere_to_carry.wood",
                        "Peasants have nowhere to carry wood."),
                    C3ResourceKind.Stone => unitControl.Text.Key("ui.gather.nowhere_to_carry.stone",
                        "Peasants have nowhere to carry stone."),
                    _ => throw new ArgumentOutOfRangeException(nameof(notification.Resource))
                };
            string key = C3LogMessages.TextKey(notification.Message);
            string subject = notification.Subject switch
            {
                C3NotificationSubject.Object when notification.Message == C3LogMessage.NotEnoughResources =>
                    MissingResources(Match.IdOrNone(notification.Object)),
                C3NotificationSubject.Object or C3NotificationSubject.ObjectPair =>
                    Localization.UnitName(Match.IdOrNone(notification.Object).ObjectSid.ToString()),
                C3NotificationSubject.Research => ResearchName(notification),
                _ => string.Empty
            };
            string other = notification.Subject == C3NotificationSubject.ObjectPair
                ? Localization.UnitName(Match.IdOrNone(notification.OtherObject).ObjectSid.ToString()) : string.Empty;
            return unitControl.Text.Key(key, key).Replace("%s1%", subject).Replace("%s2%", other);
        }

        // The original lists the price of each resource the player lacks;
        // its "not res < cost" reads as always true there, so it listed all
        // six.
        internal string MissingResources(C3NationUnitId product)
        {
            EntityManager entities = client.World.EntityManager;
            using EntityQuery resources = entities.CreateEntityQuery(ComponentType.ReadOnly<C3LocalPlayerResourceState>());
            C3LocalEconomyState? local = C3ClientReplicationReceiveSystem.LocalEconomyOf(entities);
            if (local == null || resources.CalculateEntityCount() != 1) return string.Empty;
            C3PlayerEconomyState economy = local.Player;
            C3LocalPlayerResourceState held = resources.GetSingleton<C3LocalPlayerResourceState>();
            string text = string.Empty;
            C3WorldCatalogs catalogs = C3WorldCatalogAccess.Get(entities);
            foreach (C3ResourceCost cost in C3EconomyRules.CurrentPrice(economy, catalogs, product))
            {
                int available = cost.Kind switch
                {
                    C3ResourceKind.Food => held.Food,
                    C3ResourceKind.Wood => held.Wood,
                    C3ResourceKind.Stone => held.Stone,
                    C3ResourceKind.Gold => held.Gold,
                    C3ResourceKind.Iron => held.Iron,
                    C3ResourceKind.Coal => held.Coal,
                    _ => throw new ArgumentOutOfRangeException(nameof(cost.Kind))
                };
                // The notice comes only from a waiting infinite order, which
                // also waits on the food reserve.
                int needed = cost.Kind == C3ResourceKind.Food && cost.Amount > 0
                    ? Math.Max(cost.Amount, catalogs.Rules.InfiniteOrderFoodReserve)
                    : cost.Amount;
                if (available >= needed) continue;
                if (text.Length > 0) text += ". ";
                text += UnitControlTooltips.ResourceLabel(unitControl.Text, cost.Kind) +
                    (cost.Kind is C3ResourceKind.Wood or C3ResourceKind.Stone ? " - " : ": ") + cost.Amount;
            }
            return text;
        }

        private C3MatchCatalog Match => C3WorldCatalogAccess.Get(client.World.EntityManager).Match;

        private C3UnitControlLocalization Localization
        {
            get
            {
                string locale = process.Settings.Current.Locale;
                if (localization == null || localizationLocale != locale)
                {
                    var sections = ((C3ObjectCatalog)C3WorldCatalogAccess.Get(client.World.EntityManager).Objects).Assets;
                    localization = C3UnitControlLocalization.Load(sections.GameRoot,
                        locale, sections.Addons);
                    localizationLocale = locale;
                }
                return localization;
            }
        }

        private string ResearchName(in C3Notification notification)
        {
            C3ResearchId id = Match.ResearchOrNone(notification.Research);
            string sid = id.ResearchSid.ToString();
            C3ResearchCatalog research = C3WorldCatalogAccess.Get(client.World.EntityManager).Research;
            return research.TryGet(id, out var definition)
                ? Localization.ResearchName(definition)
                : sid;
        }

        // An economy verdict, the server's reply or the client's own refusal
        // of a command it would not send.
        public void ShowEconomyResult(C3EconomyBlockReason reason, C3ConstructionPlacementResult placement)
        {
            switch (reason)
            {
                case C3EconomyBlockReason.None when placement == C3ConstructionPlacementResult.SiteFull:
                    unitControl.Notify(PlacementText(placement), C3NotificationKind.Error);
                    break;
                case C3EconomyBlockReason.None:
                case C3EconomyBlockReason.Rejected:
                    break;
                case C3EconomyBlockReason.InsufficientResources:
                    // The reply names no amounts, so the original's %s1% list stays empty.
                    Log(C3LogMessage.NotEnoughResources);
                    break;
                case C3EconomyBlockReason.PopulationLimit:
                    Log(C3LogMessage.NotEnoughFarms);
                    break;
                case C3EconomyBlockReason.InvalidConstruction when placement != C3ConstructionPlacementResult.Valid:
                    unitControl.Notify(PlacementText(placement), C3NotificationKind.Error);
                    break;
                default:
                    unitControl.Notify(EconomyText(reason), C3NotificationKind.Error);
                    break;
            }
        }

        public void Log(C3LogMessage message, C3HudPlace? place = null)
        {
            string key = C3LogMessages.TextKey(message);
            string text = unitControl.Text.Key(key, key).Replace("%s1%", string.Empty).Replace("%s2%", string.Empty)
                .TrimEnd(':', ' ');
            unitControl.Notify(text, C3LogMessages.Kind(message), message, place: place);
        }

        // The original's text where the original has it (the unit panel
        // hints, and the log text it shows at the object limit); this project's
        // ui.economy.* keys otherwise.
        private string EconomyText(C3EconomyBlockReason reason) => reason switch
        {
            C3EconomyBlockReason.MissingBuilding => unitControl.Text.Key("unitpanel.hint.prerequisitbuildings", "Requires buildings"),
            C3EconomyBlockReason.MissingResearch => unitControl.Text.Key("unitpanel.hint.prerequisitupgrades", "Requires upgrades"),
            C3EconomyBlockReason.ArtilleryLimit => unitControl.Text.Key("unitpanel.hint.artlimit",
                "Limit on artillery pieces reached. You need more artillery depots."),
            C3EconomyBlockReason.WorldObjectLimit => unitControl.Text.Key("log.populationlimitreached", "Unit limit has been reached!"),
            C3EconomyBlockReason.ResearchRunning => unitControl.Text.Key("ui.economy.research_running",
                "Research is already in progress."),
            C3EconomyBlockReason.HostBusy => unitControl.Text.Key("ui.economy.host_busy", "This building is researching."),
            C3EconomyBlockReason.UnsupportedResearch => unitControl.Text.Key("ui.economy.unsupported_research",
                "This research effect is not implemented yet."),
            C3EconomyBlockReason.InvalidConstruction => unitControl.Text.Key("ui.economy.invalid_construction",
                "Cannot build here with the selected workers."),
            C3EconomyBlockReason.QuantityLimit => unitControl.Text.Key("ui.economy.quantity_limit",
                "This unit or building limit has been reached."),
            _ => unitControl.Text.Key("ui.economy.unavailable", "The command is no longer available.")
        };

        // The server's placement verdict, for the cases the client's preview
        // could not see: fog-hidden blockers and units that moved since.
        private string PlacementText(C3ConstructionPlacementResult placement) => placement switch
        {
            C3ConstructionPlacementResult.OutsideMap => unitControl.Text.Key("ui.construction.outside_map",
                "Cannot build outside the map."),
            C3ConstructionPlacementResult.UnevenTerrain => unitControl.Text.Key("ui.construction.uneven_terrain",
                "Cannot build here: the ground is too uneven."),
            C3ConstructionPlacementResult.UnitCollision => unitControl.Text.Key("ui.construction.unit_collision",
                "Cannot build here: units are in the way."),
            C3ConstructionPlacementResult.ResourceCollision => unitControl.Text.Key("ui.construction.resource_collision",
                "Cannot build here: too close to resources."),
            C3ConstructionPlacementResult.BuildingNearby or C3ConstructionPlacementResult.EnemyWall or
                C3ConstructionPlacementResult.WallExists => unitControl.Text.Key("ui.construction.building_nearby",
                    "Cannot build here: too close to a building."),
            C3ConstructionPlacementResult.Unreachable => unitControl.Text.Key("ui.construction.unreachable",
                "The selected workers cannot reach this place."),
            C3ConstructionPlacementResult.NoWater => unitControl.Text.Key("ui.construction.no_water",
                "Cannot build here: no open water nearby."),
            C3ConstructionPlacementResult.SiteFull => unitControl.Text.Key("ui.construction.site_full",
                "No room for more workers at this building."),
            C3ConstructionPlacementResult.WallGap => unitControl.Text.Key("ui.construction.wall_gap",
                "Cannot build here: the wall would leave a narrow gap."),
            _ => unitControl.Text.Key("ui.construction.blocked", "Cannot build here: the place is blocked.")
        };

        public void CommandRejected(in C3CommandRejection rejection)
        {
            string text = rejection.Reason switch
            {
                C3CommandRejectReason.NotControlled => unitControl.Text.Key("ui.command.not_controlled", "Not your units"),
                C3CommandRejectReason.UnknownEntity => unitControl.Text.Key("ui.command.unknown_entity", "No longer in the game"),
                _ => unitControl.Text.Key("ui.command.not_joined", "Not in the match yet")
            };
            unitControl.Notify(rejection.RejectedCount > 0 ? $"{text}: {rejection.RejectedCount}" : text,
                C3NotificationKind.Error);
        }

        public void SquadResult(C3SquadCreationResult result)
        {
            if (result == C3SquadCreationResult.RequireDrummer)
                unitControl.Notify(unitControl.Text.Key("control.btn.createsquad.requiredrummer", "A drummer is required."),
                    C3NotificationKind.Error);
            else if (result == C3SquadCreationResult.RequireMoreUnits)
                unitControl.Notify(unitControl.Text.Key("control.btn.createsquad.requiremoreunits", "More units are required."),
                    C3NotificationKind.Error);
        }

        public void Chat(string sender, Color? colour, string text, bool alliesOnly, string time, string timeTooltip,
            bool notify) => unitControl.AddChatMessage(sender, colour, text, alliesOnly, time, timeTooltip, notify);

        public void ChatCleared() => unitControl.ClearChatMessages();

        public void ChatRateLimited() => unitControl.AddChatNotice(() =>
            unitControl.Text.Key("ui.chat.rate_limited", "Wait before sending another chat message."));

        public void CommandReplied(string text, bool failed) => unitControl.AddChatNotices(text);

        public void ServerChat(string text) =>
            unitControl.AddServerChat(() => $"{unitControl.Text.Key("ui.chat.server", "Server")}: {text}");

        public void ChatHint()
        {
            string key = process.Hotkeys.Hint("interface:chat");
            if (key.Length > 0) unitControl.Notify(
                unitControl.Text.Key("ui.chat.start_hint", "Press %key% to chat").Replace("%key%", key),
                C3NotificationKind.Notice);
        }

        public void PauseChanged(bool paused, string? player, Color? colour, bool timed)
        {
            if (player != null)
                unitControl.AddChatPlayerEvent(player, colour, () => paused
                    ? unitControl.Text.Key("chat.pauseon", "%from% paused the game")
                    : unitControl.Text.Key("chat.pauseoff", "%from% resumed the game"));
            if (timed)
            {
                string time = Clock(SecondsUntil(client.Control.ResumesAt));
                unitControl.AddChatNotice(() => paused
                    ? unitControl.Text.Key("ui.chat.pause_timed", "The game resumes by itself in %time%.").Replace("%time%", time)
                    : unitControl.Text.Key("ui.chat.resumed_by_itself", "The pause ran out: the game resumed by itself."));
            }
            unitControl.Notify(paused
                ? unitControl.Text.Key("text.pause", "Pause")
                : unitControl.Text.Key("ui.match.resumed", "The game resumed."), C3NotificationKind.Notice);
        }

        // The original's pause.limit log message.
        public void PauseRejected(uint wait, bool off) => unitControl.Notify(off
            ? unitControl.Text.Key("ui.match.pauses_off", "The match rules turn pauses off.")
            : unitControl.Text.Key("pause.limit", "You'll be able to use next pause after %value% seconds")
                .Replace("%value%", wait.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            C3NotificationKind.Error);

        private static string Clock(uint seconds) => $"{seconds / 60}:{seconds % 60:00}";

        private static uint SecondsUntil(double? time) => time is { } at
            ? (uint)Math.Max(0, Math.Ceiling(at - Time.realtimeSinceStartupAsDouble))
            : 0;

        public void MatchEndsIn(uint? seconds) => unitControl.ShowMatchEnd(seconds is { } left
            ? unitControl.Text.Key("ui.match.ends_in", "The match ends in %time%")
                .Replace("%time%", Clock(left)) : null);

        public void PlayersDropped(IReadOnlyList<(string Name, uint Seconds)> players)
        {
            var lines = new string[players.Count];
            for (int index = 0; index < lines.Length; index++)
                lines[index] = unitControl.Text.Key("ui.match.player_dropped", "%name% disconnected, surrenders in %time%")
                    .Replace("%name%", players[index].Name).Replace("%time%", Clock(players[index].Seconds));
            unitControl.ShowDropped(lines);
        }

        public void PlayerDefeated(string name, Color colour) => unitControl.NotifyPlayer(name, colour,
            unitControl.Text.Key("ui.match.player_defeated", "%from% has been defeated"));

        public void HostChanged(string name, Color? colour)
        {
            string Template() => unitControl.Text.Key("ui.match.host_changed", "Host changed to %from%");
            unitControl.NotifyPlayer(name, colour ?? Color.white, Template());
            unitControl.AddChatPlayerEvent(name, colour, Template);
        }

        public void WaitingPlayers(List<(string Name, bool Joined)>? players) => unitControl.ShowWaitingPlayers(players);

        public void PausePaper(bool paused, string? player, double? resumesAt) => unitControl.ShowPausePaper(
            !paused ? null : player != null
                ? unitControl.Text.Key("ui.match.paused_by", "Paused: %name%").Replace("%name%", player)
                : unitControl.Text.Key("text.pause", "Pause"), resumesAt, paused && player == null ? ResumeHint() : null);

        // A match only this machine plays offers no Resume in its game menu:
        // the paper names the keys instead, while they resume it, that is
        // while the player's pause alone holds it (C3UIHost.EscapeResumes).
        private string? ResumeHint()
        {
            if (unitControl.Session?.Match.Current is not { IsLocalPlay: true } || client.Control.Holds != C3PauseHolds.Player)
                return null;
            return process.Hotkeys.WithKeys(unitControl.Text.Key("ui.match.pause_resume_keys",
                    "Press %key:game:pause% or Esc to resume")) ??
                unitControl.Text.Key("ui.match.pause_resume_escape", "Press Esc to resume");
        }

        public void SpeedChanged(float speed) =>
            unitControl.Notify(C3MatchSpeedText.Describe(unitControl.Text, speed,
                C3WorldCatalogAccess.Get(client.World.EntityManager).Presets), C3NotificationKind.Notice);

        public void SpeedRejected(C3SetSpeedRejectReason reason) => unitControl.Notify(reason switch
        {
            C3SetSpeedRejectReason.NotHost => unitControl.Text.Key("ui.match.speed_not_host", "Only the host changes the game speed."),
            C3SetSpeedRejectReason.NotAdjustable => unitControl.Text.Key("ui.match.speed_not_adjustable",
                "The match settings fix the game speed."),
            _ => unitControl.Text.Key("ui.match.speed_out_of_range", "That game speed is not available.")
        }, C3NotificationKind.Error);

        // The original logs a player leaving; joining is this project's notice.
        public void ConnectionChanged(string name, bool connected) => unitControl.Notify(connected
            ? unitControl.Text.Key("ui.match.player_joined", "Player %name% has joined").Replace("%name%", name)
            : unitControl.Text.Key("player.leave", "Player %name% has quit").Replace("%name%", name),
            C3NotificationKind.Notice, C3LogMessage.Custom);

        public void BotIdle(string name, Color colour) => unitControl.NotifyPlayer(name, colour,
            unitControl.Text.Key("ui.match.bot_idle", "%from% is not running: the country stands idle"));

        // A Development or Nightly build plays on with another build's server.
        public void ServerBuildDiffers(string build) => unitControl.Notify(unitControl.Text.Key("ui.match.server_version",
            "The match server runs a different game version: play may go wrong"), C3NotificationKind.Notice, C3LogMessage.Custom);

        public void AchievementUnlocked(string id) => unitControl.Notify(
            unitControl.Text.Key("ui.achievements.notice", "Achievement unlocked: %name%")
                .Replace("%name%", unitControl.Text.Key("ui.achievement." + id, id)),
            C3NotificationKind.Notice, C3LogMessage.Custom);

        public void RecordingTrouble(C3RecordingTrouble trouble) => unitControl.Notify(trouble == C3RecordingTrouble.ReplayEnded
            ? unitControl.Text.Key("ui.match.replay_ended", "The disk fell behind: the replay ends here, saves go on")
            : unitControl.Text.Key("ui.match.recording_stopped", "The match recording stopped: nothing more is saved"),
            C3NotificationKind.Error, C3LogMessage.Custom);
    }
}
