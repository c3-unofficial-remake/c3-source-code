// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Globalization;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using UnityEngine;
using UnityEngine.UIElements;
using C3UI.Assets;
using C3UI.Controls;
using C3UI.Controls.Hud;
using C3UI.Controls.UnitControl;

namespace C3UI.Screens.UnitControl
{
    // One deposit icon: its centre as a fraction of the viewport (y down),
    // its atlas region and its opacity.
    public readonly struct C3ResourceIcon : IEquatable<C3ResourceIcon>
    {
        // The 60px 'hud.res.<type>' cell sized so its disc spans the share
        // of a command cell (C3UnitControl.CellSize) it does in the
        // original, scaled with the HUD.
        public const float Size = 50f;
        // The opaque disc spans half of the cell's side; the rest is the
        // icon's shadow.
        public const float DiscRadius = Size / 4;

        public C3ResourceIcon(Vector2 center, Rect uv, float alpha)
        {
            Center = center;
            Uv = uv;
            Alpha = alpha;
        }

        public Vector2 Center { get; }
        public Rect Uv { get; }
        public float Alpha { get; }

        public bool Equals(C3ResourceIcon other) => Center == other.Center && Uv == other.Uv && Alpha == other.Alpha;
    }

    // A building's HUD column: its bottom middle as a viewport fraction (y
    // down), over a mine's deposit icon when overDeposit. From there up: its
    // HP bar (Health, -1 for none, BarSize as viewport fractions), a mine's
    // count (peasants inside, coming, seats; no seats is no count), then its
    // status badge (C3StatusBadge.Entity). Size scales the count and the badge
    // with the camera's distance; the bar keeps the original's pixels.
    public readonly struct C3BuildingHud : IEquatable<C3BuildingHud>
    {
        public C3BuildingHud(Vector2 bottom, ulong entity, bool overDeposit, Vector2 barSize, float size,
            float health = -1f, byte inside = 0, byte coming = 0, byte seats = 0)
        {
            Size = size;
            Base = bottom;
            Entity = entity;
            OverDeposit = overDeposit;
            BarSize = barSize;
            Health = health;
            Inside = inside;
            Coming = coming;
            Seats = seats;
        }

        public Vector2 Base { get; }
        public ulong Entity { get; }
        public bool OverDeposit { get; }
        public Vector2 BarSize { get; }
        public float Size { get; }
        public float Health { get; }
        public byte Inside { get; }
        public byte Coming { get; }
        public byte Seats { get; }

        public C3BuildingHud WithHealth(float health) =>
            new(Base, Entity, OverDeposit, BarSize, Size, health, Inside, Coming, Seats);

        public C3BuildingHud WithCount(byte inside, byte coming, byte seats) =>
            new(Base, Entity, OverDeposit, BarSize, Size, Health, inside, coming, seats);

        public bool Equals(C3BuildingHud other) =>
            Base == other.Base && Entity == other.Entity && OverDeposit == other.OverDeposit && BarSize == other.BarSize &&
            Size == other.Size && Health == other.Health && Inside == other.Inside && Coming == other.Coming && Seats == other.Seats;
    }

    public enum C3StatusBadgeKind : byte { Research, Production, Transport }

    // What a building or transport the viewer may inspect is doing, at the
    // top of its column (C3BuildingHud):
    // its research or current product with progress (percent), the items
    // queued and why the line stalls, or the passengers by type (a slice of
    // the state's Passengers) with those aboard, those coming and the places,
    // as a mine's count reads. Icons index the state's BadgeIcons; -1 is none.
    public readonly struct C3StatusBadge : IEquatable<C3StatusBadge>
    {
        public C3StatusBadge(Vector2 center, C3StatusBadgeKind kind, int icon, byte progress = 0, short queued = 0,
            bool repeat = false, int stallIcon = -1, short inside = 0, short seats = 0, int firstPassenger = 0,
            byte passengerTypes = 0, ulong entity = 0, short coming = 0)
        {
            Entity = entity;
            Center = center;
            Kind = kind;
            Icon = icon;
            Progress = progress;
            Queued = queued;
            Repeat = repeat;
            StallIcon = stallIcon;
            Inside = inside;
            Coming = coming;
            Seats = seats;
            FirstPassenger = firstPassenger;
            PassengerTypes = passengerTypes;
        }

        public Vector2 Center { get; }
        public C3StatusBadgeKind Kind { get; }
        public int Icon { get; }
        public byte Progress { get; }
        public short Queued { get; }
        public bool Repeat { get; }
        public int StallIcon { get; }
        public short Inside { get; }
        public short Coming { get; }
        public short Seats { get; }
        public int FirstPassenger { get; }
        public byte PassengerTypes { get; }
        // The building or transport it belongs to.
        public ulong Entity { get; }

        public bool SameContent(in C3StatusBadge other) =>
            Kind == other.Kind && Icon == other.Icon && Progress == other.Progress && Queued == other.Queued &&
            Repeat == other.Repeat && StallIcon == other.StallIcon && Inside == other.Inside &&
            Coming == other.Coming && Seats == other.Seats && PassengerTypes == other.PassengerTypes;

        public bool Equals(C3StatusBadge other) =>
            Center == other.Center && FirstPassenger == other.FirstPassenger && Entity == other.Entity &&
            SameContent(other);
    }

    public readonly struct C3PassengerCount : IEquatable<C3PassengerCount>
    {
        public C3PassengerCount(int icon, short count, short coming = 0)
        {
            Icon = icon;
            Count = count;
            Coming = coming;
        }

        public int Icon { get; }
        // Aboard, and on the way aboard.
        public short Count { get; }
        public short Coming { get; }

        public bool Equals(C3PassengerCount other) => Icon == other.Icon && Count == other.Count && Coming == other.Coming;
    }

    public sealed class C3ResourceIconState
    {
        public Texture2D? Atlas { get; internal set; }
        // A live view of the presentation system's list: read it when
        // Changed fires or while drawing that frame, never keep it.
        public NativeArray<C3ResourceIcon>.ReadOnly Icons { get; internal set; }
        // Live views as Icons is.
        public NativeArray<C3BuildingHud>.ReadOnly Huds { get; internal set; }
        public NativeArray<C3StatusBadge>.ReadOnly Badges { get; internal set; }
        public NativeArray<C3PassengerCount>.ReadOnly Passengers { get; internal set; }
        // The badges' art by icon index; it only grows.
        public List<string> BadgeIcons { get; } = new();
        public event Action? Changed;

        internal void NotifyChanged() => Changed?.Invoke();
    }

    // The original's envhud: GUI images over the world, under the rest of
    // the interface, without a depth test. The icons share one atlas, so they
    // are one mesh.
    // A controls root of its own: it sits beside the HUD, not under it, and
    // its badges' frame and peasant resolve through its asset provider.
    internal sealed class C3ResourceIconsElement : C3ControlsRoot, IDisposable
    {
        // UI Toolkit mesh indices are 16-bit.
        private const int IconsPerMesh = ushort.MaxValue / 4;
        private readonly C3ResourceIconState state;
        private readonly C3UiScale uiScale;
        private NativeList<Vertex> vertices = new(Allocator.Persistent);
        private NativeList<ushort> indices = new(Allocator.Persistent);
        private readonly List<MineCount> counts = new();
        // Count strings by value, made once each and shared by the badges.
        private readonly string?[] insideTexts = new string?[byte.MaxValue + 1];
        private readonly string?[] comingTexts = new string?[byte.MaxValue + 1];
        private readonly string?[] seatTexts = new string?[byte.MaxValue + 1];
        private readonly List<StatusBadge> badges = new();
        // This frame's status badge of each building, by its id.
        private readonly Dictionary<ulong, int> badgeOf = new();
        // The HP bars to draw: panel rectangles and how full.
        private readonly List<(Rect Box, float Health)> bars = new();
        // Panel units between two parts of a column, and between a mine's
        // deposit icon's disc and its count, scaled with the HUD.
        private const float StackGap = 4f;
        private const float IconGap = 6f;
        private readonly Dictionary<int, string> numberTexts = new();

        public C3ResourceIconsElement(C3ResourceIconState state, C3UiScale uiScale, C3UiAssetProvider assets)
        {
            this.state = state;
            this.uiScale = uiScale;
            AssetProvider = assets;
            pickingMode = PickingMode.Ignore;
            style.position = Position.Absolute;
            style.left = 0f;
            style.right = 0f;
            style.top = 0f;
            style.bottom = 0f;
            styleSheets.Add(Resources.Load<StyleSheet>("C3ResourceIcons"));
            generateVisualContent += GenerateVisualContent;
            state.Changed += Refresh;
            RegisterCallback<AttachToPanelEvent>(_ => uiScale.Changed += Refresh);
            RegisterCallback<DetachFromPanelEvent>(_ => uiScale.Changed -= Refresh);
            RegisterCallback<GeometryChangedEvent>(_ => PlaceCounts());
        }

        public void Dispose()
        {
            state.Changed -= Refresh;
            uiScale.Changed -= Refresh;
            generateVisualContent -= GenerateVisualContent;
            if (vertices.IsCreated) vertices.Dispose();
            if (indices.IsCreated) indices.Dispose();
        }

        private void Refresh()
        {
            MarkDirtyRepaint();
            PlaceCounts();
        }

        // Each building's column from its bottom up: its HP bar, a mine's
        // count, its status badge, a gap apart. Text changes only when a
        // value does.
        private void PlaceCounts()
        {
            Rect destination = contentRect;
            int usedCounts = 0;
            int usedBadges = 0;
            bars.Clear();
            if (destination.width > 0f && destination.height > 0f)
            {
                float scale = C3HudLayout.Scale(uiScale, destination.width, destination.height);
                badgeOf.Clear();
                for (int index = 0; index < state.Badges.Length; index++) badgeOf[state.Badges[index].Entity] = index;
                foreach (C3BuildingHud hud in state.Huds)
                {
                    float x = Mathf.Round(destination.xMin + hud.Base.x * destination.width);
                    float y = Mathf.Round(destination.yMin + hud.Base.y * destination.height);
                    // The deposit icon keeps the original's size; the rest of
                    // the column grows and shrinks with the camera's distance.
                    float sized = scale * hud.Size;
                    if (hud.OverDeposit) y -= Mathf.Ceil(C3ResourceIcon.DiscRadius * scale + IconGap * sized);
                    if (hud.Health >= 0f)
                    {
                        float width = Mathf.Round(hud.BarSize.x * destination.width);
                        float height = hud.BarSize.y * destination.height;
                        bars.Add((new Rect(x - Mathf.Round(width * .5f), y - height, width, height), hud.Health));
                        y -= height + StackGap * sized;
                    }
                    if (hud.Seats > 0)
                    {
                        if (usedCounts == counts.Count)
                        {
                            counts.Add(new MineCount(this));
                            Add(counts[usedCounts]);
                        }
                        MineCount count = counts[usedCounts++];
                        count.Show(hud, x, y, sized);
                        y = count.Top - StackGap * sized;
                    }
                    if (!badgeOf.TryGetValue(hud.Entity, out int badge)) continue;
                    if (usedBadges == badges.Count)
                    {
                        badges.Add(new StatusBadge(this));
                        Add(badges[usedBadges]);
                    }
                    badges[usedBadges++].Show(state.Badges[badge], x, y, sized);
                }
            }
            for (int index = usedCounts; index < counts.Count; index++) counts[index].Hide();
            for (int index = usedBadges; index < badges.Count; index++) badges[index].Hide();
            MarkDirtyRepaint();
        }

        // The world overlay never takes the pointer: clicks, the middle-button
        // pan and hover reach the world through it. The reused frame and meter
        // clone pickable templates, so every descendant is set.
        private static void IgnorePointer(VisualElement element)
        {
            element.pickingMode = PickingMode.Ignore;
            foreach (VisualElement child in element.hierarchy.Children()) IgnorePointer(child);
        }

        private string Number(int value, string prefix = "")
        {
            int key = prefix.Length == 0 ? value : prefix[0] << 20 | value;
            if (!numberTexts.TryGetValue(key, out string? text))
                numberTexts.Add(key, text = prefix + value.ToString(CultureInfo.InvariantCulture));
            return text;
        }

        // The shown badges as text, in badge order.
        internal IEnumerable<string> BadgeTexts()
        {
            foreach (StatusBadge badge in badges)
                if (badge.Shown) yield return badge.Description;
        }

        // Each shown badge's box in view pixels (origin top left).
        internal IEnumerable<(string Text, Rect Box)> BadgeBoxes(float pixelWidth, float pixelHeight)
        {
            Rect root = panel.visualTree.layout;
            foreach (StatusBadge badge in badges)
            {
                if (!badge.Shown) continue;
                Rect bound = badge.worldBound;
                yield return (badge.Description, Rect.MinMaxRect(bound.xMin / root.width * pixelWidth,
                    bound.yMin / root.height * pixelHeight, bound.xMax / root.width * pixelWidth,
                    bound.yMax / root.height * pixelHeight));
            }
        }

        // The middle of each shown badge in screen pixels (origin bottom left)
        // of a view this many pixels across.
        internal IEnumerable<(string Text, Vector2 Point)> BadgeScreenPoints(float pixelWidth, float pixelHeight)
        {
            Rect root = panel.visualTree.layout;
            foreach (StatusBadge badge in badges)
            {
                if (!badge.Shown) continue;
                Vector2 center = badge.worldBound.center;
                yield return (badge.Description, new Vector2(center.x / root.width * pixelWidth,
                    pixelHeight - center.y / root.height * pixelHeight));
            }
        }

        // The frame, then the research or product icon over its meter, the
        // queued count or the repeat sign and the stall icon; or each
        // passenger type's icon and count, then those aboard of the places,
        // each with '+K' in the HUD's queued colour while units walk aboard.
        private sealed class StatusBadge : VisualElement
        {
            private readonly C3ResourceIconsElement owner;
            private readonly VisualElement main = new() { pickingMode = PickingMode.Ignore };
            private readonly C3Image icon = Image("c3-status-badge-icon");
            private readonly C3UnitMeter meter = new() { Framed = true };
            private readonly Label queued = new() { pickingMode = PickingMode.Ignore };
            private readonly C3Image repeat = Image("c3-status-badge-repeat");
            private readonly C3Image stall = Image("c3-status-badge-stall");
            private readonly List<(C3Image Icon, Label Count, Label Coming)> passengers = new();
            private readonly Label inside = new() { pickingMode = PickingMode.Ignore };
            private readonly Label coming = Coming();
            private readonly Label seats = new() { pickingMode = PickingMode.Ignore };
            private C3StatusBadge shown;
            private int shownPassengers;

            public StatusBadge(C3ResourceIconsElement owner)
            {
                this.owner = owner;
                pickingMode = PickingMode.Ignore;
                AddToClassList("c3-status-badge");
                Add(new C3MaterialFrame { Material = "tooltip", pickingMode = PickingMode.Ignore });
                main.AddToClassList("c3-status-badge-main");
                main.Add(icon);
                main.Add(meter);
                Add(main);
                queued.AddToClassList("c3-status-badge-queued");
                Add(queued);
                repeat.Source = "hud-material://sign.infinity";
                Add(repeat);
                Add(stall);
                Add(inside);
                Add(coming);
                seats.AddToClassList("c3-status-badge-seats");
                Add(seats);
                style.display = DisplayStyle.None;
                IgnorePointer(this);
            }

            public bool Shown { get; private set; }

            public string Description { get; private set; } = string.Empty;

            private static Label Coming()
            {
                var label = new Label { pickingMode = PickingMode.Ignore };
                label.AddToClassList("c3-status-badge-coming");
                return label;
            }

            private static C3Image Image(string className)
            {
                var image = new C3Image { BackgroundSize = C3BackgroundSize.Contain, pickingMode = PickingMode.Ignore };
                image.AddToClassList(className);
                return image;
            }

            private string Source(int index) => index >= 0 && index < owner.state.BadgeIcons.Count
                ? owner.state.BadgeIcons[index] : string.Empty;

            private static void Display(VisualElement element, bool visible) =>
                element.style.display = visible ? DisplayStyle.Flex : DisplayStyle.None;

            // Its bottom middle at x, y, wherever that is: off the view, it
            // goes off the view with its building.
            public void Show(C3StatusBadge badge, float x, float y, float scale)
            {
                int passengerHash = PassengerHash(badge);
                if (!Shown || !badge.SameContent(shown) || passengerHash != shownPassengers)
                {
                    bool transport = badge.Kind == C3StatusBadgeKind.Transport;
                    Display(main, !transport);
                    icon.Source = Source(badge.Icon);
                    meter.Value = badge.Progress / 100f;
                    Display(queued, !transport && badge.Queued > 1);
                    if (badge.Queued > 1) queued.text = owner.Number(badge.Queued, "x");
                    Display(repeat, !transport && badge.Repeat);
                    Display(stall, !transport && badge.StallIcon >= 0);
                    stall.Source = Source(badge.StallIcon);
                    ShowPassengers(badge, transport);
                    shown = badge;
                    shownPassengers = passengerHash;
                    Description = Describe(badge, transport);
                }
                style.left = Mathf.Round(x);
                style.top = Mathf.Round(y);
                style.scale = new Scale(new Vector2(scale, scale));
                if (Shown) return;
                Shown = true;
                style.display = DisplayStyle.Flex;
            }

            private int PassengerHash(in C3StatusBadge badge)
            {
                int hash = 17;
                for (int index = 0; index < badge.PassengerTypes; index++)
                {
                    C3PassengerCount passenger = owner.state.Passengers[badge.FirstPassenger + index];
                    hash = ((hash * 31 + passenger.Icon) * 31 + passenger.Count) * 31 + passenger.Coming;
                }
                return hash;
            }

            private void ShowPassengers(in C3StatusBadge badge, bool transport)
            {
                int types = transport ? badge.PassengerTypes : 0;
                while (passengers.Count < types)
                {
                    C3Image passengerIcon = Image("c3-status-badge-passenger");
                    var count = new Label { pickingMode = PickingMode.Ignore };
                    count.AddToClassList("c3-status-badge-count");
                    Label typeComing = Coming();
                    typeComing.AddToClassList("c3-status-badge-type-coming");
                    Insert(IndexOf(inside), passengerIcon);
                    Insert(IndexOf(inside), count);
                    Insert(IndexOf(inside), typeComing);
                    passengers.Add((passengerIcon, count, typeComing));
                }
                for (int index = 0; index < passengers.Count; index++)
                {
                    bool used = index < types;
                    Display(passengers[index].Icon, used);
                    Display(passengers[index].Count, used);
                    if (!used)
                    {
                        Display(passengers[index].Coming, false);
                        continue;
                    }
                    C3PassengerCount passenger = owner.state.Passengers[badge.FirstPassenger + index];
                    passengers[index].Icon.Source = Source(passenger.Icon);
                    passengers[index].Count.text = owner.Number(passenger.Count);
                    Display(passengers[index].Coming, passenger.Coming > 0);
                    passengers[index].Count.EnableInClassList("c3-status-badge-count-coming", passenger.Coming > 0);
                    if (passenger.Coming > 0) passengers[index].Coming.text = owner.Number(passenger.Coming, "+");
                }
                Display(inside, transport);
                Display(coming, transport && badge.Coming > 0);
                Display(seats, transport);
                if (!transport) return;
                inside.text = owner.Number(badge.Inside);
                if (badge.Coming > 0) coming.text = owner.Number(badge.Coming, "+");
                seats.text = owner.Number(badge.Seats, "/");
            }

            // Only on change; the scenario reads it.
            private string Describe(in C3StatusBadge badge, bool transport)
            {
                string text = badge.Kind + ":";
                if (transport)
                {
                    for (int index = 0; index < badge.PassengerTypes; index++)
                    {
                        C3PassengerCount passenger = owner.state.Passengers[badge.FirstPassenger + index];
                        text += " " + Source(passenger.Icon) + " " + passenger.Count +
                            (passenger.Coming > 0 ? "+" + passenger.Coming : string.Empty);
                    }
                    return text + " " + badge.Inside + (badge.Coming > 0 ? "+" + badge.Coming : string.Empty) +
                        "/" + badge.Seats;
                }
                text += " " + Source(badge.Icon) + " " + badge.Progress + "%";
                if (badge.Queued > 1) text += " x" + badge.Queued;
                if (badge.Repeat) text += " repeat";
                if (badge.StallIcon >= 0) text += " stall " + Source(badge.StallIcon);
                return text;
            }

            public void Hide()
            {
                if (!Shown) return;
                Shown = false;
                style.display = DisplayStyle.None;
            }
        }

        // The counts shown, in icon order.
        internal IEnumerable<string> CountTexts()
        {
            foreach (MineCount count in counts)
                if (count.Shown) yield return count.Text;
        }

        // The shown counts' frame and peasant art that does not resolve.
        internal IEnumerable<string> MissingCountArt()
        {
            foreach (MineCount count in counts)
                if (count.Shown)
                    foreach (C3Image image in count.Query<C3Image>().ToList())
                        if (image.Source.Length != 0 && !image.Resolves()) yield return image.Source;
        }

        // 'N', then '+K' in the HUD's queued colour while peasants walk in,
        // then '/M', on the tooltip's frame.
        private sealed class MineCount : VisualElement
        {
            private readonly C3ResourceIconsElement owner;
            private readonly Label inside = new();
            private readonly Label coming = new();
            private readonly Label seats = new();
            private int shownInside = -1;
            private int shownComing = -1;
            private int shownSeats = -1;

            public float Top { get; private set; }

            public MineCount(C3ResourceIconsElement owner)
            {
                this.owner = owner;
                // The badge stacked over this count moves once its height is known.
                RegisterCallback<GeometryChangedEvent>(change =>
                {
                    if (!Mathf.Approximately(change.oldRect.height, change.newRect.height)) owner.PlaceCounts();
                });
                pickingMode = PickingMode.Ignore;
                AddToClassList("c3-mine-count");
                Add(new C3MaterialFrame { Material = "tooltip", pickingMode = PickingMode.Ignore });
                coming.AddToClassList("c3-mine-count-coming");
                // The idle-peasants status art, the HUD's peasant.
                var peasant = new C3Image
                {
                    Source = "hud-material://icons.control.idlepeasants",
                    BackgroundSize = C3BackgroundSize.Contain,
                    pickingMode = PickingMode.Ignore
                };
                peasant.AddToClassList("c3-mine-count-peasant");
                Add(peasant);
                Add(inside);
                Add(coming);
                Add(seats);
                IgnorePointer(this);
            }

            public bool Shown { get; private set; }

            public string Text => inside.text + (shownComing > 0 ? coming.text : string.Empty) + seats.text;

            // Its bottom middle at x, y, scaled up from there.
            public void Show(C3BuildingHud hud, float x, float y, float scale)
            {
                if (hud.Inside != shownInside)
                {
                    shownInside = hud.Inside;
                    inside.text = owner.insideTexts[hud.Inside] ??= hud.Inside.ToString(CultureInfo.InvariantCulture);
                }
                if (hud.Coming != shownComing)
                {
                    shownComing = hud.Coming;
                    coming.text = owner.comingTexts[hud.Coming] ??= "+" + hud.Coming.ToString(CultureInfo.InvariantCulture);
                    coming.style.display = hud.Coming > 0 ? DisplayStyle.Flex : DisplayStyle.None;
                }
                if (hud.Seats != shownSeats)
                {
                    shownSeats = hud.Seats;
                    seats.text = owner.seatTexts[hud.Seats] ??= "/" + hud.Seats.ToString(CultureInfo.InvariantCulture);
                }
                Top = y - (float.IsNaN(layout.height) ? 0f : layout.height) * scale;
                style.left = x;
                style.top = y;
                style.scale = new Scale(new Vector2(scale, scale));
                if (Shown) return;
                Shown = true;
                style.display = DisplayStyle.Flex;
            }

            public void Hide()
            {
                if (!Shown) return;
                Shown = false;
                style.display = DisplayStyle.None;
            }
        }

        private void GenerateVisualContent(MeshGenerationContext context)
        {
            Rect destination = contentRect;
            if (destination.width <= 0f || destination.height <= 0f) return;
            foreach ((Rect box, float health) in bars) DrawBar(context, box, health);
            if (state.Atlas == null) return;
            for (int offset = 0; offset < state.Icons.Length; offset += IconsPerMesh)
            {
                int count = Math.Min(IconsPerMesh, state.Icons.Length - offset);
                vertices.ResizeUninitialized(count * 4);
                indices.ResizeUninitialized(count * 6);
                new BuildMeshJob
                {
                    Icons = state.Icons,
                    Offset = offset,
                    Destination = destination,
                    Size = C3ResourceIcon.Size * C3HudLayout.Scale(uiScale, destination.width, destination.height),
                    Vertices = vertices.AsArray(),
                    Indices = indices.AsArray()
                }.Run();
                MeshWriteData mesh = context.Allocate(count * 4, count * 6, state.Atlas);
                mesh.SetAllVertices(vertices.AsArray());
                mesh.SetAllIndices(indices.AsArray());
            }
        }

        // The original's bar: eight pixel rows, a dark frame top and bottom
        // and past the fill, six shaded fill rows from red through yellow to
        // green, black corners on its left end.
        private static void DrawBar(MeshGenerationContext context, Rect box, float health)
        {
            float pixel = box.height / 8f;
            MeshWriteData mesh = context.Allocate(11 * 4, 11 * 6);
            int quad = 0;
            void Quad(float left, float top, float right, float bottom, Color color)
            {
                ushort first = (ushort)(quad++ * 4);
                mesh.SetNextVertex(new Vertex { position = new Vector3(left, top, Vertex.nearZ), tint = color });
                mesh.SetNextVertex(new Vertex { position = new Vector3(right, top, Vertex.nearZ), tint = color });
                mesh.SetNextVertex(new Vertex { position = new Vector3(right, bottom, Vertex.nearZ), tint = color });
                mesh.SetNextVertex(new Vertex { position = new Vector3(left, bottom, Vertex.nearZ), tint = color });
                mesh.SetNextIndex(first);
                mesh.SetNextIndex((ushort)(first + 1));
                mesh.SetNextIndex((ushort)(first + 2));
                mesh.SetNextIndex((ushort)(first + 2));
                mesh.SetNextIndex((ushort)(first + 3));
                mesh.SetNextIndex(first);
            }
            // Row 0 is the bottom one.
            float Top(int row) => box.yMax - (row + 1) * pixel;
            Quad(box.xMin, box.yMin, box.xMax, box.yMax, new Color(.05f, .05f, .05f, 1f));
            float fill = Mathf.Max(3f, Mathf.Floor(health * box.width / pixel)) * pixel;
            float percentage = health * 1.2f - .2f;
            Color basis = new(
                Mathf.Clamp01((percentage >= .66f ? 2f - 2f * percentage : 1f) * .525f),
                Mathf.Clamp01((percentage >= .66f ? 1f : 2f * percentage) * .525f), 0f, 1f);
            for (int row = 1; row <= 6; row++)
            {
                float shade = row >= 6 ? 1.5f : row >= 5 ? 1.25f : row < 2 ? .6f : row < 3 ? .8f : 1f;
                Color color = new(Mathf.Clamp01(basis.r * shade), Mathf.Clamp01(basis.g * shade), 0f, 1f);
                Quad(box.xMin, Top(row), box.xMin + fill, Top(row) + pixel, color);
            }
            for (int row = 1; row <= 6; row += 5)
            {
                Quad(box.xMin, Top(row), box.xMin + pixel, Top(row) + pixel, Color.black);
                Quad(box.xMax - pixel, Top(row), box.xMax, Top(row) + pixel, Color.black);
            }
        }

        [BurstCompile]
        private struct BuildMeshJob : IJob
        {
            [ReadOnly] public NativeArray<C3ResourceIcon>.ReadOnly Icons;
            public int Offset;
            public Rect Destination;
            public float Size;
            public NativeArray<Vertex> Vertices;
            public NativeArray<ushort> Indices;

            public void Execute()
            {
                for (int index = 0; index < Vertices.Length / 4; index++)
                {
                    C3ResourceIcon icon = Icons[Offset + index];
                    float x = Destination.xMin + icon.Center.x * Destination.width;
                    float y = Destination.yMin + icon.Center.y * Destination.height;
                    float half = Size * .5f;
                    // GUI images snap to whole pixels, as the original rounds
                    // the projected anchor.
                    x = Mathf.Round(x - half);
                    y = Mathf.Round(y - half);
                    float side = half * 2f;
                    Color tint = new(1f, 1f, 1f, icon.Alpha);
                    int first = index * 4;
                    Vertices[first] = Vertex(x, y, icon.Uv.xMin, icon.Uv.yMax, tint);
                    Vertices[first + 1] = Vertex(x + side, y, icon.Uv.xMax, icon.Uv.yMax, tint);
                    Vertices[first + 2] = Vertex(x + side, y + side, icon.Uv.xMax, icon.Uv.yMin, tint);
                    Vertices[first + 3] = Vertex(x, y + side, icon.Uv.xMin, icon.Uv.yMin, tint);
                    int triangle = index * 6;
                    Indices[triangle] = (ushort)first;
                    Indices[triangle + 1] = (ushort)(first + 1);
                    Indices[triangle + 2] = (ushort)(first + 2);
                    Indices[triangle + 3] = (ushort)(first + 2);
                    Indices[triangle + 4] = (ushort)(first + 3);
                    Indices[triangle + 5] = (ushort)first;
                }
            }

            private static Vertex Vertex(float x, float y, float u, float v, Color tint) => new()
            {
                position = new Vector3(x, y, UnityEngine.UIElements.Vertex.nearZ),
                tint = tint,
                uv = new Vector2(u, v)
            };
        }
    }
}
