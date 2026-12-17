// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections;
using System.Linq.Expressions;
using System.Reflection;
using UnityEditor;
using UnityEngine;

namespace C3Editor
{
    // Unity turns the Game view's Low Resolution Aspect Ratios back on whenever
    // it recreates one (layout load, maximize, reopen), which softens the view
    // on HiDPI displays. The option is internal, so it is pinned off through
    // compiled accessors over Unity's own list of play mode views: a check per
    // editor update costs a property read per open Game view.
    [InitializeOnLoad]
    internal static class C3GameViewResolution
    {
        private static readonly Type? GameView;
        private static readonly IList? Views;
        private static readonly Func<EditorWindow, bool>? IsLowResolution;
        private static readonly Action<EditorWindow>? TurnOff;

        static C3GameViewResolution()
        {
            if (Application.isBatchMode)
            {
                return;
            }

            GameView = typeof(EditorWindow).Assembly.GetType("UnityEditor.GameView");
            PropertyInfo? property = GameView?.GetProperty(
                "lowResolutionForAspectRatios",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            Views = GameView?.BaseType?.GetField(
                "s_PlayModeViews",
                BindingFlags.Static | BindingFlags.NonPublic)?.GetValue(null) as IList;
            if (GameView == null || property == null || Views == null)
            {
                Debug.LogWarning("C3GameViewResolution: this Unity version has no GameView.lowResolutionForAspectRatios");
                return;
            }

            ParameterExpression window = Expression.Parameter(typeof(EditorWindow));
            MemberExpression lowResolution = Expression.Property(
                Expression.Convert(window, GameView),
                property);
            IsLowResolution = Expression.Lambda<Func<EditorWindow, bool>>(lowResolution, window).Compile();
            TurnOff = Expression.Lambda<Action<EditorWindow>>(
                Expression.Assign(lowResolution, Expression.Constant(false)),
                window).Compile();
            EditorApplication.update += Pin;
        }

        private static void Pin()
        {
            for (int i = 0; i < Views!.Count; i++)
            {
                if (Views[i] is EditorWindow view && view != null &&
                    view.GetType() == GameView && IsLowResolution!(view))
                {
                    TurnOff!(view);
                }
            }
        }
    }
}
