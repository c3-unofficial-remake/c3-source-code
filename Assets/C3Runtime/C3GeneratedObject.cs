// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using UnityEngine;

namespace C3Runtime
{
    public static class C3GeneratedObject
    {
        public const HideFlags HideFlags =
            UnityEngine.HideFlags.DontSaveInEditor |
            UnityEngine.HideFlags.DontSaveInBuild;

        public static T Mark<T>(T value) where T : Object
        {
            value.hideFlags = HideFlags;
            return value;
        }

        public static void MarkHierarchy(GameObject root)
        {
            SetHierarchyHideFlags(root, HideFlags);
        }

        public static void SetHierarchyHideFlags(GameObject root, HideFlags hideFlags)
        {
            if (root == null)
            {
                return;
            }

            foreach (Transform transform in root.GetComponentsInChildren<Transform>(
                         includeInactive: true))
            {
                transform.gameObject.hideFlags = hideFlags;
                foreach (Component component in transform.GetComponents<Component>())
                {
                    component.hideFlags = hideFlags;
                }
            }
        }

        public static void Destroy(Object? value)
        {
            if (value == null)
            {
                return;
            }

            if (Application.isPlaying)
            {
                Object.Destroy(value);
            }
            else
            {
                Object.DestroyImmediate(value);
            }
        }
    }
}
