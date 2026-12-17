// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.IO;
using C3Materials;
using C3Assets;

namespace C3LensFlares
{
    internal sealed class C3LensFlareImage
    {
        internal C3LensFlareImage(
            string path,
            float brightness,
            float gamma,
            bool disabled)
        {
            Path = path;
            Brightness = brightness;
            Gamma = gamma;
            Disabled = disabled;
        }

        public string Path { get; }

        public float Brightness { get; }

        public float Gamma { get; }

        public bool Disabled { get; }
    }

    internal sealed class C3LensFlareCatalog
    {
        private C3LensFlareCatalog(
            C3LensFlareImage glow,
            C3LensFlareImage glowSecondary,
            C3LensFlareImage rays,
            C3LensFlareImage ring,
            C3LensFlareImage generatedSecondary,
            C3LensFlareImage[] secondaries)
        {
            Glow = glow;
            GlowSecondary = glowSecondary;
            Rays = rays;
            Ring = ring;
            GeneratedSecondary = generatedSecondary;
            Secondaries = secondaries;
        }

        public C3LensFlareImage Glow { get; }

        public C3LensFlareImage GlowSecondary { get; }

        public C3LensFlareImage Rays { get; }

        public C3LensFlareImage Ring { get; }

        public C3LensFlareImage GeneratedSecondary { get; }

        public C3LensFlareImage[] Secondaries { get; }

        public static C3LensFlareCatalog Load(string gameRoot, string configurationPath)
        {
            if (string.IsNullOrWhiteSpace(configurationPath))
            {
                throw new InvalidDataException(
                    "Cossacks map lens flare configuration path is empty");
            }

            C3LensFlareRow document = default;
            foreach (C3LensFlareRow row in C3Assets.C3AssetSet.ForGameRoot(gameRoot).Of("scenery").LensFlares)
                if (new C3AssetPath(row.Key).Equals(new C3AssetPath(configurationPath))) document = row;
            if (document.Key == null) throw new FileNotFoundException("Cossacks lens flare configuration was not found", configurationPath);
            if (document.Error != null) throw new InvalidDataException(document.Error);
            C3LensFlareImage glow = MapImage(document.Glow);
            return new C3LensFlareCatalog(
                glow,
                MapImage(document.GlowSecondary),
                MapImage(document.Rays),
                MapImage(document.Ring),
                MapImage(document.GeneratedSecondary),
                new[]
                {
                    MapImage(document.Secondary0),
                    MapImage(document.Secondary1),
                    MapImage(document.Secondary2),
                    MapImage(document.Secondary3),
                    MapImage(document.Secondary4),
                    MapImage(document.Secondary5)
                });
        }

        private static C3LensFlareImage MapImage(C3LensFlareImageRow document)
        {
            if (!document.Image.IsValid)
            {
                throw new InvalidDataException(
                    "Cossacks lens flare image path is empty");
            }

            return new C3LensFlareImage(
                document.Image.Path.Value ??
                    throw new InvalidDataException("Lens flare image path is missing"),
                document.Brightness,
                document.Gamma,
                document.Disabled);
        }
    }
}
