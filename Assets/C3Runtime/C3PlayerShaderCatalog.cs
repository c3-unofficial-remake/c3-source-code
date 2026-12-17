// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using UnityEngine;

namespace C3Runtime
{
    public sealed class C3PlayerShaderCatalog : ScriptableObject
    {
        [SerializeField]
        private Shader[] shaders = Array.Empty<Shader>();

        public void SetShaders(Shader[] value)
        {
            shaders = value;
        }
    }
}
