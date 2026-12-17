// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace C3Runtime
{
    // The Steam Workshop items on this machine: the installation's file
    // access a test stands in for (C3ProcessOptions.Workshop).
    public interface IC3Workshop
    {
        // Every installed item and its folder; an item id of 0 is a folder
        // that names none.
        IEnumerable<(ulong Item, string Root)> Items();
    }

    // The configured folders (C3WorkshopAssets.ContentRoots), read on each
    // call: they may change with the config.
    internal sealed class C3ConfiguredWorkshop : IC3Workshop
    {
        private readonly C3Config config;

        public C3ConfiguredWorkshop(C3Config config) => this.config = config;

        public IEnumerable<(ulong Item, string Root)> Items() =>
            C3WorkshopAssets.ContentRoots(config.Server.WorkshopRoots)
                .Where(Directory.Exists).SelectMany(Directory.GetDirectories)
                .Select(root => (ulong.TryParse(Path.GetFileName(root), NumberStyles.None,
                    CultureInfo.InvariantCulture, out ulong item) ? item : 0, root));
    }
}
