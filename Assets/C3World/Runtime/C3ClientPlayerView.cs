// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace C3World
{
    // One reporter per client session. Reliable deltas preserve the final change
    // when a player stops moving; no periodic heartbeat or idle recording cost.
    // State goes at most every SampleInterval; an input edge goes in the
    // frame it happens, with the pointer and hover it happened under.
    public sealed class C3ClientPlayerView
    {
        private readonly C3ClientSession client;
        private readonly List<C3PlayerInput> inputs = new();
        private ulong[] selection = Array.Empty<ulong>();
        private IReadOnlyList<WorldEntityId>? given;
        private ulong[] normalized = Array.Empty<ulong>();
        private int2 viewport;
        private (ushort X, ushort Y, float3? Terrain, WorldEntityId? Entity) pointer;
        private C3PlayerUiHover? uiHover;
        private bool sampled;
        private double lastTime = double.NegativeInfinity;
        private EntityQuery clock;
        private bool hasClock;
        public const double SampleInterval = 1 / 12.0;
        internal Func<double> Clock { get; set; } = () => UnityEngine.Time.timeAsDouble;
        public WorldEntityId? CursorEntity { get; set; }
        public C3PlayerUiHover? UiHover { get; set; }
        // Screen pixels, origin bottom left, and the viewport they are in.
        public float2 Pointer { get; set; }
        public int2 Viewport { get; set; }
        public C3PlayerModifiers Modifiers { get; set; }
        // The armed command (empty when none), the game cursor's kind plus
        // one, and whether a menu is open over the match.
        public string ArmedCommand { get; set; } = string.Empty;
        public byte CursorKind { get; set; }
        public bool InMenu { get; set; }
        // The placement ghosts and the formation preview shown this frame.
        public List<C3PlayerGhost> Ghosts { get; } = new();
        public C3PlayerFormation? Formation { get; set; }
        public C3PlayerMarketView Market { get; set; }
        private C3PlayerMarketView market;
        // A new list on each change, sorted by group then id.
        public IReadOnlyList<(int Group, WorldEntityId Id)> ControlGroups { get; set; } = Array.Empty<(int, WorldEntityId)>();
        private IReadOnlyList<(int Group, WorldEntityId Id)> controlGroups = Array.Empty<(int, WorldEntityId)>();
        private double groupsChangedAt = double.NegativeInfinity, selectionChangedAt = double.NegativeInfinity;
        // A new list on each change, in the queue's order.
        public IReadOnlyList<C3PlayerPlanItem> Plans { get; set; } = Array.Empty<C3PlayerPlanItem>();
        private IReadOnlyList<C3PlayerPlanItem> plans = Array.Empty<C3PlayerPlanItem>();
        private double plansChangedAt = double.NegativeInfinity;
        public C3PlayerFormationChoice FormationChoice { get; set; } = new(-1, 0);
        private C3PlayerFormationChoice formationChoice = new(-1, 0);
        private double choiceChangedAt = double.NegativeInfinity;
        // Goes when it changes, a zoom or a pan, and again for a while after.
        public C3PlayerMinimapView MinimapView { get; set; } = C3PlayerMinimapView.Whole;
        private C3PlayerMinimapView minimapView = C3PlayerMinimapView.Whole;
        private double minimapChangedAt = double.NegativeInfinity;
        private double marketChangedAt = double.NegativeInfinity;
        private (string Armed, byte Cursor, bool Menu) mode = (string.Empty, 0, false);
        private C3PlayerGhost[] ghosts = Array.Empty<C3PlayerGhost>();
        private C3PlayerFormation? formation;
        // The authority's report budget may drop a change: local state goes
        // again each RefreshSeconds while it shows something and for
        // ClearedSeconds after it last changed, so a lost clear recovers.
        private const double RefreshSeconds = 1, ClearedSeconds = 3;
        private double refreshedAt = double.NegativeInfinity;
        private (double Mode, double Ghosts, double Formation) changedAt =
            (double.NegativeInfinity, double.NegativeInfinity, double.NegativeInfinity);
        internal C3ClientPlayerView(C3ClientSession client) => this.client = client;

        public bool Due => client.Players.IsJoined && client.State != WorldSessionState.Disposed &&
            Clock() - lastTime >= SampleInterval;

        // at: where the edge happened when not at the pointer (a drag's press).
        // A sample carries MaximumInputs; the rest wait for the next frame's.
        // A burst past several samples drops presses, never releases.
        public void Input(C3PlayerInputKind kind, int code = 0, int value = 0, float2? at = null, ulong requestId = 0)
        {
            if (!client.Players.IsJoined || inputs.Count >= 4 * C3PlayerViewSample.MaximumInputs &&
                kind is not (C3PlayerInputKind.Release or C3PlayerInputKind.DragEnd or C3PlayerInputKind.KeyUp)) return;
            float2 position = at ?? Pointer;
            inputs.Add(new C3PlayerInput
            {
                Kind = kind,
                Code = (ushort)math.clamp(code, 0, ushort.MaxValue),
                Modifiers = Modifiers,
                X = Pixel(position.x),
                Y = Pixel(position.y),
                Value = value,
                RequestId = requestId
            });
        }

        public void Sample(IReadOnlyList<WorldEntityId> selected, float3? terrainCursor)
        {
            if (inputs.Count == 0 && !Due) return;
            if (!client.Players.IsJoined || client.State == WorldSessionState.Disposed)
            {
                inputs.Clear();
                return;
            }
            lastTime = Clock();
            // A caller that passes the same list while its selection holds
            // is not sorted and compared again.
            if (!ReferenceEquals(selected, given))
            {
                given = selected;
                normalized = selected.Select(id => id.Value).OrderBy(id => id).Distinct().ToArray();
            }
            ulong[] next = normalized;
            float3? terrain = terrainCursor is { } point && math.all(math.isfinite(point)) &&
                !math.any(math.abs(point) > 1000000) ? point : null;
            var now = (X: Pixel(Pointer.x), Y: Pixel(Pointer.y), Terrain: terrain, Entity: CursorEntity);
            C3PlayerViewSample sample = C3PlayerViewSample.Empty;
            bool selectionChanged = !sampled || !ReferenceEquals(selection, next) && !selection.SequenceEqual(next);
            if (!sampled || !Viewport.Equals(viewport))
            {
                sample.Fields |= C3PlayerViewFields.Viewport;
                sample.ViewportWidth = (ushort)math.clamp(Viewport.x, 0, ushort.MaxValue);
                sample.ViewportHeight = (ushort)math.clamp(Viewport.y, 0, ushort.MaxValue);
            }
            // A pixel of jitter is no motion, except under an input edge.
            int band = inputs.Count > 0 ? 0 : 1;
            if (!sampled || Math.Abs(now.X - pointer.X) > band || Math.Abs(now.Y - pointer.Y) > band ||
                now.Entity != pointer.Entity ||
                now.Terrain.HasValue != pointer.Terrain.HasValue ||
                now.Terrain.HasValue && math.distance(now.Terrain.Value, pointer.Terrain!.Value) >= .0625f)
                sample.SetPointer(now.X, now.Y, now.Terrain, now.Entity);
            if (!sampled || (uiHover == null ? UiHover != null : !uiHover.Near(UiHover))) sample.SetHover(UiHover);
            var nowMode = (ArmedCommand, CursorKind, InMenu);
            double at = lastTime;
            bool refresh = at - refreshedAt >= RefreshSeconds;
            if (refresh) refreshedAt = at;
            bool Again(bool shown, double changed) => refresh && (shown || at - changed < ClearedSeconds);
            // Over the caps, the first ghosts go and the formation clears.
            int ghostCount = Math.Min(Ghosts.Count, C3PlayerViewSample.MaximumGhosts);
            C3PlayerFormation? nowFormation = Formation is { } shownFormation &&
                (long)shownFormation.Columns * shownFormation.Rows <= C3PlayerViewSample.MaximumFormationCells
                    ? shownFormation : null;
            if (mode != nowMode) changedAt.Mode = at;
            if (ghostCount != ghosts.Length || !Ghosts.Take(ghostCount).SequenceEqual(ghosts)) changedAt.Ghosts = at;
            if (nowFormation == null ? formation != null : !nowFormation.Same(formation)) changedAt.Formation = at;
            if (!market.Equals(Market)) marketChangedAt = at;
            if (!sampled || !market.Equals(Market) || Again(Market.Amount > 0, marketChangedAt)) sample.SetMarket(Market);
            // The first sample is no change to recover.
            if (sampled && selectionChanged) selectionChangedAt = at;
            if (next.Length <= C3PlayerViewSample.MaximumSelection && (selectionChanged || Again(false, selectionChangedAt)))
            { sample.Fields |= C3PlayerViewFields.Selection; sample.Selection = next; }
            if (!ReferenceEquals(controlGroups, ControlGroups)) groupsChangedAt = at;
            if (!FormationChoice.Equals(formationChoice)) choiceChangedAt = at;
            if ((!sampled || groupsChangedAt == at || Again(false, groupsChangedAt)) &&
                ControlGroups.Count <= C3PlayerViewSample.ControlGroupCount * C3PlayerViewSample.MaximumSelection)
                sample.SetControlGroups(ControlGroups);
            if (!sampled || choiceChangedAt == at || Again(FormationChoice.Shape >= 0, choiceChangedAt)) sample.SetFormationChoice(FormationChoice);
            if (!ReferenceEquals(plans, Plans)) plansChangedAt = at;
            if ((!sampled || plansChangedAt == at || Again(false, plansChangedAt)) && Plans.Count <= C3PlayerViewSample.MaximumPlans)
                sample.SetPlans(Plans);
            if (!MinimapView.Equals(minimapView)) minimapChangedAt = at;
            if (MinimapView.Valid && (minimapChangedAt == at || Again(false, minimapChangedAt))) sample.SetMinimapView(MinimapView);
            if (!sampled || mode != nowMode || Again(ArmedCommand.Length > 0 || InMenu, changedAt.Mode))
            {
                byte[] armed = Encoding.UTF8.GetBytes(ArmedCommand);
                sample.Fields |= C3PlayerViewFields.Mode;
                sample.Armed = armed.Length <= C3PlayerViewSample.MaximumHoverBytes ? armed : Array.Empty<byte>();
                sample.Cursor = CursorKind;
                sample.InMenu = InMenu;
            }
            if (changedAt.Ghosts == at || Again(ghostCount > 0, changedAt.Ghosts))
            {
                sample.Fields |= C3PlayerViewFields.Ghosts;
                sample.Ghosts = Ghosts.Take(ghostCount).ToArray();
            }
            if (changedAt.Formation == at || Again(nowFormation != null, changedAt.Formation))
                sample.SetFormation(nowFormation);
            int sent = Math.Min(inputs.Count, C3PlayerViewSample.MaximumInputs);
            if (sent != 0)
            {
                sample.Fields |= C3PlayerViewFields.Inputs;
                sample.Inputs = inputs.GetRange(0, sent).ToArray();
            }
            if (sample.Fields == 0) return;
            if (DisplayedTick() is { } displayed)
            {
                sample.Fields |= C3PlayerViewFields.Displayed;
                sample.DisplayedTick = displayed;
            }
            C3WireWriter writer = new(64, Allocator.Temp);
            try
            {
                sample.Marshal(ref writer);
                C3NetworkOutbox.Enqueue(client.World.EntityManager, C3NetworkPacketKind.PlayerViewReport, C3NetworkTarget.Server, 0, ref writer);
            }
            finally { writer.Dispose(); }
            if (sample.Has(C3PlayerViewFields.Selection)) selection = next;
            if (sample.Has(C3PlayerViewFields.Viewport)) viewport = Viewport;
            if (sample.Has(C3PlayerViewFields.Pointer)) pointer = now;
            if (sample.Has(C3PlayerViewFields.Hover)) uiHover = UiHover;
            if (sample.Has(C3PlayerViewFields.Mode)) mode = nowMode;
            if (sample.Has(C3PlayerViewFields.Ghosts)) ghosts = sample.Ghosts;
            if (sample.Has(C3PlayerViewFields.Formation)) formation = nowFormation;
            if (sample.Has(C3PlayerViewFields.Market)) market = Market;
            if (sample.Has(C3PlayerViewFields.ControlGroups)) controlGroups = ControlGroups;
            if (sample.Has(C3PlayerViewFields.FormationChoice)) formationChoice = FormationChoice;
            if (sample.Has(C3PlayerViewFields.Plans)) plans = Plans;
            if (sample.Has(C3PlayerViewFields.MinimapView)) minimapView = MinimapView;
            sampled = true;
            inputs.RemoveRange(0, sent);
        }

        private ulong? DisplayedTick()
        {
            EntityManager entities = client.World.EntityManager;
            if (!hasClock) clock = entities.CreateEntityQuery(ComponentType.ReadOnly<C3ReplicaClock>());
            hasClock = true;
            return clock.TryGetSingleton(out C3ReplicaClock replica) && replica.IsSynchronized != 0
                ? (ulong)math.max(0, math.floor(replica.PresentedTick)) : null;
        }

        private static ushort Pixel(float value) =>
            (ushort)math.clamp(math.round(math.isfinite(value) ? value : 0), 0, ushort.MaxValue);
    }
}
