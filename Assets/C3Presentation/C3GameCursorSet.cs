// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using C3Runtime;
using C3UI;
using UnityEngine;

namespace C3Presentation
{
    internal enum C3GameCursorKind : byte
    {
        Default,
        Attack,
        Capture,
        CaptureAttack,
        SetRally,
        Wait,
        Artillery,
        Patrol,
        Guard,
        NotGuard,
        GatherFood,
        GatherWood,
        GatherStone,
        Construct,
        GoInside,
        // A window's grips over the interface.
        Move,
        ResizeNwse,
        ResizeNesw,
        // A lone ferry's move order lands it.
        Boarding
    }

    // The process's one hardware cursor, and the set whose cursor it shows.
    internal sealed class C3HardwareCursor
    {
        private C3GameCursorSet? owner;

        internal C3GameCursorKind? Kind { get; private set; }
        internal Texture2D? Texture { get; private set; }
        internal Vector2 Hotspot { get; private set; }

        internal void Show(C3GameCursorSet set, C3GameCursorKind kind, Texture2D texture, Vector2 hotspot)
        {
            Cursor.SetCursor(texture, hotspot, CursorMode.Auto);
            owner = set;
            Kind = kind;
            Texture = texture;
            Hotspot = hotspot;
        }

        // Back to the system cursor, unless another set's shows.
        internal void Release(C3GameCursorSet set)
        {
            if (owner != set) return;
            Cursor.SetCursor(null, Vector2.zero, CursorMode.Auto);
            owner = null;
            Kind = null;
            Texture = null;
        }
    }

    internal sealed class C3GameCursorSet : IDisposable
    {
        private const int DefaultCursorSize = 32;
        // Conservative portable policy, not a reported GPU or OS hardware maximum.
        private const int LargestPortableCursorSize = 64;
        private const int MaximumCachedScaledCursors = 16;
        [C3Runtime.C3ProcessShared("constant table")]
        private static readonly int[] CursorScaleSteps = { 16, 32, 48, 64 };
        private readonly Dictionary<C3GameCursorKind, CursorDefinition> cursors;
        private C3GameCursorKind? current;
        private int currentSize;
        private readonly Dictionary<ScaledCursorKey, CursorDefinition> scaled = new();
        private readonly LinkedList<ScaledCursorKey> scaledOrder = new();

        private readonly C3Process process;

        public C3GameCursorSet(C3Process process, string gameRoot)
        {
            this.process = process;
            // A cursor the install lacks or keeps broken is left out: it
            // shows the default one, or the system's without that.
            cursors = new Dictionary<C3GameCursorKind, CursorDefinition?>
            {
                [C3GameCursorKind.Default] = Load(gameRoot, "cursor default", 0, 0),
                [C3GameCursorKind.Attack] = Load(gameRoot, "cursor attack", 2, 3),
                [C3GameCursorKind.Capture] = Load(gameRoot, "cursor capture", 3, 3),
                [C3GameCursorKind.CaptureAttack] = Load(gameRoot, "cursor captureattack", 2, 8, 64),
                [C3GameCursorKind.SetRally] = Load(gameRoot, "cursor default", 0, 0),
                [C3GameCursorKind.Wait] = Load(gameRoot, "cursor wait", 15, 15),
                [C3GameCursorKind.Patrol] = Load(gameRoot, "cursor patrol", 1, 1),
                [C3GameCursorKind.Artillery] = Load(gameRoot, "cursor artillery", 3, 3),
                [C3GameCursorKind.Guard] = Load(gameRoot, "cursor guardactive", 1, 1),
                [C3GameCursorKind.NotGuard] = Load(gameRoot, "cursor guardnotactive", 1, 1),
                [C3GameCursorKind.GatherFood] = Load(
                    gameRoot,
                    "cursor gainfood",
                    1,
                    1),
                [C3GameCursorKind.GatherWood] = Load(
                    gameRoot,
                    "cursor gainwood",
                    2,
                    1),
                [C3GameCursorKind.GatherStone] = Load(
                    gameRoot,
                    "cursor gainstone",
                    1,
                    1),
                [C3GameCursorKind.Construct] = Load(
                    gameRoot,
                    "cursor construct",
                    1,
                    1),
                [C3GameCursorKind.GoInside] = Load(
                    gameRoot,
                    "cursor gotomine",
                    1,
                    1),
                [C3GameCursorKind.Boarding] = LoadResource("C3Window/cursor.board", 1, 1),
                [C3GameCursorKind.Move] = LoadResource("C3Window/cursor.move", 16, 16),
                [C3GameCursorKind.ResizeNwse] = LoadResource("C3Window/cursor.resize.nwse", 16, 16),
                // The same art mirrored, for a grip in a window's top-right corner.
                [C3GameCursorKind.ResizeNesw] = LoadResource("C3Window/cursor.resize.nwse", 16, 16, mirror: true)
            }.Where(cursor => cursor.Value != null).ToDictionary(cursor => cursor.Key, cursor => cursor.Value!.Value);
            PrepareScale();
            process.UiScale.Changed += PrepareScale;
        }

        // A cursor as the hardware one shows it, one texture pixel per screen
        // pixel, as a followed replay player's cursor is drawn.
        internal (Texture2D Texture, Vector2 Hotspot)? Drawn(C3GameCursorKind kind)
        {
            if (!cursors.ContainsKey(kind)) return null;
            CursorDefinition cursor = Sized(kind, CursorSize(kind));
            return (cursor.Texture, cursor.Hotspot);
        }

        private CursorDefinition Sized(C3GameCursorKind kind, int size) =>
            size == cursors[kind].Texture.width ? cursors[kind] : ScaledCursor(kind, size);

        private int CursorSize(C3GameCursorKind kind) => process.Settings.Current.ScaleCursorWithInterface
            ? NearestCursorScale(Mathf.RoundToInt(cursors[kind].Texture.width * process.UiScale.Multiplier))
            : cursors[kind].Texture.width;

        private void PrepareScale()
        {
            if (current.HasValue) Set(current.Value);
        }

        private int NearestCursorScale(int requestedSize)
        {
            requestedSize = Mathf.Min(requestedSize, LargestPortableCursorSize);
            int nearest = CursorScaleSteps[0];
            foreach (int size in CursorScaleSteps)
            {
                if (Mathf.Abs(size - requestedSize) <= Mathf.Abs(nearest - requestedSize)) nearest = size;
            }
            return nearest;
        }

        public void Set(C3GameCursorKind kind)
        {
            if (!cursors.ContainsKey(kind))
            {
                if (kind != C3GameCursorKind.Default && cursors.ContainsKey(C3GameCursorKind.Default))
                {
                    Set(C3GameCursorKind.Default);
                    return;
                }
                process.Cursor.Release(this);
                current = null;
                return;
            }

            int size = CursorSize(kind);
            if (current == kind && currentSize == size)
            {
                return;
            }

            CursorDefinition cursor = Sized(kind, size);
            process.Cursor.Show(this, kind, cursor.Texture, cursor.Hotspot);
            current = kind;
            currentSize = size;
        }

        private CursorDefinition ScaledCursor(C3GameCursorKind kind, int size)
        {
            var key = new ScaledCursorKey(kind, size);
            if (scaled.TryGetValue(key, out CursorDefinition existing))
            {
                scaledOrder.Remove(key);
                scaledOrder.AddLast(key);
                return existing;
            }

            CursorDefinition source = cursors[kind];
            int sourceSize = source.Texture.width;
            Color32[] sourcePixels = source.Texture.GetPixels32();
            Color32[] pixels = new Color32[size * size];
            for (int y = 0; y < size; y++)
                for (int x = 0; x < size; x++)
                    pixels[y * size + x] = sourcePixels[Mathf.Min(sourceSize - 1, y * sourceSize / size) *
                        sourceSize + Mathf.Min(sourceSize - 1, x * sourceSize / size)];
            var texture = C3GeneratedObject.Mark(new Texture2D(size, size, TextureFormat.RGBA32, false)
            {
                name = source.Texture.name, filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp
            });
            texture.SetPixels32(pixels);
            texture.Apply(false, false);
            var scaledCursor = new CursorDefinition(texture, source.Hotspot * (size / (float)sourceSize));
            if (scaled.Count == MaximumCachedScaledCursors)
            {
                ScaledCursorKey oldest = scaledOrder.First!.Value;
                C3GeneratedObject.Destroy(scaled[oldest].Texture);
                scaled.Remove(oldest);
                scaledOrder.RemoveFirst();
            }
            scaled.Add(key, scaledCursor);
            scaledOrder.AddLast(key);
            return scaledCursor;
        }

        public void Dispose()
        {
            process.UiScale.Changed -= PrepareScale;
            foreach (CursorDefinition cursor in scaled.Values) C3GeneratedObject.Destroy(cursor.Texture);
            scaled.Clear();
            scaledOrder.Clear();
            process.Cursor.Release(this);
            foreach (CursorDefinition cursor in cursors.Values)
            {
                C3GeneratedObject.Destroy(cursor.Texture);
            }

            cursors.Clear();
            current = null;
        }

        private static CursorDefinition? Load(
            string gameRoot,
            string fileName,
            int hotspotX,
            int hotspotY,
            int originalSize = DefaultCursorSize)
        {
            C3DecodedBitmap bitmap;
            try
            {
                string path = C3Assets.C3AssetSet.ForGameRoot(gameRoot).Named(fileName);
                bitmap = C3BitmapReader.ReadBmp(
                    path,
                    C3BitmapOrigin.BottomLeft);
                if (bitmap.Width != originalSize || bitmap.Height != originalSize)
                {
                    throw new InvalidDataException(
                        $"Cossacks cursor {fileName} must be {originalSize} by {originalSize} pixels.");
                }
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException)
            {
                Debug.LogWarning($"The {fileName} is left out: {exception.Message}");
                return null;
            }

            Color32[] pixels = new Color32[bitmap.Pixels.Length];
            for (int index = 0; index < pixels.Length; index++)
            {
                C3Rgba32 pixel = bitmap.Pixels[index];
                pixels[index] = new Color32(
                    pixel.R,
                    pixel.G,
                    pixel.B,
                    pixel.A);
            }

            Texture2D texture = C3GeneratedObject.Mark(new Texture2D(
                bitmap.Width,
                bitmap.Height,
                TextureFormat.RGBA32,
                mipChain: false,
                linear: false)
            {
                name = $"C3 Cursor {Path.GetFileNameWithoutExtension(fileName)}",
                filterMode = FilterMode.Point,
                wrapMode = TextureWrapMode.Clamp
            });
            texture.SetPixels32(pixels);
            texture.Apply(updateMipmaps: false, makeNoLongerReadable: false);
            return new CursorDefinition(
                texture,
                new Vector2(hotspotX, hotspotY));
        }

        // A cursor the original lacks, from this project's resources; a copy,
        // so Dispose destroys it as it does the others.
        private static CursorDefinition LoadResource(string path, int hotspotX, int hotspotY, bool mirror = false)
        {
            Texture2D source = Resources.Load<Texture2D>(path)
                ?? throw new InvalidOperationException($"The cursor {path} is missing.");
            Texture2D texture = C3GeneratedObject.Mark(UnityEngine.Object.Instantiate(source));
            if (mirror)
            {
                Color32[] pixels = texture.GetPixels32();
                var flipped = new Color32[pixels.Length];
                for (int y = 0; y < texture.height; y++)
                    Array.Copy(pixels, y * texture.width, flipped, (texture.height - 1 - y) * texture.width, texture.width);
                texture.SetPixels32(flipped);
                texture.Apply();
            }
            return new CursorDefinition(texture, new Vector2(hotspotX, hotspotY));
        }

        private readonly struct CursorDefinition
        {
            public CursorDefinition(Texture2D texture, Vector2 hotspot)
            {
                Texture = texture;
                Hotspot = hotspot;
            }

            public Texture2D Texture { get; }
            public Vector2 Hotspot { get; }
        }

        private readonly struct ScaledCursorKey : IEquatable<ScaledCursorKey>
        {
            public ScaledCursorKey(C3GameCursorKind kind, int size)
            {
                Kind = kind;
                Size = size;
            }

            private C3GameCursorKind Kind { get; }
            private int Size { get; }

            public bool Equals(ScaledCursorKey other) => Kind == other.Kind && Size == other.Size;

            public override bool Equals(object? obj) => obj is ScaledCursorKey other && Equals(other);

            public override int GetHashCode() => HashCode.Combine(Kind, Size);
        }

    }
}
