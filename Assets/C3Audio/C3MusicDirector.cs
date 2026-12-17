// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace C3Audio
{
    internal sealed class C3MusicDirector
    {
        private const float CombatEligibilitySeconds = 400f;
        private const float CombatDurationSeconds = 200f;
        private const float NationalFadeOutSeconds = 3f;
        private const float CombatFadeInSeconds = 5f;

        private C3SoundCatalog catalog;
        private readonly C3AudioVoicePool voices;
        private C3SoundDefinition[] countryTracks =
            Array.Empty<C3SoundDefinition>();
        private C3AudioChannel nationalVoice;
        private C3AudioChannel combatVoice;
        private MusicMode mode;
        private int countryTrackIndex;
        private float nationalPlaybackSeconds;
        private float transitionStartedAt;
        private float combatEndsAt;

        public C3MusicDirector(C3SoundCatalog sourceCatalog, C3AudioVoicePool pool)
        {
            catalog = sourceCatalog;
            voices = pool;
            nationalVoice = pool.MusicA;
            combatVoice = pool.MusicB;
        }

        public void UseCatalog(C3SoundCatalog sourceCatalog) => catalog = sourceCatalog;

        public void SetMenu()
        {
            StopMusic();
            mode = MusicMode.Menu;
            nationalVoice.Play(
                catalog.ResolveRole("menu music"),
                shouldLoop: true);
        }

        public void SetLoading()
        {
            StopMusic();
            mode = MusicMode.Loading;
        }

        public void BeginGameplay(
            IReadOnlyList<string> nationMusic,
            string localMusic)
        {
            StopMusic();
            List<C3SoundDefinition> tracks = new(
                nationMusic.Count);
            foreach (string music in nationMusic)
            {
                if (catalog.TryResolve(
                        music,
                        out C3SoundDefinition definition) &&
                    definition.Bus == C3AudioBus.Music)
                {
                    tracks.Add(definition);
                }
            }

            countryTracks = tracks.ToArray();
            if (countryTracks.Length == 0)
            {
                throw new InvalidDataException(
                    "No country music is defined by the selected " +
                    "Cossacks installation.");
            }

            countryTrackIndex = Array.FindIndex(
                countryTracks,
                track => track.Name.Equals(
                    localMusic,
                    StringComparison.OrdinalIgnoreCase));
            if (countryTrackIndex < 0)
            {
                countryTrackIndex = 0;
            }

            // The match's first alarm turns to battle at once, as the
            // original's never-set national start does; the throttle applies
            // from the first return to national music.
            nationalPlaybackSeconds = CombatEligibilitySeconds;
            mode = MusicMode.National;
            PlayCountryTrack();
        }

        // An alarm (C3MatchNotices) may turn the music to battle.
        public void NotifyAlarm(float now)
        {
            if (mode != MusicMode.National ||
                nationalPlaybackSeconds < CombatEligibilitySeconds)
            {
                return;
            }

            mode = MusicMode.EnteringCombat;
            transitionStartedAt = now;
            combatEndsAt = now + CombatDurationSeconds;
            combatVoice.Play(
                catalog.ResolveRole("battle music"),
                shouldLoop: true,
                volumeScale: 0f);
        }

        public void Update(float now, float deltaTime)
        {
            switch (mode)
            {
                case MusicMode.Menu:
                case MusicMode.Loading:
                    return;
                case MusicMode.National:
                    nationalPlaybackSeconds += deltaTime;
                    if (!nationalVoice.IsPlayingOrLoading)
                    {
                        countryTrackIndex = (countryTrackIndex + 1) %
                            countryTracks.Length;
                        PlayCountryTrack();
                    }

                    return;
                case MusicMode.EnteringCombat:
                    nationalPlaybackSeconds += deltaTime;
                    float nationalFade = Mathf.Clamp01(
                        (now - transitionStartedAt) / NationalFadeOutSeconds);
                    float combatFade = Mathf.Clamp01(
                        (now - transitionStartedAt) / CombatFadeInSeconds);
                    nationalVoice.SetGain(1f - nationalFade);
                    combatVoice.SetGain(combatFade);
                    if (nationalFade >= 1f)
                    {
                        nationalVoice.Stop();
                    }

                    if (combatFade >= 1f)
                    {
                        mode = MusicMode.Combat;
                    }

                    return;
                case MusicMode.Combat:
                    if (now >= combatEndsAt)
                    {
                        // Timed from the battle's start. The original compares
                        // against the national track's start instead, which
                        // is already older than this window when battle
                        // begins, so its battle music ends on the next
                        // progress tick.
                        combatVoice.Stop();
                        SwapMusicVoices();
                        nationalPlaybackSeconds = 0f;
                        mode = MusicMode.National;
                        countryTrackIndex = (countryTrackIndex + 1) %
                            countryTracks.Length;
                        PlayCountryTrack();
                    }

                    return;
                default:
                    throw new ArgumentOutOfRangeException();
            }
        }

        private void PlayCountryTrack()
        {
            nationalVoice.Play(
                countryTracks[countryTrackIndex],
                shouldLoop: false);
        }

        private void StopMusic()
        {
            voices.MusicA.Stop();
            voices.MusicB.Stop();
        }

        private void SwapMusicVoices()
        {
            (nationalVoice, combatVoice) = (combatVoice, nationalVoice);
        }

        private enum MusicMode : byte
        {
            Loading,
            Menu,
            National,
            EnteringCombat,
            Combat
        }
    }
}
