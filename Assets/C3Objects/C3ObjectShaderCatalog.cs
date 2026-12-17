// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using C3Assets;

namespace C3Objects
{
    internal enum C3ObjectShaderProfile
    {
        VertexLit,
        PixelLit,
        Rim,
        Environment,
        NormalMapped,
        NormalMappedEnvironment,
        Tree,
        Building,
        Unit,
        BoneMask,
        Fx
    }

    internal readonly struct C3ObjectShaderDefinition
    {
        public C3ObjectShaderDefinition(
            string gameShaderName,
            C3ObjectShaderProfile profile,
            bool usesTeamColor,
            bool receivesShadows)
        {
            GameShaderName = gameShaderName;
            Profile = profile;
            UsesTeamColor = usesTeamColor;
            ReceivesShadows = receivesShadows;
        }

        public string GameShaderName { get; }
        public C3ObjectShaderProfile Profile { get; }
        public bool UsesTeamColor { get; }
        public bool ReceivesShadows { get; }

        public static C3ObjectShaderDefinition Default => new(
            "default",
            C3ObjectShaderProfile.PixelLit,
            usesTeamColor: false,
            receivesShadows: true);
    }

    internal sealed class C3ObjectShaderCatalog
    {
        private readonly IReadOnlyList<C3ObjectShaderDefinition> shaders;

        // custom: the registry's custom shaders, in the order actors index them by.
        public C3ObjectShaderCatalog(IReadOnlyList<C3ShaderRow> custom)
        {
            C3ObjectShaderDefinition[] loaded = new C3ObjectShaderDefinition[custom.Count];
            for (int index = 0; index < custom.Count; index++)
            {
                C3ShaderRow shader = custom[index];
                string vertex = ShaderFileName(shader.Vertex);
                string fragment = ShaderFileName(shader.Fragment);
                C3ObjectShaderProfile profile = shader.Profile;
                bool usesTeamColor = UsesUniform(shader, "custColor") ||
                    profile == C3ObjectShaderProfile.Building ||
                    profile == C3ObjectShaderProfile.Unit;
                bool receivesShadows = shader.Shadowed &&
                    profile != C3ObjectShaderProfile.BoneMask &&
                    profile != C3ObjectShaderProfile.Fx;
                loaded[index] = new C3ObjectShaderDefinition(
                    $"{vertex} -> {fragment}",
                    profile,
                    usesTeamColor,
                    receivesShadows);
            }

            shaders = Array.AsReadOnly(loaded);
        }

        public C3ObjectShaderDefinition Resolve(C3ActorRow actor, bool skinned)
        {
            if (actor.ShaderLods == null)
            {
                return C3ObjectShaderDefinition.Default;
            }

            foreach (C3ActorShaderLodRow lod in actor.ShaderLods)
            {
                int shaderId = skinned ? lod.ShaderID : lod.ShaderIDNoBones;
                if (shaderId < 0)
                {
                    shaderId = lod.ShaderID;
                }

                if (shaderId >= 0 && shaderId < shaders.Count)
                {
                    return shaders[shaderId];
                }
            }

            return C3ObjectShaderDefinition.Default;
        }

        private static bool UsesUniform(C3ShaderRow shader, string name)
        {
            if (shader.Uniforms == null)
            {
                return false;
            }

            foreach (string uniform in shader.Uniforms)
            {
                if (uniform.Equals(name, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        private static string ShaderFileName(C3AssetPath shader)
        {
            return Path.GetFileName(shader.Value).ToLowerInvariant();
        }
    }
}
