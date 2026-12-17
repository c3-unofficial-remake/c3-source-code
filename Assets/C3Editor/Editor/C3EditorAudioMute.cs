// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using C3Presentation;
using UnityEditor;
using UnityEngine;

// A batch-mode editor (the Unity CLI's, a CI runner's) keeps the speakers
// silent: its mix stays muted, as with the Game view's Mute Audio, through
// domain reloads and Play Mode. A recording needs the mix, so any editor
// unmutes it while C3AudioCapture holds it, when the output device gets
// nothing, and mutes it again before the speakers could get it back.
// C3_EDITOR_AUDIO=1 lets a batch editor be heard.
// The project's Disable Unity Audio would silence builds too, and a
// recording with it.
[InitializeOnLoad]
internal static class C3EditorAudioMute
{
    private static bool mutedBeforeRecording;

    static C3EditorAudioMute()
    {
        C3AudioCapture.Started += Unmute;
        C3AudioCapture.Stopping += Remute;
        EditorApplication.playModeStateChanged += _ => Keep();
        Keep();
    }

    internal static bool MutesBatchEditor =>
        Application.isBatchMode && Environment.GetEnvironmentVariable("C3_EDITOR_AUDIO") != "1";

    private static void Keep()
    {
        if (MutesBatchEditor && !C3AudioCapture.Active) EditorUtility.audioMasterMute = true;
    }

    private static void Unmute()
    {
        mutedBeforeRecording = EditorUtility.audioMasterMute;
        EditorUtility.audioMasterMute = false;
    }

    private static void Remute() => EditorUtility.audioMasterMute = mutedBeforeRecording || MutesBatchEditor;
}
