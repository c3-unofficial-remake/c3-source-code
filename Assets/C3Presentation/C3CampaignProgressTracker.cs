// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using UnityEngine;
using C3Runtime;
using C3UI.Screens.Menu;
using C3World;

namespace C3Presentation
{
    internal sealed class C3CampaignProgressTracker : IDisposable
    {
        private readonly C3Process process;
        private readonly C3MatchRuntime matches;
        private Task<Dictionary<string, C3MissionFile>>? missions;
        private string? missionsRoot;
        private bool binding;
        private C3ClientSession? client;
        private C3MissionFile? mission;
        private int difficulty;
        private string profile = string.Empty;
        private bool completed;

        // The campaign mission this session played last, which the Campaign
        // screen opens on, as the original's does after a mission.
        internal string? LastMissionId { get; private set; }

        public C3CampaignProgressTracker(C3Process process, C3MatchRuntime matches)
        {
            this.process = process;
            this.matches = matches;
            matches.Changed += Changed;
        }

        private void Changed(C3Match? match) => Observe(match is ReplayMatch ? null :
            match?.Sessions.OfType<C3ClientSession>().FirstOrDefault());

        internal void Observe(C3ClientSession? next)
        {
            if (client != null)
            {
                client.Mission.StateChanged -= StateChanged;
                client.Players.ResultsChanged -= ResultChanged;
            }
            client = next;
            mission = null;
            binding = false;
            completed = false;
            profile = process.CampaignProgress.ActiveProfile;
            if (client == null) return;
            client.Mission.StateChanged += StateChanged;
            client.Players.ResultsChanged += ResultChanged;
            if (client.Mission.State is { } state) StateChanged(state);
        }

        private void StateChanged(C3MissionStateMessage state)
        {
            if (client == null || client.Players.IsSpectator || state.MissionId.Length == 0 || state.Difficulty < 0) return;
            if (mission == null && !binding)
            {
                binding = true;
                string root = process.Install.ResolveGameRoot();
                string locale = process.Settings.Current.Locale;
                // A failed read, or one of another install, reads again.
                if (missions is { IsFaulted: true } || missionsRoot != root) missions = null;
                missionsRoot = root;
                missions ??= Task.Run(() => C3MissionFiles.Campaigns(root, locale)
                    .SelectMany(campaign => campaign.Missions).ToDictionary(item => item.Id, StringComparer.OrdinalIgnoreCase));
                _ = BindMissionAsync(client, state, profile);
            }
            ResultChanged();
        }

        private async Task BindMissionAsync(C3ClientSession observed, C3MissionStateMessage state, string runProfile)
        {
            try
            {
                Dictionary<string, C3MissionFile> catalog = await missions!;
                if (client != observed || !catalog.TryGetValue(state.MissionId, out C3MissionFile found)) return;
                mission = found;
                LastMissionId = found.Id;
                difficulty = state.Difficulty;
                process.CampaignProgress.RecordAttempt(found.CampaignId, found.Id, runProfile);
                ResultChanged();
            }
            catch (Exception exception) { Debug.LogException(exception); }
        }

        private void ResultChanged()
        {
            if (completed || mission is not { } run || client == null || client.Players.IsSpectator ||
                client.Players.Result != C3PlayerResult.Victorious) return;
            process.CampaignProgress.RecordVictory(run.CampaignId, run.Id, difficulty, profile);
            completed = true;
        }

        public void Dispose()
        {
            matches.Changed -= Changed;
            Observe(null);
        }
    }
}
