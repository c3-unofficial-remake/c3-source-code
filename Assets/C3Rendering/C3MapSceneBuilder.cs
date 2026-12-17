// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using C3Runtime;
using C3Terrain;
using UnityEngine;

namespace C3Rendering
{
    public static class C3MapSceneBuilder
    {
        public static C3MapSceneInstance Build(
            C3Process process,
            Transform parent,
            string mapPath,
            C3MapCameraBlock cameraBlock,
            C3MapEnvironment environment,
            Camera targetCamera,
            bool applyTargetCamera = true)
        {
            GameObject root = new("C3 Lights");
            root.transform.SetParent(parent, worldPositionStays: false);
            C3MapSceneInstance instance = new(
                process,
                root,
                targetCamera,
                cameraBlock.MainCamera);
            try
            {
                for (int index = 0; index < environment.Lights.Count; index++)
                {
                    Light light = BuildLight(
                        root.transform,
                        environment.Lights[index],
                        index);
                    instance.AddLight(light);
                    if (index == 0)
                    {
                        instance.SetMainLight(light);
                    }
                }

                if (applyTargetCamera)
                {
                    instance.ApplyMainCamera();
                }

                C3GeneratedObject.MarkHierarchy(root);
                Debug.Log(
                    $"Loaded {instance.Lights.Count} lights from {Path.GetFileName(mapPath)}",
                    root);
                return instance;
            }
            catch
            {
                instance.Destroy();
                throw;
            }
        }

        internal static Light BuildLight(
            Transform parent,
            C3EnvironmentLight source,
            int index)
        {
            GameObject gameObject = new(string.IsNullOrEmpty(source.Name)
                ? $"Light {index}"
                : source.Name);
            gameObject.transform.SetParent(parent, worldPositionStays: false);
            Light light = gameObject.AddComponent<Light>();
            light.type = source.LightStyle switch
            {
                0 => LightType.Spot,
                1 => LightType.Point,
                2 => LightType.Directional,
                _ => throw new InvalidDataException(
                    $"Invalid Cossacks 3 light style: {source.LightStyle}")
            };
            light.enabled = source.Shining;
            light.color = new Color(
                source.Diffuse.x,
                source.Diffuse.y,
                source.Diffuse.z,
                1f).gamma;
            light.intensity = 1f;
            light.range = 1000f;
            light.spotAngle = source.SpotCutoff < 180f
                ? Mathf.Clamp(source.SpotCutoff * 2f, 1f, 179f)
                : 179f;
            light.shadows = LightShadows.None;

            Vector3 spotDirection = ToUnity(source.SpotDirection);
            if (light.type == LightType.Directional)
            {
                gameObject.transform.localPosition = Vector3.zero;
                gameObject.transform.localRotation = DirectionRotation(
                    -spotDirection);
            }
            else
            {
                gameObject.transform.localPosition = ToUnity(source.Position);
                if (light.type == LightType.Spot)
                {
                    gameObject.transform.localRotation = DirectionRotation(
                        spotDirection);
                }
            }

            return light;
        }

        private static Quaternion DirectionRotation(Vector3 forward)
        {
            Vector3 normalized = forward.sqrMagnitude > 0.000001f
                ? forward.normalized
                : Vector3.forward;
            Vector3 up = Mathf.Abs(Vector3.Dot(normalized, Vector3.up)) > 0.99f
                ? Vector3.forward
                : Vector3.up;
            return Quaternion.LookRotation(normalized, up);
        }

        private static Vector3 ToUnity(Vector4 value)
        {
            return new Vector3(value.x, value.y, -value.z);
        }
    }

    [Serializable]
    public sealed class C3MapSceneInstance
    {
        [NonSerialized] private readonly C3Process process;
        [SerializeField] private GameObject? root;
        [SerializeField] private Camera? targetCamera;
        [SerializeField] private Vector3 mainTarget;
        [SerializeField] private Vector3 mainPosition;
        [SerializeField] private Vector3 mainUp;
        [SerializeField] private float mainCameraFocalLength;
        [SerializeField] private float mainCameraDepthOfView;
        [SerializeField] private Vector3 previousCameraPosition;
        [SerializeField] private Quaternion previousCameraRotation;
        [SerializeField] private bool previousOrthographic;
        [SerializeField] private float previousFieldOfView;
        [SerializeField] private float previousOrthographicSize;
        [SerializeField] private float previousNearClipPlane;
        [SerializeField] private float previousFarClipPlane;
        [SerializeField] private List<Light> lights = new();
        [SerializeField] private C3TerrainCameraController? targetController;
        [SerializeField] private bool createdTargetController;
        [SerializeField] private bool previousFocalProjectionEnabled;
        [SerializeField] private float previousProjectionFocalLength;
        [SerializeField] private float previousProjectionDepthOfView;
        [SerializeField] private bool targetStateCaptured;
        [SerializeField] private bool cameraApplied;

        internal C3MapSceneInstance(
            C3Process process,
            GameObject root,
            Camera targetCamera,
            C3MapMainCamera main)
        {
            this.process = process;
            this.root = root;
            this.targetCamera = targetCamera;
            mainTarget = main.Target;
            mainPosition = main.Position;
            mainUp = main.Up;
            mainCameraFocalLength = main.FocalLength;
            mainCameraDepthOfView = main.DepthOfView;
        }

        public IReadOnlyList<Light> Lights => lights;

        [field: SerializeField]
        public Light? MainLight { get; private set; }

        internal void AddLight(Light light)
        {
            lights.Add(light);
        }

        internal void SetMainLight(Light light)
        {
            MainLight = light;
        }

        public void ApplyMainCamera()
        {
            if (targetCamera == null)
            {
                return;
            }

            CaptureTargetState();
            EnsureTargetController();
            Vector3 target = ToUnity(mainTarget);
            Vector3 position = ToUnity(mainTarget + mainPosition);
            Vector3 forward = target - position;
            Vector3 up = ToUnity(mainUp);
            targetCamera.transform.SetPositionAndRotation(
                position,
                Quaternion.LookRotation(forward.normalized, up.normalized));
            targetCamera.orthographic = false;
            if (targetController != null)
            {
                targetController.SetFocalProjection(
                    mainCameraFocalLength,
                    mainCameraDepthOfView);
                targetController.SyncTransform();
                targetController.CaptureDefaultView();
            }
            else
            {
                C3TerrainCameraController.ApplyFocalProjection(
                    targetCamera,
                    mainCameraFocalLength,
                    mainCameraDepthOfView);
            }

            cameraApplied = true;
        }

        public void Destroy()
        {
            RestoreTargetCamera();
            if (createdTargetController)
            {
                C3GeneratedObject.Destroy(targetController);
            }

            targetController = null;
            createdTargetController = false;
            cameraApplied = false;
            targetStateCaptured = false;
            C3GeneratedObject.Destroy(root);
            root = null;
            lights.Clear();
            MainLight = null;
        }

        private void EnsureTargetController()
        {
            if (targetCamera == null)
            {
                return;
            }

            if (targetController == null)
            {
                targetController = targetCamera.GetComponent<
                    C3TerrainCameraController>();
            }

            if (targetController == null)
            {
                targetController = targetCamera.gameObject.AddComponent<
                    C3TerrainCameraController>();
                createdTargetController = true;
            }

            targetController.Initialize(process);
        }

        private void CaptureTargetState()
        {
            if (targetStateCaptured || targetCamera == null)
            {
                return;
            }

            targetController = targetCamera.GetComponent<
                C3TerrainCameraController>();
            previousCameraPosition = targetCamera.transform.position;
            previousCameraRotation = targetCamera.transform.rotation;
            previousOrthographic = targetCamera.orthographic;
            previousFieldOfView = targetCamera.fieldOfView;
            previousOrthographicSize = targetCamera.orthographicSize;
            previousNearClipPlane = targetCamera.nearClipPlane;
            previousFarClipPlane = targetCamera.farClipPlane;
            if (targetController != null)
            {
                previousFocalProjectionEnabled =
                    targetController.FocalProjectionEnabled;
                previousProjectionFocalLength = targetController.ProjectionFocalLength;
                previousProjectionDepthOfView = targetController.ProjectionDepthOfView;
            }

            targetStateCaptured = true;
        }

        public void RestoreTargetCamera()
        {
            if (!cameraApplied)
            {
                return;
            }

            if (targetCamera != null)
            {
                EnsureTargetController();
                targetCamera.transform.SetPositionAndRotation(
                    previousCameraPosition,
                    previousCameraRotation);
                targetCamera.orthographic = previousOrthographic;
                targetCamera.fieldOfView = previousFieldOfView;
                targetCamera.orthographicSize = previousOrthographicSize;
                targetCamera.nearClipPlane = previousNearClipPlane;
                targetCamera.farClipPlane = previousFarClipPlane;
                if (targetController != null)
                {
                    targetController.RestoreFocalProjection(
                        previousFocalProjectionEnabled,
                        previousProjectionFocalLength,
                        previousProjectionDepthOfView);
                    targetController.SyncTransform();
                }
            }

            cameraApplied = false;
        }

        private static Vector3 ToUnity(Vector3 value)
        {
            return new Vector3(value.x, value.y, -value.z);
        }
    }
}
