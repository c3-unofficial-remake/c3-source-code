// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using UnityEngine.UIElements;

namespace C3UI.Localization
{
    public sealed class C3LocalizedLabel : Label
    {
        private string source = string.Empty;

        public C3LocalizedLabel() { }

        public C3LocalizedLabel(string text)
        {
            Source = text;
        }

        public C3LocalizedLabel(string key, string fallback)
        {
            source = fallback;
            C3UiText.ApplyKey(this, key, fallback);
        }

        public string Source
        {
            get => source;
            set
            {
                source = value;
                C3UiText.Apply(this, value);
            }
        }
    }
}
