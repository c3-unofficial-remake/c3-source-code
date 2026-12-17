// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using C3UI.Screens.Settings;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;

namespace C3Editor
{
    // Bundles ThirdParty/manifest.json and the texts it points at into the
    // licenses window's resource. Native ports take version, licence and text
    // from Native/<library>/licenses (Native/build.py), NuGet packages their
    // version from the plugin folder's dependencies.json.
    public static class C3ThirdPartyLicenseGenerator
    {
        public const string ManifestPath = "ThirdParty/manifest.json";
        public const string OutputPath = "Assets/C3UI/Runtime/Resources/" + C3ThirdPartyLicenses.Resource + ".json";

        [MenuItem("C3/Third Party Licenses/Regenerate")]
        public static void Regenerate()
        {
            File.WriteAllText(OutputPath, Generate());
            AssetDatabase.ImportAsset(OutputPath);
            Debug.Log($"Wrote {OutputPath}.");
        }

        public static JObject Manifest() => JObject.Parse(File.ReadAllText(ManifestPath));

        public static string Generate()
        {
            var components = new List<C3ThirdPartyLicense>();
            foreach (JObject entry in Manifest()["components"]!.Cast<JObject>())
            {
                string name = (string)entry["name"]!;
                string? version = (string?)entry["version"];
                string? license = (string?)entry["license"];
                string? text = (string?)entry["text"] is { } textPath ? ReadText(textPath) : null;
                foreach (string port in Strings(entry["ports"]))
                {
                    string[] parts = port.Split('/');
                    string stem = $"Native/{parts[0]}/licenses/{parts[1]}";
                    JObject portManifest = JObject.Parse(File.ReadAllText(stem + ".json"));
                    version ??= new[] { "version", "version-semver", "version-date", "version-string" }
                        .Select(key => (string?)portManifest[key]).FirstOrDefault(value => value != null);
                    license ??= (string?)portManifest["license"];
                    text ??= ReadText(stem + ".txt");
                }
                foreach (string package in Strings(entry["nuget"]))
                {
                    string[] parts = package.Split('/');
                    JObject dependencies = JObject.Parse(File.ReadAllText($"Assets/Plugins/{parts[0]}/dependencies.json"));
                    version ??= (string?)dependencies["packages"]![parts[1]]
                        ?? throw new InvalidDataException($"{parts[0]}/dependencies.json names no {parts[1]}.");
                }
                foreach (string file in Strings(entry["files"]))
                {
                    if (!File.Exists(file)) throw new FileNotFoundException($"{name} lists a missing file.", file);
                }
                components.Add(new C3ThirdPartyLicense
                {
                    name = name,
                    version = version ?? string.Empty,
                    license = license ?? string.Empty,
                    text = text ?? throw new InvalidDataException($"{name} has no licence text."),
                });
            }
            components.Sort((left, right) => string.Compare(left.name, right.name, StringComparison.OrdinalIgnoreCase));
            return JsonUtility.ToJson(new C3ThirdPartyLicenseList { components = components.ToArray() }, true)
                .Replace("\r\n", "\n") + "\n";
        }

        // A manifest field holding one name or a list of them.
        public static IEnumerable<string> Strings(JToken? token) => token switch
        {
            null => Enumerable.Empty<string>(),
            JArray list => list.Values<string>().Select(value => value!),
            _ => new[] { (string)token! },
        };

        // Package texts live in the package cache, which only Package Manager
        // can locate.
        private static string ReadText(string path)
        {
            string fullPath = path;
            if (path.StartsWith("Packages/", StringComparison.Ordinal))
            {
                string[] parts = path.Split(new[] { '/' }, 3);
                var package = UnityEditor.PackageManager.PackageInfo.FindForAssetPath($"Packages/{parts[1]}")
                    ?? throw new FileNotFoundException("No such package.", path);
                fullPath = Path.Combine(package.resolvedPath, parts[2]);
            }
            return File.ReadAllText(fullPath).Replace("\r\n", "\n").Trim();
        }
    }
}
