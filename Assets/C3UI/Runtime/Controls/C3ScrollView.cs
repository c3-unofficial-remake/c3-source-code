// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3UI.Assets;
using System;
using System.Globalization;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Controls
{
    [UxmlElement]
    public partial class C3ScrollView : ScrollView
    {
        private C3UiAssetProvider? assetProvider;
        private VisualElement? contentColumn;

        public C3ScrollView() : base(ScrollViewMode.Vertical)
        {
            verticalScroller.AddToClassList("c3-scroller");
            VisualElement scrollContainer = verticalScroller.parent
                ?? throw new InvalidOperationException("ScrollView has no vertical layout container.");
            VerticalRail = new VisualElement { name = "vertical-rail" };
            VerticalRail.AddToClassList("c3-scroll-view-vertical-rail");
            scrollContainer.hierarchy.Insert(
                scrollContainer.hierarchy.IndexOf(verticalScroller),
                VerticalRail);
            // Stationary skin under the whole view: covers the scrollbar column
            // (including its 1px track gap and any resize-grip room) while the
            // scrolling skin or a table's column skins paint over the viewport.
            backdrop = new C3MaterialFrame
            {
                name = "backdrop", Material = "skin", pickingMode = PickingMode.Ignore,
                style = { position = Position.Absolute, left = 0, top = 0, right = 0, bottom = 0 }
            };
            backdrop.AddToClassList("c3-scroll-view-skin");
            hierarchy.Insert(0, backdrop);
            // The skin is the content's first child, stretched over it, so it
            // scrolls with the rows; the content is never shorter than the
            // view, so a short list's skin still fills it. Inline: a panel
            // without the controls' style sheets lays it out the same.
            contentContainer.style.minHeight = Length.Percent(100);
            skin = new C3MaterialFrame
            {
                name = "skin", Material = "skin", pickingMode = PickingMode.Ignore,
                style = { position = Position.Absolute, left = 0, top = 0, right = 0, bottom = 0 }
            };
            skin.AddToClassList("c3-scroll-view-skin");
            contentContainer.Add(skin);
            // A non-scrolling list still shows its thumb parked at the top, matching
            // the original's scrollbar. Unity hides the dragger whenever it recomputes the scroller range:
            // on the view's geometry, in its own earlier callback, so show it again in the same pass
            // (a resize never draws a frame without it), and on the following frame after a deferred update.
            contentContainer.RegisterCallback<GeometryChangedEvent>(_ => ShowDraggerNowAndLater());
            contentViewport.RegisterCallback<GeometryChangedEvent>(_ => ShowDraggerNowAndLater());
            verticalScroller.valueChanged += _ => schedule.Execute(ShowDragger);
            // Below the scroll view, ahead of its own jumping wheel handler.
            scrollContainer.RegisterCallback<WheelEvent>(GlideWheel);
            verticalScroller.lowButton.SetAction(() => GlideBy(-verticalScroller.slider.pageSize), ArrowDelay, ArrowInterval);
            verticalScroller.highButton.SetAction(() => GlideBy(verticalScroller.slider.pageSize), ArrowDelay, ArrowInterval);
            RegisterCallback<NavigationMoveEvent>(_ => navigationFrom = verticalScroller.value, TrickleDown.TrickleDown);
            RegisterCallback<NavigationMoveEvent>(_ => GlideFrom(navigationFrom));
            RegisterCallback<AttachToPanelEvent>(_ =>
            {
                ApplyVerticalScrollerSkin();
                assetProvider = GetFirstAncestorOfType<C3ControlsRoot>()?.AssetProvider;
                if (assetProvider != null) assetProvider.Changed += ApplyVerticalScrollerSkin;
            });
            RegisterCallback<DetachFromPanelEvent>(_ =>
            {
                if (assetProvider != null) assetProvider.Changed -= ApplyVerticalScrollerSkin;
                assetProvider = null;
            });
        }

        /// <summary>
        /// Explicit slot immediately before the generated vertical scroller.
        /// Chrome such as a separator belongs here instead of depending on
        /// Unity's private ScrollView child ordering.
        /// </summary>
        public VisualElement VerticalRail { get; }

        private readonly C3MaterialFrame backdrop;
        private readonly C3MaterialFrame skin;

        // Whether the view draws the skin. Clearing the
        // content takes the scrolling skin with it: clear a row container instead.
        [UxmlAttribute("skin")]
        public bool Skin
        {
            get => skin.style.display != DisplayStyle.None;
            set
            {
                StyleEnum<DisplayStyle> display = value ? StyleKeyword.Null : DisplayStyle.None;
                skin.style.display = display;
                backdrop.style.display = display;
            }
        }

        // Stationary skin under the scrollbar column when the content paints
        // its own scrolling column skins (C3Table).
        internal bool Backdrop
        {
            get => backdrop.style.display != DisplayStyle.None;
            set => backdrop.style.display = value ? StyleKeyword.Null : DisplayStyle.None;
        }

        private C3Rule? metalDivider;

        // A framed list's stock metal rule between the content and the
        // scrollbar, as C3Table and the chat draw it; the rail
        // shows only while the scrollbar does.
        [UxmlAttribute("show-metal-divider")]
        public bool ShowMetalDivider
        {
            get => metalDivider != null;
            set
            {
                if (value == (metalDivider != null)) return;
                if (value)
                {
                    metalDivider = new C3Rule { name = "metal-divider", Orientation = C3RuleOrientation.Vertical };
                    VerticalRail.Add(metalDivider);
                    contentViewport.RegisterCallback<GeometryChangedEvent>(FollowScroller);
                }
                else
                {
                    metalDivider!.RemoveFromHierarchy();
                    metalDivider = null;
                    contentViewport.UnregisterCallback<GeometryChangedEvent>(FollowScroller);
                }
            }
        }

        private bool clearsGrip;

        // A window's resize grip lies over the corner under a scrollbar that
        // runs down to the window's edge: the scrollbar then ends above it,
        // its bottom padding (beyond its border) as tall as the scrollbar's
        // content is wide.
        [UxmlAttribute("clears-grip")]
        public bool ClearsGrip
        {
            get => clearsGrip;
            set
            {
                if (value == clearsGrip) return;
                clearsGrip = value;
                if (value) verticalScroller.RegisterCallback<GeometryChangedEvent>(FitGripRoom);
                else verticalScroller.UnregisterCallback<GeometryChangedEvent>(FitGripRoom);
                FitGripRoom(null);
            }
        }

        private void FitGripRoom(GeometryChangedEvent? _)
        {
            Scroller scroller = verticalScroller;
            if (!clearsGrip)
            {
                scroller.style.paddingBottom = StyleKeyword.Null;
                scroller.highButton.style.bottom = StyleKeyword.Null;
                scroller.slider.style.bottom = StyleKeyword.Null;
                return;
            }
            IResolvedStyle resolved = scroller.resolvedStyle;
            float room = resolved.width - resolved.borderLeftWidth - resolved.borderRightWidth
                - resolved.paddingLeft - resolved.paddingRight;
            float arrow = scroller.highButton.resolvedStyle.height;
            if (!float.IsFinite(room) || room <= 0 || !float.IsFinite(arrow)) return;
            scroller.style.paddingBottom = room;
            // The arrows and the track between them are placed absolutely
            // (C3ControlSkins.uss), from the padding's outer edge.
            scroller.highButton.style.bottom = room;
            scroller.slider.style.bottom = arrow + room;
        }

        private void FollowScroller(GeometryChangedEvent _) =>
            VerticalRail.style.display = verticalScroller.resolvedStyle.display == DisplayStyle.None
                ? DisplayStyle.None
                : DisplayStyle.Flex;

        // Fixed content belongs beside the full-height scrollbar. The existing
        // viewport keeps owning scrolling and clipping below these controls.
        internal void AddHeader(VisualElement header)
        {
            if (contentColumn == null)
            {
                VisualElement container = contentViewport.parent;
                contentColumn = new VisualElement();
                contentColumn.AddToClassList("c3-scroll-view-content-column");
                container.hierarchy.Insert(container.hierarchy.IndexOf(contentViewport), contentColumn);
                contentColumn.hierarchy.Add(contentViewport);
            }
            contentColumn.hierarchy.Insert(contentColumn.hierarchy.IndexOf(contentViewport), header);
        }

        // Some steps glide, others jump. Anything that sets
        // the offset during a glide ends it.
        private const float GlideTime = 0.04f;
        // A touchpad's scroll (C3WheelSource) moves this share of a wheel's
        // distance for the same delta, and eases out over about this many
        // seconds, so it follows the fingers without jumping. Tuned by feel
        // on real touchpads.
        private const float TouchpadScale = 0.5f;
        private const float TouchpadSmoothSeconds = 0.05f;
        // A slow frame advances the glide as far as this, so it never
        // finishes in one jump.
        private const float GlideMaxFrame = 1 / 30f;
        // The stock scroller's arrow repeat, in milliseconds.
        private const long ArrowDelay = 250;
        private const long ArrowInterval = 30;
        // The theme sets a dimension, which reads only as a string.
        private static readonly CustomStyleProperty<string> WheelLineHeight = new("--unity-scroll-view-line-height");

        private IVisualElementScheduledItem? glide;
        private float glideTarget;
        private float glideShown;
        private float navigationFrom;
        private float glideTime = GlideTime;
        private readonly C3WheelSource wheelSource = new();

        private bool Gliding => glide?.isActive == true && verticalScroller.value == glideShown;

        // Where the view is headed: a new step adds to it.
        private float Destination => Gliding ? glideTarget : verticalScroller.value;

        public void ScrollToSmoothly(VisualElement child)
        {
            float shown = verticalScroller.value;
            verticalScroller.value = Destination;
            ScrollTo(child);
            float target = verticalScroller.value;
            verticalScroller.value = shown;
            GlideTo(target);
        }

        private void GlideWheel(WheelEvent evt)
        {
            bool zoom = Application.platform is RuntimePlatform.OSXEditor or RuntimePlatform.OSXPlayer
                ? evt.commandKey
                : evt.ctrlKey;
            Scroller scroller = verticalScroller;
            if (zoom || scroller.highValue == scroller.lowValue) return;
            float line = customStyle.TryGetValue(WheelLineHeight, out string height) &&
                float.TryParse(height.Replace("px", ""), NumberStyles.Float, CultureInfo.InvariantCulture, out float parsed)
                    ? parsed
                    : mouseWheelScrollSize;
            (bool touchpad, Vector2 delta) = wheelSource.Read(evt, this);
            float from = Destination;
            float target = Clamp(from + delta.y * (touchpad ? TouchpadScale : 1f) * line * Direction);
            // At its end the view passes the wheel on to the one around it,
            // unless it is still gliding there.
            if (target == from && !Gliding && nestedInteractionKind != NestedInteractionKind.StopScrolling) return;
            evt.StopPropagation();
            // The view covers 95% of the way in three time constants. The
            // platform adds a touchpad's momentum: a wheel's glide would lag.
            GlideTo(target, touchpad ? TouchpadSmoothSeconds / 3f : GlideTime);
        }

        private void GlideBy(float page) => GlideTo(Destination + page * Direction);

        // Unity's keyboard paging has moved the view from where it showed:
        // glide the same step on from the destination instead.
        private void GlideFrom(float shown)
        {
            float step = verticalScroller.value - shown;
            if (step == 0) return;
            bool gliding = glide?.isActive == true && glideShown == shown;
            float target = (gliding ? glideTarget : shown) + step;
            verticalScroller.value = shown;
            GlideTo(target);
        }

        private float Direction => verticalScroller.lowValue < verticalScroller.highValue ? 1f : -1f;

        private float Clamp(float value) => Mathf.Clamp(value,
            Mathf.Min(verticalScroller.lowValue, verticalScroller.highValue),
            Mathf.Max(verticalScroller.lowValue, verticalScroller.highValue));

        private void GlideTo(float target, float time = GlideTime)
        {
            glideTime = time;
            glideTarget = Clamp(target);
            glideShown = verticalScroller.value;
            if (glideTarget == glideShown)
            {
                glide?.Pause();
                return;
            }
            if (glide == null) glide = schedule.Execute(GlideFrame).Every(0);
            else if (!glide.isActive) glide.Resume();
        }

        private void GlideFrame(TimerState time)
        {
            Scroller scroller = verticalScroller;
            if (scroller.value != glideShown)
            {
                glide!.Pause();
                return;
            }
            // The content can shrink under a glide.
            float target = Clamp(glideTarget);
            float frame = Mathf.Min(time.deltaTime / 1000f, GlideMaxFrame);
            float next = Mathf.Lerp(scroller.value, target, 1 - Mathf.Exp(-frame / glideTime));
            if (Mathf.Abs(target - next) < 0.5f) next = target;
            scroller.value = next;
            glideShown = scroller.value;
            if (glideShown == target) glide!.Pause();
        }

        private void ShowDraggerNowAndLater()
        {
            ShowDragger();
            schedule.Execute(ShowDragger);
        }

        private void ShowDragger()
        {
            VisualElement? dragger = verticalScroller.slider.Q(className: BaseSlider<float>.draggerUssClassName);
            if (dragger == null) return;
            // Clearing Unity's inline hide lets a hidden ancestor still hide it.
            dragger.style.visibility = StyleKeyword.Null;
            // An empty range places Unity's thumb at the far end; the original's
            // stays at the top.
            if (verticalScroller.highValue <= verticalScroller.lowValue)
                dragger.style.translate = new Translate(0, 0);
        }

        private void ApplyVerticalScrollerSkin()
        {
            Scroller scroller = verticalScroller;
            C3ControlSkin.ApplyBackground(
                scroller.lowButton,
                "hud-material://scroller.btn.up");
            C3ControlSkin.ApplyBackground(
                scroller.highButton,
                "hud-material://scroller.btn.down");

            VisualElement? tracker = scroller.slider.Q(
                className: BaseSlider<float>.trackerUssClassName);
            VisualElement? dragger = scroller.slider.Q(
                className: BaseSlider<float>.draggerUssClassName);
            if (tracker != null)
            {
                C3ControlSkin.ApplyBackground(
                    tracker,
                    "hud-material://scroller.tile");
            }

            if (dragger != null)
            {
                C3ControlSkin.ApplyBackground(
                    dragger,
                    "hud-material://scroller.btn");
            }
        }
    }
}
