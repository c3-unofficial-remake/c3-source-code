// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;

namespace C3Runtime
{
    // A common addon a file or a room needs: the version its file was
    // written with, which any newer one of its major meets, or the exact
    // one its room's server holds.
    public readonly struct C3AddonNeed
    {
        public C3AddonNeed(string id, string version, bool sameMajor = false)
        {
            Id = id;
            Version = version;
            SameMajor = sameMajor;
        }

        public string Id { get; }
        public string Version { get; }
        public bool SameMajor { get; }

        // Whether a version meets the need.
        public bool Fits(C3Version version) => C3Version.TryParse(Version, out C3Version needed) &&
            (SameMajor ? version.Major == needed.Major && version.CompareTo(needed) >= 0 : version.Equals(needed));

        // The version the need asks for, as a player reads it.
        public string Shown => SameMajor && C3Version.TryParse(Version, out C3Version needed)
            ? $"{needed.Major}.x from {Version}" : Version;
    }

    public static class C3AddonNeeds
    {
        // The copy that meets a need, whichever version the player chose for
        // its own games: the newest installed or downloaded one that fits
        // it; null when none is there.
        public static C3Addon? Copy(C3GameInstallation install, C3AddonNeed need)
        {
            C3Addon? installed = install.Addons.Versions(need.Id).FirstOrDefault(addon => addon.Refused == null && Meets(addon, need));
            C3Addon? downloaded = Downloaded(install, need);
            return downloaded != null && (installed == null || downloaded.Version.CompareTo(installed.Version) > 0)
                ? downloaded : installed;
        }

        // The newest copy downloaded for a need, read from its folder when
        // asked: downloads are no installed addons.
        public static C3Addon? Downloaded(C3GameInstallation install, C3AddonNeed need)
        {
            if (!Directory.Exists(install.DownloadedDirectory)) return null;
            string exact = Folder(need);
            // A legacy addon's folder is its id's alone; ours carry the version.
            IEnumerable<string> folders = need.SameMajor && exact == need.Id + "-" + need.Version
                ? Directory.EnumerateDirectories(install.DownloadedDirectory, need.Id + "-*")
                    .Select(folder => (folder, version: Path.GetFileName(folder).Substring(need.Id.Length + 1)))
                    .Where(each => C3Version.TryParse(each.version, out C3Version version) && need.Fits(version))
                    .OrderByDescending(each => C3Version.Parse(each.version)).Select(each => each.folder)
                : new[] { Path.Combine(install.DownloadedDirectory, exact) };
            foreach (string folder in folders.Where(Directory.Exists))
            {
                try
                {
                    C3Addon addon = C3AddonRegistry.Read(folder);
                    if (Meets(addon, need)) return addon;
                }
                catch (Exception exception) when (exception is IOException or InvalidDataException or ArgumentException)
                {
                    UnityEngine.Debug.LogWarning($"C3 cannot read the downloaded addon {folder}: {exception.Message}");
                }
            }

            return null;
        }

        private static bool Meets(C3Addon addon, C3AddonNeed need) => addon.Id == need.Id && need.Fits(addon.Version);

        public static IReadOnlyList<C3AddonNeed> Unmet(C3GameInstallation install, IEnumerable<C3AddonNeed> needs) =>
            needs.Where(need => Copy(install, need) == null).ToArray();

        // The file or room the player is in loads the copy that meets each
        // need until it leaves (C3GameInstallation.Pin), a downloaded one with it.
        public static void Pin(C3GameInstallation install, IEnumerable<C3AddonNeed> needs) =>
            install.Pin(needs.Select(need => (need.Id, Copy(install, need)?.Manifest.Version)).Where(pin => pin.Item2 != null)
                .Select(pin => (pin.Id, pin.Item2!)).ToArray());

        // The folder a downloaded addon goes in: by id and version, a legacy
        // one by the folder name its id is made of.
        public static string Folder(C3AddonNeed need) =>
            C3LegacyAddons.Item(need.Id) is { } item ? item.ToString(CultureInfo.InvariantCulture)
            : C3LegacyAddons.Folder(need.Id) ?? need.Id + "-" + need.Version;

        // An addon's folder as one file, which a room's server sends.
        public static void Pack(C3Addon addon, string zip)
        {
            string root = Path.GetFullPath(addon.Directory);
            using FileStream output = File.Create(zip);
            using var archive = new ZipArchive(output, ZipArchiveMode.Create);
            foreach (string file in C3FileResolver.EnumerateFiles(root)
                         .Where(file => !file.EndsWith(".meta", StringComparison.OrdinalIgnoreCase)))
            {
                ZipArchiveEntry entry = archive.CreateEntry(Path.GetRelativePath(root, file).Replace('\\', '/'),
                    CompressionLevel.Optimal);
                using Stream into = entry.Open();
                using FileStream from = File.OpenRead(file);
                from.CopyTo(into);
            }
        }

        // Installs a packed addon among the downloaded ones once it is the
        // id and version the need names; nothing of it stays
        // otherwise, and the failure says why. A download of the same
        // version is replaced; the player's own folders are never touched.
        public static void Install(C3GameInstallation install, string zip, C3AddonNeed need, long maximumBytes)
        {
            string staging = Path.Combine(install.DownloadedDirectory, ".incoming-" + Guid.NewGuid().ToString("N"));
            string folder = Folder(need);
            string unpacked = Path.Combine(staging, folder);
            try
            {
                Extract(zip, unpacked, maximumBytes);
                C3Addon addon = C3AddonRegistry.Read(unpacked);
                if (addon.Id != need.Id || !C3Version.TryParse(need.Version, out C3Version version) ||
                    !addon.Version.Equals(version))
                    throw new InvalidDataException(
                        $"The addon received is {addon.Id} {addon.Manifest.Version}, not {need.Id} {need.Version}.");
                string target = Path.Combine(install.DownloadedDirectory, folder);
                if (Directory.Exists(target)) Directory.Delete(target, true);
                Directory.Move(unpacked, target);
            }
            finally
            {
                if (Directory.Exists(staging)) Directory.Delete(staging, true);
            }

            install.ReloadAddons();
        }

        // Every entry must land inside the folder, and the whole within the bound.
        private static void Extract(string zip, string folder, long maximumBytes)
        {
            using var archive = new ZipArchive(File.OpenRead(zip), ZipArchiveMode.Read);
            long total = 0;
            foreach (ZipArchiveEntry entry in archive.Entries)
            {
                total += entry.Length;
                if (total > maximumBytes) throw new InvalidDataException("The addon received is too large.");
                // An entry is a file or a folder below the addon's folder, never
                // the folder itself, which only it would contain.
                string name = C3FileResolver.Normalise(entry.FullName);
                string? path = C3FileResolver.Resolve(folder, name);
                if (path == null || C3FileResolver.Contains(path, folder))
                    throw new InvalidDataException($"The addon received holds a path outside it: {entry.FullName}.");
                if (name.EndsWith("/", StringComparison.Ordinal))
                {
                    Directory.CreateDirectory(path);
                    continue;
                }

                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                using Stream from = entry.Open();
                using FileStream into = File.Create(path);
                from.CopyTo(into);
            }
        }
    }
}
