// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3Terrain;
using C3UI.Screens.UnitControl;
using C3World;
using C3Objects;
using UnityEngine;

namespace C3Presentation
{
    [DisallowMultipleComponent]
    internal sealed class C3FormationCommandRuntime : MonoBehaviour
    {
        internal C3FormationCommandController? controller;
        private bool hasApplicationFocus;
        private C3Runtime.C3Process? process;

        public void Initialize(
            C3Runtime.C3Process process,
            Transform presentationRoot,
            string gameRoot,
            C3ClientSession client,
            C3GroundProjection projection,
            C3ObjectVisualResolver visualResolver,
            C3ObjectSeason objectSeason,
            UnitControlView unitControl,
            C3MatchNotices notices)
        {
            this.process = process;
            controller = new C3FormationCommandController(
                process,
                presentationRoot,
                gameRoot,
                client,
                projection,
                visualResolver,
                objectSeason,
                unitControl,
                notices);
        }

        public void Shutdown()
        {
            controller?.Dispose();
            controller = null;
        }

        private void Update()
        {
            controller?.Update(hasApplicationFocus || process?.InputFlow != null);
        }

        private void OnEnable()
        {
            hasApplicationFocus = Application.isFocused;
        }

        private void OnApplicationFocus(bool hasFocus)
        {
            hasApplicationFocus = hasFocus;
            if (!hasFocus) controller?.CancelNormalInteraction();
        }

        private void OnDisable()
        {
            controller?.Cancel();
        }
    }
}
