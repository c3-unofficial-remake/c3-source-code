// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace C3Runtime
{
    // The addons a load lays over the core packages, in load order,
    // each with the manifest the registry read: what a stage, a server
    // runtime, a bot or a file reader loads. It never
    // changes once made.
    public sealed class C3AddonSet : IReadOnlyList<C3Addon>
    {
        [C3ProcessShared("the empty set, which never changes")]
        public static readonly C3AddonSet Empty = new(Array.Empty<C3Addon>());

        private readonly C3Addon[] addons;

        // The core packages are every load's first layers, never the set's.
        public C3AddonSet(IEnumerable<C3Addon> addons)
        {
            this.addons = addons.Where(addon => !addon.Manifest.Core).ToArray();
            Packages = Array.FindAll(this.addons, addon => addon.Legacy == null);
            Items = Array.FindAll(this.addons, addon => addon.Legacy != null);
            Overlaid = this.addons.Where(addon => addon.Overlays).Reverse().ToArray();
            Key = string.Join("\n", this.addons.Select(addon =>
                addon.Id + " " + addon.Manifest.Version + " " + Path.GetFullPath(addon.Directory)));
        }

        // What tells two sets apart: their addons, versions and folders in order.
        public string Key { get; }

        // A form can still hold an older manifest after its files changed.
        internal bool HasSameServerEntries(C3AddonSet other) => ReferenceEquals(this, other) ||
            Packages.Select(addon => addon.Manifest.Entry?.Server)
                .SequenceEqual(other.Packages.Select(addon => addon.Manifest.Entry?.Server), StringComparer.Ordinal);

        // A stage can depend on any file below these roots, including modules
        // required by its layers and files that an overlay adds or removes.
        // The game root and the core packages are fixed for the process.
        internal string ContentStamp(IReadOnlyList<string>? overrides = null)
        {
            if (Count == 0 && (overrides == null || overrides.Count == 0)) return string.Empty;
            return StampRoots((overrides ?? Array.Empty<string>()).Concat(addons.Select(addon => addon.Directory)));
        }

        internal static string ContentStampOf(string directory) => StampRoots(new[] { directory });

        private static string StampRoots(IEnumerable<string> roots)
        {
            using var hash = SHA256.Create();
            using var stream = new CryptoStream(Stream.Null, hash, CryptoStreamMode.Write);
            using var stamp = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
            foreach (string root in roots)
            {
                string full = Path.GetFullPath(root);
                stamp.Write(full);
                try
                {
                    foreach ((string path, FileSystemInfo info) in C3FileResolver.EnumerateTree(full))
                    {
                        stamp.Write(path);
                        stamp.Write(info.FullName);
                        stamp.Write(info.CreationTimeUtc.Ticks);
                        stamp.Write(info is FileInfo);
                        if (info is FileInfo file)
                        {
                            stamp.Write(file.Length);
                            stamp.Write(file.LastWriteTimeUtc.Ticks);
                        }
                    }
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    // A partial walk must differ from a readable copy so a later load can retry.
                    stamp.Write((byte)0);
                }
            }
            stream.FlushFinalBlock();
            return Convert.ToBase64String(hash.Hash!);
        }

        public int Count => addons.Length;
        public C3Addon this[int index] => addons[index];
        public IEnumerator<C3Addon> GetEnumerator() => ((IEnumerable<C3Addon>)addons).GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => addons.GetEnumerator();

        // The core packages, the first layers of every load, in load order.
        [C3ProcessShared("the build's own core packages, which no addon change touches")]
        private static readonly Lazy<IReadOnlyList<C3Addon>> CorePackages = new(ReadCore);

        public static IReadOnlyList<C3Addon> Core => CorePackages.Value;

        private static IReadOnlyList<C3Addon> ReadCore()
        {
            C3Addon[] found = Directory.GetDirectories(C3AddonRegistry.BuiltInDirectory)
                .OrderBy(folder => folder, StringComparer.Ordinal)
                .Where(folder => File.Exists(Path.Combine(folder, C3AddonManifest.FileName)))
                .Select(folder => C3AddonRegistry.Read(folder, C3AddonSource.BuiltIn))
                .Where(addon => addon.Manifest.Core).ToArray();
            C3AddonRegistry registry = new(found, default);
            if (found.FirstOrDefault(addon => addon.Refused != null) is { } refused)
                throw new InvalidDataException($"The core package {refused.Id} cannot load: {refused.Refused}");
            return registry.LoadOrder(Array.Empty<string>()).ToArray();
        }

        // The addons with a manifest, each a package mounted by its id.
        public IReadOnlyList<C3Addon> Packages { get; }

        // The packages a load lays, each mounted by its id: the core ones,
        // then the set's in load order.
        public IEnumerable<C3Addon> Layers => Core.Concat(Packages);

        // The original's Workshop items, read by address.
        public IReadOnlyList<C3Addon> Items { get; }

        // The items whose data folders lie over the game's, the one loaded last first.
        public IReadOnlyList<C3Addon> Overlaid { get; }

        public C3Addon? Find(string id) => Array.Find(addons, addon => addon.Id == id);
    }
}
