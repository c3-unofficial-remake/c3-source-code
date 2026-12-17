// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3Gameplay;
using C3UI.Screens.UnitControl;
using C3World;
using Unity.Entities;
using C3Replication;

namespace C3Objects
{
    public partial class C3SelectionUiSystem
    {
        private bool Controls(Entity entity) => EntityManager.HasComponent<WorldEntityOwner>(entity) &&
            LocalPlayer.Controls.Contains(EntityManager.GetComponentData<WorldEntityOwner>(entity).SlotId);

        // Selection in the original is owner-only. The
        // allied inspection extension follows the server's owner-data grant.
        private bool CanInspectCommands(Entity entity)
        {
            C3LocalPlayer player = LocalPlayer;
            if (player.IsSpectator || Controls(entity)) return true;
            if (!EntityManager.HasComponent<WorldEntityOwner>(entity)) return false;
            return OwnerEconomy(entity) != null;
        }

        private C3LocalEconomyState? OwnerEconomy(Entity entity) =>
            entity != Entity.Null && EntityManager.Exists(entity) && EntityManager.HasComponent<WorldEntityOwner>(entity)
                ? C3ClientReplicationReceiveSystem.EconomyOf(EntityManager,
                    EntityManager.GetComponentData<WorldEntityOwner>(entity).SlotId.Value) : null;

        // Predictions hold only the viewer's own orders; another player's
        // queue is the replicated one, head first.
        private C3QueuedProduct Queued(Entity producer, C3NationUnitId product)
        {
            if (Controls(producer)) return Predictions?.Queued(producer, product) ?? default;
            var queued = new C3QueuedProduct { Product = product };
            if (!EntityManager.HasBuffer<C3ProductionReplicaEntry>(producer)) return queued;
            bool head = true;
            foreach (C3ProductionReplicaEntry entry in EntityManager.GetBuffer<C3ProductionReplicaEntry>(producer))
            {
                bool live = entry.Count > 0 || entry.Repeat;
                if (entry.Product.Equals(product))
                {
                    queued.Count = entry.Count;
                    queued.Repeat = entry.Repeat;
                    queued.IsActive = head && live;
                }
                head &= !live;
            }
            if (queued.IsActive && EntityManager.HasComponent<C3ProductionReplicaState>(producer) &&
                EntityManager.GetComponentData<C3ProductionReplicaState>(producer) is var state && state.Product.Equals(product))
                queued.ProgressRatio = state.ProgressRatio;
            return queued;
        }

        // Another player's panel looks exactly as its owner sees it; it only
        // takes no input. Type entries narrow the local selection, which
        // needs no control; a spectator also browses the formation and
        // market choices, which stay local.
        private IReadOnlyList<UnitControlCommandState> InspectCommands(
            IReadOnlyList<UnitControlCommandState> commands, bool readOnly)
        {
            if (!readOnly) return commands;
            bool spectator = LocalPlayer.IsSpectator;
            var result = new UnitControlCommandState[commands.Count];
            for (int index = 0; index < commands.Count; index++)
            {
                UnitControlCommandState command = commands[index];
                result[index] = !command.Visible || command.Command.Kind == UnitControlCommandKind.SelectionType ||
                    spectator && command.Command.Kind is UnitControlCommandKind.FormationShape or
                        UnitControlCommandKind.FormationSize or UnitControlCommandKind.Market
                    ? command
                    : new UnitControlCommandState(Process.Hotkeys, command.Id, command.Title, command.Icon, command.Description,
                        command.Enabled, command.Count, interactive: false, command.Progress, command.IconOpacity,
                        command.MaskOpacity, command.LevelIcon, command.Tooltip, command.Selected, command.Badge,
                        command.Shortcut, command.ShowProgress, command.HotkeyId, command.Owner, command.Command,
                        command.LimitReached, hotkey: command.Hotkey);
            }
            return result;
        }
    }
}
