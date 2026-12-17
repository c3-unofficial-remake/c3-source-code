// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace C3Runtime
{
    // The one confinement of a file to its roots: what the data stages,
    // the map generator, module loading, the script host, a save and a
    // received addon resolve goes through it. A path names a file under a
    // root when its full form is the root or lies below it, compared with
    // a separator behind the root, so a sibling folder whose name starts
    // with the root's stays outside. Either separator spells a path on
    // every platform, in every call: the original's data and addons
    // written on Windows use backslashes, and a layer must read the same
    // file on every machine a room sends it to.
    //
    // The comparison is lexical. A symbolic link inside a root is trusted:
    // only the player's own folders hold one, as a received addon's zip
    // cannot make one. Case is ignored on Windows and macOS, whose file
    // systems ignore it by default; a case-sensitive folder there is not
    // told apart from one whose name differs only in case.
    public static class C3FileResolver
    {
        private static readonly StringComparison Comparison =
            RuntimeInformation.IsOSPlatform(OSPlatform.Windows) || RuntimeInformation.IsOSPlatform(OSPlatform.OSX)
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;

        private static StringComparer PathComparer => Comparison == StringComparison.OrdinalIgnoreCase
            ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

        public static IEnumerable<string> EnumerateFiles(string root, string? extension = null) =>
            EnumerateTree(root).Where(entry => entry.Info is FileInfo &&
                (extension == null || PathComparer.Equals(Path.GetExtension(entry.Path), extension))).Select(entry => entry.Path);

        // A linked folder can appear more than once under different module or
        // asset addresses. Only a link back into the current walk ends a branch.
        internal static IEnumerable<(string Path, FileSystemInfo Info)> EnumerateTree(string root)
        {
            string logical = Full(root);
            string physical = PhysicalPath(logical) ?? throw new DirectoryNotFoundException(logical);
            var ancestors = new HashSet<string>(PathComparer);
            foreach (var entry in Walk(logical, new DirectoryInfo(physical))) yield return entry;

            IEnumerable<(string Path, FileSystemInfo Info)> Walk(string path, FileSystemInfo info)
            {
                yield return (path, info);
                if (info is not DirectoryInfo directory || !ancestors.Add(directory.FullName)) yield break;
                try
                {
                    foreach (FileSystemInfo child in directory.GetFileSystemInfos().OrderBy(file => file.Name, StringComparer.Ordinal))
                    {
                        FileSystemInfo target = child;
                        if ((child.Attributes & FileAttributes.ReparsePoint) != 0)
                        {
                            string? resolved = PhysicalPath(child.FullName);
                            if (resolved == null) continue;
                            target = Directory.Exists(resolved) ? new DirectoryInfo(resolved) : new FileInfo(resolved);
                        }
                        foreach (var entry in Walk(Path.Combine(path, child.Name), target)) yield return entry;
                    }
                }
                finally { ancestors.Remove(directory.FullName); }
            }
        }

        // The metadata walk follows the same links as file reads, and needs
        // their resolved names to stop a directory from leading back to itself.
        internal static string? PhysicalPath(string path)
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                const uint share = 7, openExisting = 3, backupSemantics = 0x02000000;
                using SafeFileHandle handle = CreateFile(path, 0, share, IntPtr.Zero, openExisting, backupSemantics, IntPtr.Zero);
                if (handle.IsInvalid) return null;
                var name = new StringBuilder(512);
                uint length = GetFinalPathNameByHandle(handle, name, (uint)name.Capacity, 0);
                if (length >= name.Capacity)
                {
                    name.EnsureCapacity(checked((int)length + 1));
                    length = GetFinalPathNameByHandle(handle, name, (uint)name.Capacity, 0);
                }
                if (length == 0 || length >= name.Capacity) return null;
                string final = name.ToString();
                if (final.StartsWith(@"\\?\UNC\", StringComparison.Ordinal)) return @"\\" + final.Substring(8);
                return final.StartsWith(@"\\?\", StringComparison.Ordinal) ? final.Substring(4) : final;
            }

            IntPtr resolved = RealPath(path, IntPtr.Zero);
            if (resolved == IntPtr.Zero) return null;
            try { return Marshal.PtrToStringUTF8(resolved); }
            finally { Free(resolved); }
        }

        [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security,
            uint creation, uint flags, IntPtr template);

        [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern uint GetFinalPathNameByHandle(SafeFileHandle file, StringBuilder name, uint capacity, uint flags);

#if UNITY_EDITOR_OSX || (!UNITY_EDITOR && UNITY_STANDALONE_OSX)
        private const string LibC = "/usr/lib/libSystem.B.dylib";
#else
        private const string LibC = "libc.so.6";
#endif

        [DllImport(LibC, EntryPoint = "realpath")]
        private static extern IntPtr RealPath([MarshalAs(UnmanagedType.LPUTF8Str)] string path, IntPtr buffer);

        [DllImport(LibC, EntryPoint = "free")]
        private static extern void Free(IntPtr pointer);

        // A path as the resolver reads it, with either separator spelt '/'.
        public static string Normalise(string path) => path.Replace('\\', '/');

        // The full path a path names under the root, relative to it or full;
        // null where it leaves the root.
        public static string? Resolve(string root, string path)
        {
            string full = Full(root);
            string file = Full(Path.Combine(full, Normalise(path)));
            return Under(full, file) ? file : null;
        }

        // The full path of a path, full or relative to the working folder,
        // that lies at or under one of the roots; null where it lies under none.
        public static string? Inside(IEnumerable<string> roots, string path)
        {
            string file = Full(path);
            return roots.Any(root => Under(Full(root), file)) ? file : null;
        }

        public static bool Contains(string root, string path) => Inside(new[] { root }, path) != null;

        // The file a path names in the first of the roots that holds it,
        // topmost first; null where none does.
        public static string? Find(IEnumerable<string> roots, string path)
        {
            foreach (string root in roots)
                if (Resolve(root, path) is { } file && File.Exists(file))
                    return file;
            return null;
        }

        // The file an asset path names under a root of the game's assets,
        // which must be there. A serialized path may keep the whitespace
        // around it from the file it was read from.
        public static string Existing(string root, string path)
        {
            if (string.IsNullOrWhiteSpace(path)) throw new InvalidDataException("The asset path is empty.");
            string file = Resolve(root, path.Trim()) ?? throw new InvalidDataException($"The asset path escapes the game root: {path}");
            return File.Exists(file) ? file : throw new FileNotFoundException("The asset was not found.", file);
        }

        // One spelling of a full path: no separator behind it but a
        // drive's or the file system's root, so a path to the root is the
        // root however it was spelt.
        private static string Full(string path)
        {
            string full = Path.GetFullPath(Normalise(path));
            string trimmed = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return trimmed.Length > (Path.GetPathRoot(full)?.Length ?? 0) ? trimmed : full;
        }

        private static bool Under(string root, string file)
        {
            root = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return file.Equals(root, Comparison) || file.StartsWith(root + Path.DirectorySeparatorChar, Comparison);
        }
    }
}
