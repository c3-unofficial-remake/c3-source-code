// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using C3Assets;
using C3Runtime;
using UnityEngine;

namespace C3Terrain
{
    // Imports the original terrain shader's constant shadow sampling kernel.
    // This supports equal-weight projected samples, not arbitrary GLSL execution.
    internal sealed class C3ShadowSamplingPattern
    {
        private const int MaximumSamples = 16;
        private readonly Vector4[] offsets = new Vector4[MaximumSamples];
        private int count;
        private float threshold;

        public static C3ShadowSamplingPattern Load(C3Assets.C3AssetSet assets, C3ShadowSamplingStyle style)
        {
            var pattern = new C3ShadowSamplingPattern();
            string path = assets.Named("terrain shader");
            string basePath = C3Assets.C3AssetSet.ForGameRoot(assets.GameRoot).Named("terrain shader");
            if (style == C3ShadowSamplingStyle.Original) path = basePath;
            if (style == C3ShadowSamplingStyle.Default &&
                string.Equals(path, basePath, StringComparison.OrdinalIgnoreCase)) return pattern;
            float? spread = style switch
            {
                C3ShadowSamplingStyle.Default or C3ShadowSamplingStyle.Original or C3ShadowSamplingStyle.Hard => null,
                C3ShadowSamplingStyle.Soft350 => 350f,
                C3ShadowSamplingStyle.Soft512 => 512f,
                C3ShadowSamplingStyle.Soft1000 => 1000f,
                _ => throw new ArgumentOutOfRangeException(nameof(style))
            };
            string source = Regex.Replace(File.ReadAllText(path), @"//[^\r\n]*|/\*[\s\S]*?\*/", "");
            var constants = new Dictionary<string, float>(StringComparer.Ordinal);
            foreach (Match declaration in Regex.Matches(source,
                         @"\bfloat\s+(\w+)\s*=\s*([\w.+\-/\s]+);"))
            {
                constants[declaration.Groups[1].Value] = Scalar(declaration.Groups[2].Value, constants);
            }
            const string samplePattern = @"shadow2DProj\s*\(\s*texShadow\s*,\s*gl_TexCoord\[3\]\s*" +
                @"(?:(?<sign>[+-])\s*vec4\s*\((?<vector>[^)]+)\)\s*(?:/\s*(?<divisor>[\w.]+))?)?" +
                @"\s*\)\s*\.r\s*<\s*(?<threshold>[\d.]+)\s*\?\s*0\.0\s*:\s*1\.0";
            MatchCollection samples = Regex.Matches(source, samplePattern);
            if (samples.Count == 0 || samples.Count > MaximumSamples ||
                samples.Count != Regex.Matches(source, @"\bshadow2DProj\s*\(").Count)
                throw new InvalidDataException($"Unsupported terrain shadow sampling in {path}.");
            foreach (Match sample in samples)
            {
                Vector4 offset = Vector4.zero;
                if (sample.Groups["vector"].Success)
                {
                    string[] components = sample.Groups["vector"].Value.Split(',');
                    if (components.Length != 4) throw new InvalidDataException("Shadow offset must have four components.");
                    offset = new Vector4(Scalar(components[0], constants), Scalar(components[1], constants),
                        Scalar(components[2], constants), Scalar(components[3], constants));
                    if (offset.z != 0 || offset.w != 0)
                        throw new InvalidDataException("Only planar shadow sample offsets are supported.");
                    if (sample.Groups["sign"].Value == "-") offset = -offset;
                    if (sample.Groups["divisor"].Success)
                    {
                        float sourceSpread = Scalar(sample.Groups["divisor"].Value, constants);
                        offset /= spread ?? sourceSpread;
                    }
                    else if (spread.HasValue)
                        throw new InvalidDataException("This shadow pattern does not provide adjustable spread.");
                }
                float threshold = Scalar(sample.Groups["threshold"].Value, constants);
                if (pattern.count != 0 && pattern.threshold != threshold)
                    throw new InvalidDataException("Shadow samples must use a common comparison threshold.");
                if (!float.IsFinite(offset.x) || !float.IsFinite(offset.y))
                    throw new InvalidDataException("Shadow sample offset is not finite.");
                pattern.threshold = threshold;
                pattern.offsets[pattern.count++] = offset;
            }
            if (style == C3ShadowSamplingStyle.Hard)
            {
                pattern.offsets[0] = Vector4.zero;
                pattern.count = 1;
            }
            return pattern;
        }

        private static float Scalar(string expression, IReadOnlyDictionary<string, float> constants)
        {
            string[] terms = expression.Trim().Split('/');
            float result = Atom(terms[0]);
            for (int index = 1; index < terms.Length; index++) result /= Atom(terms[index]);
            if (!float.IsFinite(result)) throw new InvalidDataException("Shadow sampling constant is not finite.");
            return result;

            float Atom(string token)
            {
                token = token.Trim();
                float sign = token.StartsWith("-", StringComparison.Ordinal) ? -1 : 1;
                token = token.TrimStart('+', '-').Trim();
                if (float.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out float number)) return sign * number;
                if (constants.TryGetValue(token, out number)) return sign * number;
                throw new InvalidDataException($"Unsupported shadow sampling constant: {token}.");
            }
        }

        public void Apply(Material material)
        {
            material.SetInt("_C3ShadowSampleCount", count);
            material.SetFloat("_C3ShadowThreshold", threshold);
            material.SetVectorArray("_C3ShadowSamples", offsets);
        }
    }
}
