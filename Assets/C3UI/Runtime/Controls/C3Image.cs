// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using C3UI.Assets;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Controls
{
    public enum C3ImageMode
    {
        Stretch,
        Tile
    }

    public enum C3BackgroundSize { Default, Native, Stretch, AutoWidth, AutoHeight, Contain }

    [UxmlElement]
    public partial class C3Image : VisualElement
    {
#if UNITY_EDITOR
        [C3Runtime.C3ProcessShared("the UI Builder preview's assets: the preview has no runtime root")]
        private static Func<C3UiAssetProvider?>? editorAssetProvider;
#endif
        private string source = string.Empty;
        private C3ImageMode horizontalMode;
        private C3ImageMode verticalMode;
        private Color tint = Color.white;
        private C3BackgroundSize backgroundSize;
        private Vector2 backgroundPosition;
        private Vector4 sourceInsets;
        private bool original;
        private bool pixelAligned;
        private IVisualElementScheduledItem? pixelAlignmentSchedule;
        private Rect alignedWorldRect;
        private float alignedPixelsPerPoint;

        [UxmlAttribute("pixel-aligned")]
        public bool PixelAligned
        {
            get => pixelAligned;
            set
            {
                pixelAligned = value;
                if (value)
                {
                    pixelAlignmentSchedule ??= schedule.Execute(UpdatePixelAlignment).Every(16);
                    pixelAlignmentSchedule.Resume();
                }
                else pixelAlignmentSchedule?.Pause();
                MarkDirtyRepaint();
            }
        }

        private void UpdatePixelAlignment()
        {
            // Ancestor transforms can change without invalidating this element's mesh.
            Rect world = this.LocalToWorld(contentRect);
            if (world == alignedWorldRect && scaledPixelsPerPoint == alignedPixelsPerPoint) return;
            alignedWorldRect = world;
            alignedPixelsPerPoint = scaledPixelsPerPoint;
            MarkDirtyRepaint();
        }

        // Pixels excluded from the source's left, top, right and bottom edges.
        [UxmlAttribute("source-insets")]
        public Vector4 SourceInsets
        {
            get => sourceInsets;
            set { sourceInsets = value; MarkDirtyRepaint(); }
        }

        // Draws the source as the game's own files define it, whatever an
        // override puts in its place (C3UiAssetProvider.TryResolveOriginal).
        [UxmlAttribute("original")]
        public bool Original
        {
            get => original;
            set { original = value; MarkDirtyRepaint(); }
        }

        [UxmlAttribute("background-size")]
        public C3BackgroundSize BackgroundSize
        {
            get => backgroundSize;
            set { backgroundSize = value; MarkDirtyRepaint(); }
        }

        // CSS percentage positioning: zero is left/top, one is right/bottom.
        [UxmlAttribute("background-position")]
        public Vector2 BackgroundPosition
        {
            get => backgroundPosition;
            set { backgroundPosition = value; MarkDirtyRepaint(); }
        }

        public C3Image()
        {
            pickingMode = PickingMode.Ignore;
            generateVisualContent += GenerateVisualContent;
        }

        [UxmlAttribute("source")]
        public string Source
        {
            get => source;
            set
            {
                // Command panels re-apply every slot on each selection change.
                if (source == (value ?? string.Empty)) return;
                source = value ?? string.Empty;
                MarkDirtyRepaint();
            }
        }

        [UxmlAttribute("horizontal-mode")]
        public C3ImageMode HorizontalMode
        {
            get => horizontalMode;
            set
            {
                horizontalMode = value;
                MarkDirtyRepaint();
            }
        }

        [UxmlAttribute("vertical-mode")]
        public C3ImageMode VerticalMode
        {
            get => verticalMode;
            set
            {
                verticalMode = value;
                MarkDirtyRepaint();
            }
        }

        [UxmlAttribute("tint")]
        public Color Tint
        {
            get => tint;
            set
            {
                tint = value;
                MarkDirtyRepaint();
            }
        }

#if UNITY_EDITOR
        public static void SetEditorAssetProvider(
            Func<C3UiAssetProvider?>? provider)
        {
            editorAssetProvider = provider;
        }

        internal static C3UiAssetProvider? GetEditorAssetProvider() =>
            editorAssetProvider?.Invoke();
#endif

        private C3UiAssetProvider? RootAssetProvider => GetFirstAncestorOfType<C3ControlsRoot>()?.AssetProvider;

        // Its source resolves through its controls root, without the editor's
        // fallback that hides a tree outside any root.
        internal bool Resolves() => RootAssetProvider?.TryResolve(source, out _) == true;

        private void GenerateVisualContent(MeshGenerationContext context)
        {
            // No source draws nothing, so a picture set as the background
            // (C3CommandSlot.Preview) shows; an unknown one is marked missing.
            if (source.Length == 0) return;
            Rect destination = contentRect;
            if (pixelAligned && panel != null)
            {
                // Thin bitmap frames must start and end on screen pixels so
                // point sampling cannot drop a border row when the HUD shrinks.
                float pixels = scaledPixelsPerPoint;
                Rect world = this.LocalToWorld(destination);
                world = Rect.MinMaxRect(
                    Mathf.Round(world.xMin * pixels) / pixels,
                    Mathf.Round(world.yMin * pixels) / pixels,
                    Mathf.Round(world.xMax * pixels) / pixels,
                    Mathf.Round(world.yMax * pixels) / pixels);
                destination = this.WorldToLocal(world);
            }
            if (destination.width <= 0f || destination.height <= 0f)
            {
                return;
            }

            C3UiAssetProvider? provider = RootAssetProvider;
#if UNITY_EDITOR
            provider ??= editorAssetProvider?.Invoke();
#endif
            if (provider == null ||
                !(original ? provider.TryResolveOriginal(source, out C3UiImageRegion image) : provider.TryResolve(source, out image)))
            {
                DrawMissing(context.painter2D, destination);
                return;
            }

            RectInt sourceRect = image.AtlasRect;
            int left = Mathf.Max(0, Mathf.RoundToInt(sourceInsets.x));
            int top = Mathf.Max(0, Mathf.RoundToInt(sourceInsets.y));
            int width = sourceRect.width - left - Mathf.Max(0, Mathf.RoundToInt(sourceInsets.z));
            int height = sourceRect.height - top - Mathf.Max(0, Mathf.RoundToInt(sourceInsets.w));
            if (width <= 0 || height <= 0) return;
            image = new C3UiImageRegion(image.Texture,
                new RectInt(sourceRect.x + left, sourceRect.y + top, width, height));

            float tileWidth = horizontalMode == C3ImageMode.Tile
                ? image.AtlasRect.width
                : destination.width;
            float tileHeight = verticalMode == C3ImageMode.Tile
                ? image.AtlasRect.height
                : destination.height;
            float aspect = image.AtlasRect.width / (float)image.AtlasRect.height;
            switch (backgroundSize)
            {
                case C3BackgroundSize.Default: break;
                case C3BackgroundSize.Native:
                    tileWidth = image.AtlasRect.width;
                    tileHeight = image.AtlasRect.height;
                    break;
                case C3BackgroundSize.Stretch:
                    tileWidth = destination.width;
                    tileHeight = destination.height;
                    break;
                case C3BackgroundSize.AutoWidth:
                    tileHeight = destination.height;
                    tileWidth = tileHeight * aspect;
                    break;
                case C3BackgroundSize.AutoHeight:
                    tileWidth = destination.width;
                    tileHeight = tileWidth / aspect;
                    break;
                case C3BackgroundSize.Contain:
                    tileWidth = Mathf.Min(destination.width, destination.height * aspect);
                    tileHeight = tileWidth / aspect;
                    break;
                default: throw new ArgumentOutOfRangeException();
            }
            if (tileWidth <= 0f || tileHeight <= 0f)
            {
                return;
            }

            float startX = destination.xMin + (destination.width - tileWidth) * backgroundPosition.x;
            float startY = destination.yMin + (destination.height - tileHeight) * backgroundPosition.y;
            if (horizontalMode == C3ImageMode.Tile)
                startX -= Mathf.Ceil((startX - destination.xMin) / tileWidth) * tileWidth;
            if (verticalMode == C3ImageMode.Tile)
                startY -= Mathf.Ceil((startY - destination.yMin) / tileHeight) * tileHeight;
            float right = horizontalMode == C3ImageMode.Tile ? destination.xMax : startX + tileWidth;
            float bottom = verticalMode == C3ImageMode.Tile ? destination.yMax : startY + tileHeight;
            for (float y = startY; y < bottom; y += tileHeight)
            {
                float drawTop = Mathf.Max(y, destination.yMin);
                float drawHeight = Mathf.Min(y + tileHeight, destination.yMax) - drawTop;
                for (float x = startX; x < right; x += tileWidth)
                {
                    float drawLeft = Mathf.Max(x, destination.xMin);
                    float drawWidth = Mathf.Min(x + tileWidth, destination.xMax) - drawLeft;
                    if (drawWidth <= 0 || drawHeight <= 0) continue;
                    DrawQuad(
                        context,
                        image,
                        new Rect(drawLeft, drawTop, drawWidth, drawHeight),
                        new Rect((drawLeft - x) / tileWidth, (drawTop - y) / tileHeight,
                            drawWidth / tileWidth, drawHeight / tileHeight));
                }
            }
        }

        // In texels: far below one, far above interpolation error.
        private const float SampleBias = 1f / 256f;

        private void DrawQuad(
            MeshGenerationContext context,
            C3UiImageRegion image,
            Rect destination,
            Rect uv)
        {
            MeshWriteData mesh = context.Allocate(4, 6, image.Texture);
            RectInt sourceRect = image.AtlasRect;
            // Art stretched at a scale that puts a pixel centre exactly on a
            // texel border (a 4 px rule at 5 px) would take either texel, one
            // per triangle of the quad: half a rule's length light, half dark.
            // A shift far below a texel settles every such tie the same way.
            float biasU = SampleBias / image.Texture.width, biasV = SampleBias / image.Texture.height;
            float uMin = (sourceRect.xMin + sourceRect.width * uv.xMin) / image.Texture.width + biasU;
            float uMax = (sourceRect.xMin + sourceRect.width * uv.xMax) /
                image.Texture.width + biasU;
            float sourceTop = 1f - (sourceRect.yMin + sourceRect.height * uv.yMin) / image.Texture.height - biasV;
            float sourceBottom = 1f - (sourceRect.yMin + sourceRect.height * uv.yMax) / image.Texture.height - biasV;
            // The USS background tint applies too, so shared state rules such
            // as the disabled darkening reach drawn art (C3Controls.uss).
            Color32 vertexTint = tint * resolvedStyle.unityBackgroundImageTintColor;

            mesh.SetAllVertices(new[]
            {
                Vertex(destination.xMin, destination.yMin, uMin, sourceTop, vertexTint),
                Vertex(destination.xMax, destination.yMin, uMax, sourceTop, vertexTint),
                Vertex(destination.xMax, destination.yMax, uMax, sourceBottom, vertexTint),
                Vertex(destination.xMin, destination.yMax, uMin, sourceBottom, vertexTint)
            });
            mesh.SetAllIndices(new ushort[] { 0, 1, 2, 2, 3, 0 });
        }

        private static Vertex Vertex(
            float x,
            float y,
            float u,
            float v,
            Color32 tint)
        {
            return new Vertex
            {
                position = new Vector3(x, y, UnityEngine.UIElements.Vertex.nearZ),
                uv = new Vector2(u, v),
                tint = tint
            };
        }

        private static void DrawMissing(Painter2D painter, Rect rect)
        {
            float halfWidth = rect.width * 0.5f;
            float halfHeight = rect.height * 0.5f;
            painter.fillColor = new Color(0.08f, 0.08f, 0.08f, 0.85f);
            FillRect(painter, rect);
            painter.fillColor = new Color(0.85f, 0f, 0.65f, 0.9f);
            FillRect(painter, new Rect(rect.x, rect.y, halfWidth, halfHeight));
            FillRect(painter, new Rect(
                rect.x + halfWidth,
                rect.y + halfHeight,
                halfWidth,
                halfHeight));
        }

        private static void FillRect(Painter2D painter, Rect rect)
        {
            painter.BeginPath();
            painter.MoveTo(new Vector2(rect.xMin, rect.yMin));
            painter.LineTo(new Vector2(rect.xMax, rect.yMin));
            painter.LineTo(new Vector2(rect.xMax, rect.yMax));
            painter.LineTo(new Vector2(rect.xMin, rect.yMax));
            painter.ClosePath();
            painter.Fill();
        }
    }
}
