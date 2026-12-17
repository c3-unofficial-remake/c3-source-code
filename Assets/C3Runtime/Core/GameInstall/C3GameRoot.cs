// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.IO;

namespace C3Runtime
{
    /// <summary>Validates the installed Cossacks 3 data root.</summary>
    public static class C3GameRoot
    {
        // The one file every root holds, relative to it.
        public static readonly string Marker = Path.Combine("data", "terrain", "tiles", "terrain.presets");

        // The id of the game root's address, @game/<path>: its own file,
        // with nothing laid over it.
        public const string AddressId = "game";
        // A text key's prefix that reads the game's own text, whatever a
        // mod sets for the key.
        public const string TextPrefix = "game:";

        // An address, @<id>/<path>, as its id and path; false for a path
        // without the prefix.
        public static bool Split(string address, out string id, out string path)
        {
            int slash = address.IndexOf('/');
            bool addressed = address.Length > 0 && address[0] == '@' && slash > 1;
            id = addressed ? address.Substring(1, slash - 1) : string.Empty;
            path = addressed ? address.Substring(slash + 1) : address;
            return addressed;
        }

        public static string Validate(string path, string source = "provided path")
        {
            string gameRoot = Path.GetFullPath(path.Trim());
            if (!File.Exists(Path.Combine(gameRoot, Marker)))
            {
                throw new DirectoryNotFoundException(
                    $"The Cossacks 3 path from {source} is invalid: {gameRoot}");
            }

            return gameRoot;
        }

        // The root a picked folder names: the folder itself, the one holding
        // it when the player picked data, or an app bundle's Resources on
        // macOS. Null when none holds the game's files.
        public static string? Find(string picked)
        {
            string folder = Path.GetFullPath(picked.Trim());
            // AppleScript ends a folder's path with a slash.
            if (folder.Length > Path.GetPathRoot(folder).Length)
                folder = folder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string?[] candidates =
            {
                folder,
                Path.GetFileName(folder).Equals("data", System.StringComparison.OrdinalIgnoreCase)
                    ? Path.GetDirectoryName(folder)
                    : null,
                Path.Combine(folder, "Contents", "Resources")
            };
            foreach (string? candidate in candidates)
                if (candidate != null && File.Exists(Path.Combine(candidate, Marker))) return candidate;
            return null;
        }
    }
}
