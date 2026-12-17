// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;
using Unity.Mathematics;
using UnityEngine;

namespace C3Presentation
{
    internal enum C3ShotLightKind : byte
    {
        Musket,
        Cannon
    }

    // The shot light enhancement: each musket or cannon shot lights the
    // ground and troops around it for a few tenths of a second. Shots close
    // in place and time share one flash, which grows brighter with each
    // towards a ceiling, so a volley of hundreds stays within the shader's
    // fixed capacity and never washes out.
    internal sealed class C3ShotLights
    {
        // The shader's C3_SHOT_LIGHT_CAPACITY.
        public const int Capacity = 64;

        private static readonly int CountId = Shader.PropertyToID("_C3ShotLightCount");
        private static readonly int LightsId = Shader.PropertyToID("_C3ShotLights");
        private static readonly int ColorsId = Shader.PropertyToID("_C3ShotLightColors");
        private static readonly int LightDiffuseId = Shader.PropertyToID("_C3LightDiffuse");
        private static readonly int LightDirectionId = Shader.PropertyToID("_C3LightDirection");
        private static readonly int LightAmbientId = Shader.PropertyToID("_C3LightAmbient");

        // Powder flame: warm, a little orange.
        private static readonly float3 FlameColor = new(1f, 0.6f, 0.28f);

        // A shot joins a flash of its kind begun this recently and within its
        // radius instead of starting its own: a volley lights a band along its
        // rank, never one wash over the field.
        private const float JoinSeconds = 0.12f;

        private readonly List<Flash> flashes = new(Capacity);
        private readonly Vector4[] lights = new Vector4[Capacity];
        private readonly Vector4[] colors = new Vector4[Capacity];

        public int Count => flashes.Count;

        public void Add(float3 muzzle, float3 forward, C3ShotLightKind kind, float now)
        {
            Profile profile = Profile.Of(kind);
            // The flame burns ahead of the muzzle: the shooter's front catches
            // it, the ground and the ranks around carry it.
            float3 center = muzzle + forward * profile.Lead;
            int nearest = -1;
            float nearestDistance = float.MaxValue;
            float reach = profile.Radius;
            for (int index = 0; index < flashes.Count; index++)
            {
                Flash flash = flashes[index];
                if (flash.Kind != kind || now - flash.Started > JoinSeconds) continue;
                float distance = math.distance(flash.Center, center);
                if (distance <= reach && distance < nearestDistance)
                {
                    nearest = index;
                    nearestDistance = distance;
                }
            }

            if (nearest >= 0)
            {
                Flash joined = flashes[nearest];
                joined.Center = (joined.Center * joined.Shots + center) / (joined.Shots + 1);
                joined.Shots++;
                flashes[nearest] = joined;
                return;
            }

            var added = new Flash { Center = center, Kind = kind, Shots = 1, Started = now };
            if (flashes.Count < Capacity)
            {
                flashes.Add(added);
                return;
            }

            // Full: the faintest flash makes way.
            int faintest = 0;
            float faintestLevel = float.MaxValue;
            for (int index = 0; index < flashes.Count; index++)
            {
                float level = flashes[index].Intensity(now);
                if (level < faintestLevel)
                {
                    faintest = index;
                    faintestLevel = level;
                }
            }

            flashes[faintest] = added;
        }

        public void Render(float now)
        {
            float gain = DaylightGain();
            int count = 0;
            for (int index = flashes.Count - 1; index >= 0; index--)
            {
                Flash flash = flashes[index];
                if (now - flash.Started >= flash.Profile.Rise + flash.Profile.Fade || now < flash.Started)
                {
                    flashes.RemoveAt(index);
                    continue;
                }

                float radius = flash.Radius;
                lights[count] = new Vector4(flash.Center.x, flash.Center.y, flash.Center.z, radius * radius);
                float3 color = FlameColor * (flash.Intensity(now) * gain);
                colors[count] = new Vector4(color.x, color.y, color.z, 0f);
                count++;
            }

            Shader.SetGlobalVectorArray(LightsId, lights);
            Shader.SetGlobalVectorArray(ColorsId, colors);
            Shader.SetGlobalFloat(CountId, count);
        }

        public void Clear()
        {
            flashes.Clear();
            Shader.SetGlobalFloat(CountId, 0f);
        }

        // A flash in full sun barely shows; at dusk and at night it carries.
        // Scales by how bright the open ground is lit: the sun or moon by its
        // height, and the ambient light.
        private static float DaylightGain()
        {
            Vector4 sun = Shader.GetGlobalVector(LightDiffuseId);
            float height = math.saturate(Shader.GetGlobalVector(LightDirectionId).y);
            Vector4 ambient = Shader.GetGlobalVector(LightAmbientId);
            float brightness = Luminance(sun) * height + Luminance(ambient);
            return math.lerp(1f, 0.4f, math.saturate((brightness - 0.5f) / 0.9f));

            static float Luminance(Vector4 color) => 0.2126f * color.x + 0.7152f * color.y + 0.0722f * color.z;
        }

        private struct Flash
        {
            public float3 Center;
            public C3ShotLightKind Kind;
            public int Shots;
            public float Started;

            public Profile Profile => Profile.Of(Kind);

            // More shots reach a little further, up to a quarter again.
            public float Radius => Profile.Radius * math.min(1.25f, math.sqrt(Shots));

            // A quick smooth rise, then a decay that eases to nothing; more
            // shots approach the kind's ceiling instead of summing.
            public float Intensity(float now)
            {
                Profile profile = Profile;
                float age = now - Started;
                float envelope = age < profile.Rise
                    ? math.smoothstep(0f, profile.Rise, age)
                    : math.pow(math.saturate(1f - (age - profile.Rise) / profile.Fade), 2f);
                float level = profile.Ceiling * (1f - math.exp(-Shots * profile.Strength / profile.Ceiling));
                return envelope * level;
            }
        }

        private readonly struct Profile
        {
            private static readonly Profile Musket = new(radius: 2.2f, strength: 1f, ceiling: 2f,
                rise: 0.04f, fade: 0.32f, lead: 1f);
            private static readonly Profile Cannon = new(radius: 5f, strength: 2.5f, ceiling: 3.5f,
                rise: 0.05f, fade: 0.55f, lead: 1.6f);

            private Profile(float radius, float strength, float ceiling, float rise, float fade, float lead)
            {
                Radius = radius;
                Strength = strength;
                Ceiling = ceiling;
                Rise = rise;
                Fade = fade;
                Lead = lead;
            }

            public float Radius { get; }
            // One shot's intensity, before the ceiling bends it.
            public float Strength { get; }
            public float Ceiling { get; }
            public float Rise { get; }
            public float Fade { get; }
            public float Lead { get; }

            public static Profile Of(C3ShotLightKind kind) => kind == C3ShotLightKind.Cannon ? Cannon : Musket;
        }
    }
}
