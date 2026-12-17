// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3UI.Controls;
using UnityEditor.UIElements;

namespace C3UI.Editor
{
    public sealed class C3InsetsConverter : UxmlAttributeConverter<C3Insets>
    {
        public override C3Insets FromString(string value) => C3Insets.Parse(value);

        public override string ToString(C3Insets value) => value.ToString();
    }
}
