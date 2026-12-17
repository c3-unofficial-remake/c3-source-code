// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Controls
{
    /// <summary>
    /// A single-slot container painted with one 9-slice material. Children go
    /// into the slot; the material and its inset belong to the control.
    /// </summary>
    public abstract partial class C3MaterialContainer : VisualElement
    {
        private Vector2 designSize;

        protected C3MaterialContainer(string className, string material)
        {
            AddToClassList("c3-container");
            AddToClassList(className);
            styleSheets.Add(Resources.Load<StyleSheet>("C3Panels")
                ?? throw new InvalidOperationException("C3Panels.uss is missing."));
            Frame = new C3MaterialFrame { name = "frame", Material = material, pickingMode = PickingMode.Ignore };
            hierarchy.Add(Frame);
            Slot = new VisualElement { name = "slot" };
            Slot.AddToClassList("c3-slot");
            hierarchy.Add(Slot);
        }

        public C3MaterialFrame Frame { get; }
        public VisualElement Slot { get; }
        public override VisualElement contentContainer => Slot ?? this;

        /// <summary>
        /// The authored size. It becomes the element's size, and screens that
        /// scale the container to a viewport read it back from here. Concrete
        /// containers expose it as the <c>design-size</c> UXML attribute; the
        /// generator only reads attributes declared on an element class.
        /// </summary>
        public Vector2 DesignSize
        {
            get => designSize;
            set
            {
                designSize = value;
                if (value.x > 0) style.width = value.x;
                if (value.y > 0) style.height = value.y;
            }
        }
    }

    /// <summary>The frame material with its 5px slot inset.</summary>
    [UxmlElement]
    public partial class C3Panel : C3MaterialContainer
    {
        public C3Panel() : base("c3-panel", "frame") { }

        [UxmlAttribute("design-size")]
        public new Vector2 DesignSize
        {
            get => base.DesignSize;
            set => base.DesignSize = value;
        }
    }

    /// <summary>The paper material with its 16px slot inset and dark text.</summary>
    [UxmlElement]
    public partial class C3Paper : C3MaterialContainer
    {
        public C3Paper() : base("c3-paper", "paper") { }

        [UxmlAttribute("design-size")]
        public new Vector2 DesignSize
        {
            get => base.DesignSize;
            set => base.DesignSize = value;
        }
    }

    /// <summary>The tiled leather skin with no slot inset.</summary>
    [UxmlElement]
    public partial class C3Skin : C3MaterialContainer
    {
        public C3Skin() : base("c3-skin", "skin") { }

        [UxmlAttribute("design-size")]
        public new Vector2 DesignSize
        {
            get => base.DesignSize;
            set => base.DesignSize = value;
        }
    }
}
