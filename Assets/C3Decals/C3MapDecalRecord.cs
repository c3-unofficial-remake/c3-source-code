// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using UnityEngine;

namespace C3Decals
{
    public readonly struct C3MapDecalRecord
    {
        internal C3MapDecalRecord(
            string name,
            float width,
            float height,
            Vector2 position,
            Vector2 textureOffset,
            Vector2 scaleFactor,
            Vector2 textureScale,
            float textureRollAngle,
            float epsilon,
            bool textureRotateEnabled,
            bool textureScaleEnabled,
            bool textureOffsetEnabled,
            bool textureOffsetByRotate,
            bool textureFlipVertical)
        {
            Name = name;
            Width = width;
            Height = height;
            Position = position;
            TextureOffset = textureOffset;
            ScaleFactor = scaleFactor;
            TextureScale = textureScale;
            TextureRollAngle = textureRollAngle;
            Epsilon = epsilon;
            TextureRotateEnabled = textureRotateEnabled;
            TextureScaleEnabled = textureScaleEnabled;
            TextureOffsetEnabled = textureOffsetEnabled;
            TextureOffsetByRotate = textureOffsetByRotate;
            TextureFlipVertical = textureFlipVertical;
        }

        public string Name { get; }
        public float Width { get; }
        public float Height { get; }
        public Vector2 Position { get; }
        public Vector2 TextureOffset { get; }
        public Vector2 ScaleFactor { get; }
        public Vector2 TextureScale { get; }
        public float TextureRollAngle { get; }
        public float Epsilon { get; }
        public bool TextureRotateEnabled { get; }
        public bool TextureScaleEnabled { get; }
        public bool TextureOffsetEnabled { get; }
        public bool TextureOffsetByRotate { get; }
        public bool TextureFlipVertical { get; }

        public static C3MapDecalRecord Create(
            string name,
            float width,
            float height,
            Vector2 position,
            Vector2 textureOffset,
            Vector2 scaleFactor,
            Vector2 textureScale,
            float textureRollAngle,
            float epsilon,
            bool textureRotateEnabled,
            bool textureScaleEnabled,
            bool textureOffsetEnabled,
            bool textureOffsetByRotate,
            bool textureFlipVertical)
        {
            return new C3MapDecalRecord(
                name: name,
                width: width,
                height: height,
                position: position,
                textureOffset: textureOffset,
                scaleFactor: scaleFactor,
                textureScale: textureScale,
                textureRollAngle: textureRollAngle,
                epsilon: epsilon,
                textureRotateEnabled: textureRotateEnabled,
                textureScaleEnabled: textureScaleEnabled,
                textureOffsetEnabled: textureOffsetEnabled,
                textureOffsetByRotate: textureOffsetByRotate,
                textureFlipVertical: textureFlipVertical);
        }
    }
}
