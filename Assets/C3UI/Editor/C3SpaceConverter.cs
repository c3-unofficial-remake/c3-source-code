// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3UI.Controls;
using UnityEditor.UIElements;

namespace C3UI.Editor
{
    // Unity's own enum conversion takes numbers, so gap="10" would import as
    // an off-scale 10px.
    public sealed class C3SpaceConverter : UxmlAttributeConverter<C3Space>
    {
        public override C3Space FromString(string value) => C3Insets.ParseSpace(value);

        public override string ToString(C3Space value) => value.ToString();
    }
}
