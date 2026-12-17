// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Globalization;
using System.Linq;
using C3Lobby;
using C3UI.Controls;
using C3UI.Localization;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Screens.Lobby
{
    // Create Game, the password prompt and Join by IP: small dialogs on paper
    // over the screen.
    public sealed partial class C3MultiplayerScreen
    {
        private void CloseOverlay()
        {
            dialog?.Close();
            dialog = null;
        }

        private C3LobbyDialog OpenDialog(string title)
        {
            CloseOverlay();
            dialog = new C3LobbyDialog(text.Translate(title));
            dialog.AddToClassList("c3-multiplayer-dialog");
            // Not Resources.Load: the screen's UXML has an inline style sheet at
            // the same resource path.
            dialog.styleSheets.Add(Resources.LoadAll<StyleSheet>("C3MultiplayerScreen").Single(sheet => sheet.name == "C3MultiplayerScreen"));
            C3Paper paper = dialog.Q<C3Paper>("paper");
            paper.style.width = StyleKeyword.Auto;
            dialog.Q<C3Flex>("content").style.width = StyleKeyword.Auto;
            C3Flex layout = paper.Children().OfType<C3Flex>().First();
            layout.Padding = new C3Insets(C3Space.Inset, C3Space.None);
            layout.Gap = C3Space.Block;
            dialog.Show(Host);
            return dialog;
        }

        private static C3Input Input(C3Flex form, string name, string title, string value = "", bool password = false,
            int maxLength = 64)
        {
            var row = new C3Flex { Direction = C3FlexDirection.Row, Gap = C3Space.Inset, Align = C3FlexAlign.Center };
            row.style.minHeight = C3Size.Row;
            var label = new C3LocalizedLabel(title);
            label.style.unityTextAlign = TextAnchor.MiddleRight;
            row.Add(label);
            var input = new C3Input { name = name, value = value, isPasswordField = password };
            input.Q<TextField>().maxLength = maxLength;
            input.style.width = 240;
            input.style.flexShrink = 0;
            row.Add(input);
            form.Add(row);
            return input;
        }

        private static C3Flex DialogForm(C3LobbyDialog overlay)
        {
            var form = new C3Flex { Gap = C3Space.Gap, Align = C3FlexAlign.End,
                Padding = new C3Insets(C3Space.None, C3Space.Gap) };
            form.AddToClassList("c3-multiplayer-dialog-form");
            overlay.Add(form);
            return form;
        }

        private static Label Error(C3Flex form, string text)
        {
            var error = new C3LocalizedLabel(text) { name = "error" };
            error.AddToClassList("c3-multiplayer-dialog-error");
            error.style.display = DisplayStyle.None;
            form.Add(error);
            return error;
        }

        private static C3Button Confirm(C3Flex form, string name, string caption)
        {
            var button = new C3Button(caption) { name = name, Size = C3ButtonSize.Large };
            button.style.alignSelf = Align.Center;
            button.style.marginTop = (float)C3Space.Gap;
            form.Add(button);
            return button;
        }

        // The room's address as host:port; the lobby port is chosen when the
        // room opens, so it is part of what the host passes on.
        private void OpenJoinByAddress()
        {
            C3LobbyDialog overlay = OpenDialog("@ui.multiplayer.join_ip");
            C3Flex form = DialogForm(overlay);
            C3Input address = Input(form, "address", "@ui.lobby.address",
                mode == C3MultiplayerMode.Lan ? Selected?.Key ?? string.Empty : string.Empty);
            C3Input password = Input(form, "password", "@internet.pass", password: true,
                maxLength: C3LobbyState.MaximumPasswordLength);
            Label error = Error(form, "@ui.lobby.bad_address");
            Confirm(form, "connect", "@btn.connect").clicked += () =>
            {
                string text = address.value.Trim();
                int separator = text.LastIndexOf(':');
                if (separator <= 0 || !ushort.TryParse(text[(separator + 1)..], NumberStyles.None,
                        CultureInfo.InvariantCulture, out ushort port) || port == 0)
                {
                    error.style.display = DisplayStyle.Flex;
                    return;
                }

                CloseOverlay();
                JoinAddressRequested?.Invoke(text[..separator].Trim('[', ']'), port, password.value);
            };
        }

        private void OpenCreate()
        {
            C3LobbyDialog overlay = OpenDialog("@menu.btn.createroom");
            C3Flex form = DialogForm(overlay);
            C3Input game = Input(form, "game-name", "@ui.multiplayer.room", DefaultGameName,
                maxLength: C3LobbyState.MaximumGameNameLength);
            C3Input password = Input(form, "password", "@internet.pass", password: true,
                maxLength: C3LobbyState.MaximumPasswordLength);
            C3Button create = Confirm(form, "confirm-create", "@menu.btn.createroom");
            create.SetEnabled(!string.IsNullOrWhiteSpace(game.value));
            game.RegisterValueChangedCallback(_ => create.SetEnabled(!string.IsNullOrWhiteSpace(game.value)));
            create.clicked += () =>
            {
                CloseOverlay();
                CreateRequested?.Invoke(game.value.Trim(), password.value);
            };
        }

        private void JoinSelected()
        {
            if (Selected is { } selected) Join(selected);
        }

        private void Join(C3MultiplayerRoom listed)
        {
            if (listed.BuildRefused) ShowStatus(OtherBuildText(listed));
            if (listed is not { Joinable: true } room) return;
            if (!room.Password)
            {
                JoinRequested?.Invoke(room, string.Empty);
                return;
            }

            C3LobbyDialog overlay = OpenDialog("@menu.btn.joinroom");
            C3Flex form = DialogForm(overlay);
            form.Add(new Label(room.Name) { enableRichText = false });
            C3Input password = Input(form, "password", "@internet.pass", password: true,
                maxLength: C3LobbyState.MaximumPasswordLength);
            Confirm(form, "connect", "@btn.connect").clicked += () =>
            {
                CloseOverlay();
                JoinRequested?.Invoke(room, password.value);
            };
        }

        private void WatchSelected()
        {
            if (Selected is { } selected) Watch(selected);
        }

        private void Watch(C3MultiplayerRoom listed)
        {
            if (listed.BuildRefused) ShowStatus(OtherBuildText(listed));
            if (listed is not { Watchable: true } room) return;
            if (room.Spectators != C3World.C3SpectatorsRule.Password)
            {
                WatchRequested?.Invoke(room, string.Empty);
                return;
            }

            C3LobbyDialog overlay = OpenDialog("@ui.load_game.watch");
            C3Flex form = DialogForm(overlay);
            form.Add(new Label(room.Name) { enableRichText = false });
            C3Input password = Input(form, "password", "@internet.pass", password: true,
                maxLength: C3LobbyState.MaximumPasswordLength);
            Confirm(form, "connect", "@btn.connect").clicked += () =>
            {
                CloseOverlay();
                WatchRequested?.Invoke(room, password.value);
            };
        }
    }
}
