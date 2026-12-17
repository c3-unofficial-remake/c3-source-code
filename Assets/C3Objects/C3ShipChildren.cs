// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace C3Objects
{
    internal static class C3ShipChildren
    {
        // The open ladder's underside at its hinge (the end nearest the hull
        // origin) and at its tip, in its model, from the last frame of its
        // open clip. Its ends lie along the longer of model Y and Z; the
        // underside is the lowest point on the other axis at each end.
        public static (Vector3 Hinge, Vector3 Tip) LadderPose(C3ObjectModelReader.C3ParsedObjectModel model)
        {
            const float endDepth = 0.1f;
            C3ObjectModelReader.C3ParsedObjectSkinning skinning = model.Skinning ??
                throw new InvalidDataException($"{model.Path} is not skinned.");
            C3ObjectAnimationClip open = skinning.Animations.Resolve("open", skinning.Animations.Default);
            int frame = open.StartFrame + open.FrameCount - 1;
            Vector3[] posed = new Vector3[model.Vertices.Length];
            Vector3 minimum = Vector3.positiveInfinity;
            Vector3 maximum = Vector3.negativeInfinity;
            for (int vertex = 0; vertex < posed.Length; vertex++)
            {
                Vector4 bones = model.BoneIndices![vertex];
                Vector4 weights = model.BoneWeights![vertex];
                for (int influence = 0; influence < 4; influence++)
                {
                    if (weights[influence] <= 0f) continue;
                    posed[vertex] += weights[influence] * skinning.ClipPoses[
                        frame * skinning.BoneCount + (int)bones[influence]].TransformPoint(model.Vertices[vertex]);
                }

                minimum = Vector3.Min(minimum, posed[vertex]);
                maximum = Vector3.Max(maximum, posed[vertex]);
            }

            int along = maximum.y - minimum.y >= maximum.z - minimum.z ? 1 : 2;
            int up = 3 - along;
            float hingeEnd = Mathf.Abs(maximum[along]) < Mathf.Abs(minimum[along]) ? maximum[along] : minimum[along];
            float tipEnd = hingeEnd == maximum[along] ? minimum[along] : maximum[along];
            float hingeUnder = float.MaxValue;
            float tipUnder = float.MaxValue;
            foreach (Vector3 point in posed)
            {
                if (Mathf.Abs(point[along] - hingeEnd) < endDepth) hingeUnder = Mathf.Min(hingeUnder, point[up]);
                if (Mathf.Abs(point[along] - tipEnd) < endDepth) tipUnder = Mathf.Min(tipUnder, point[up]);
            }

            Vector3 hinge = default, tip = default;
            hinge[along] = hingeEnd;
            hinge[up] = hingeUnder;
            tip[along] = tipEnd;
            tip[up] = tipUnder;
            return (hinge, tip);
        }

        // A .tlf transformation frame list: per frame a translation line and
        // a rotation quaternion line, in model space. Ship hulls translate
        // nothing; their rotations take the bone poses' handedness.
        public static Quaternion[] ReadTransformFrames(string path)
        {
            List<Quaternion> frames = new();
            string[] lines = File.ReadAllLines(path);
            for (int index = 1; index < lines.Length; index += 2)
            {
                string[] values = lines[index].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (values.Length != 4)
                    throw new InvalidDataException($"{path} line {index + 1} is not a rotation.");
                float Value(int at) => float.Parse(values[at], System.Globalization.CultureInfo.InvariantCulture);
                frames.Add(new Quaternion(-Value(0), -Value(1), -Value(2), Value(3)).normalized);
            }

            if (frames.Count == 0) throw new InvalidDataException($"{path} has no frames.");
            return frames.ToArray();
        }
    }
}
