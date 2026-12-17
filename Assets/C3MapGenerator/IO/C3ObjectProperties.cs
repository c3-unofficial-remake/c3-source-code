// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace C3MapGenerator.IO
{
    public readonly struct C3ScaleBounds
    {
        public C3ScaleBounds(
            float minimumX,
            float maximumX,
            float minimumY,
            float maximumY,
            float minimumZ,
            float maximumZ,
            bool useRandomRange = false)
        {
            MinimumX = minimumX;
            MaximumX = maximumX;
            MinimumY = minimumY;
            MaximumY = maximumY;
            MinimumZ = minimumZ;
            MaximumZ = maximumZ;
            UseRandomRange = useRandomRange;
        }

        public float MinimumX { get; }
        public float MaximumX { get; }
        public float MinimumY { get; }
        public float MaximumY { get; }
        public float MinimumZ { get; }
        public float MaximumZ { get; }
        public bool UseRandomRange { get; }

        public static C3ScaleBounds Exact(float x, float y, float z)
        {
            return new C3ScaleBounds(x, x, y, y, z, z, false);
        }

        public C3Vector3 Midpoint => new(
            C3Numeric.F32((MinimumX + MaximumX) * 0.5),
            C3Numeric.F32((MinimumY + MaximumY) * 0.5),
            C3Numeric.F32((MinimumZ + MaximumZ) * 0.5));
    }

    public readonly struct C3Vector3
    {
        public C3Vector3(float x, float y, float z)
        {
            X = x;
            Y = y;
            Z = z;
        }

        public float X { get; }
        public float Y { get; }
        public float Z { get; }
    }

    public sealed class C3ObjectProperties
    {
        internal C3ObjectProperties(
            bool collisionEnabled,
            float defaultScaleX,
            float defaultScaleY,
            float defaultScaleZ,
            bool randomScale,
            float minimumScaleFactor,
            float maximumScaleFactor)
        {
            CollisionEnabled = collisionEnabled;
            DefaultScaleX = defaultScaleX;
            DefaultScaleY = defaultScaleY;
            DefaultScaleZ = defaultScaleZ;
            RandomScale = randomScale;
            MinimumScaleFactor = minimumScaleFactor;
            MaximumScaleFactor = maximumScaleFactor;
        }

        public bool CollisionEnabled { get; }
        public float DefaultScaleX { get; }
        public float DefaultScaleY { get; }
        public float DefaultScaleZ { get; }
        public bool RandomScale { get; }
        public float MinimumScaleFactor { get; }
        public float MaximumScaleFactor { get; }
    }

    public sealed class C3ObjectPropertyLibrary
    {
        private readonly Dictionary<string, C3GeneratorObjectRow> rows =
            new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> propertyFiles =
            new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> stemFiles =
            new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, C3ObjectProperties> loaded =
            new(StringComparer.OrdinalIgnoreCase);

        // The base names' parts that keep an object's own scale (C3GeneratorLibraryRow.ExactScaleNames).
        private readonly string[] exactScaleNames;

        public C3ObjectPropertyLibrary(string gameRoot) : this(C3GeneratorStage.For(gameRoot).Library)
        {
        }

        private C3ObjectPropertyLibrary(C3GeneratorLibraryRow library) : this(library.Objects, library.ExactScaleNames)
        {
        }

        // objects: every environment prop, in the order of its file's name.
        internal C3ObjectPropertyLibrary(IReadOnlyList<C3GeneratorObjectRow> objects, string[] exactScaleNames)
        {
            this.exactScaleNames = exactScaleNames;
            foreach (C3GeneratorObjectRow row in objects)
            {
                rows[row.Stem] = row;
                stemFiles[row.Stem] = row.Stem;
                if (row.BaseName.Length > 0 && !propertyFiles.ContainsKey(row.BaseName))
                {
                    propertyFiles.Add(row.BaseName, row.Stem);
                }
            }
        }

        public C3ObjectProperties Load(string basename)
        {
            string key = basename.ToLowerInvariant();
            if (loaded.TryGetValue(key, out C3ObjectProperties? properties))
            {
                return properties;
            }

            string? path = ResolvePath(key);
            properties = path != null
                ? ParseProperties(path)
                : DefaultProperties();
            loaded.Add(key, properties);
            return properties;
        }

        public C3ScaleBounds ScaleBounds(
            string basename,
            float rawX,
            float rawY,
            float rawZ)
        {
            string name = basename.ToLowerInvariant();
            foreach (string exact in exactScaleNames)
            {
                if (name.Contains(exact, StringComparison.Ordinal)) return C3ScaleBounds.Exact(rawX, rawY, rawZ);
            }

            C3ObjectProperties properties = Load(basename);
            float minimum = C3Numeric.F32(properties.DefaultScaleX * properties.MinimumScaleFactor);
            float midpoint = C3Numeric.F32(
                properties.DefaultScaleX *
                C3Numeric.F32((properties.MinimumScaleFactor + properties.MaximumScaleFactor) * 0.5));
            float maximum = C3Numeric.F32(properties.DefaultScaleX * properties.MaximumScaleFactor);
            bool useRandomRange = properties.RandomScale &&
                C3Numeric.F32(Math.Abs(maximum - minimum)) > C3Numeric.F32(midpoint * 0.05);

            float minimumX;
            float maximumX;
            float minimumY;
            float maximumY;
            float minimumZ;
            float maximumZ;
            if (useRandomRange && rawX < minimum)
            {
                minimumX = minimumY = minimum;
                maximumX = maximumY = midpoint;
                minimumZ = minimum;
                maximumZ = midpoint;
            }
            else if (useRandomRange && rawX > maximum)
            {
                minimumX = minimumY = midpoint;
                maximumX = maximumY = maximum;
                minimumZ = midpoint;
                maximumZ = maximum;
            }
            else
            {
                minimumX = maximumX = rawX;
                minimumY = maximumY = rawY;
                minimumZ = maximumZ = rawZ;
            }

            if (properties.DefaultScaleZ != properties.DefaultScaleX)
            {
                float ratio = C3Numeric.F32(properties.DefaultScaleZ / properties.DefaultScaleX);
                minimumZ = C3Numeric.F32(minimumZ * ratio);
                maximumZ = C3Numeric.F32(maximumZ * ratio);
            }

            return new C3ScaleBounds(
                minimumX,
                maximumX,
                minimumY,
                maximumY,
                minimumZ,
                maximumZ,
                useRandomRange);
        }

        private C3ObjectProperties ParseProperties(string path)
        {
            C3GeneratorObjectRow row = rows[path];
            if (row.Error != null) throw new InvalidDataException(row.Error);
            return new C3ObjectProperties(
                row.CollisionEnabled,
                row.DefaultScaleX,
                row.DefaultScaleY,
                row.DefaultScaleZ,
                row.RandomScale,
                row.MinimumScaleFactor,
                row.MaximumScaleFactor);
        }

        private string? ResolvePath(string key)
        {
            string candidate = key;
            while (candidate.Length > 0)
            {
                if (propertyFiles.TryGetValue(candidate, out string path))
                {
                    return path;
                }

                int separator = candidate.LastIndexOf('.');
                if (separator < 0)
                {
                    return stemFiles.TryGetValue(key, out string? stemPath) ? stemPath : null;
                }

                candidate = candidate.Substring(0, separator);
            }

            return null;
        }

        private static C3ObjectProperties DefaultProperties()
        {
            return new C3ObjectProperties(true, 0.5f, 0.5f, 0.5f, false, 1f, 1f);
        }
    }
}
