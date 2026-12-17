// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Globalization;
using System.Linq;
using C3Gameplay;
using C3Lua;
using C3World;
using Unity.Mathematics;
using Mission = C3World.C3MissionRuntimeSystem;

namespace C3Scripting
{
    // What a mission's progression reaches beside @engine/server: the
    // match's units by explicit IDs, areas and slots, the mission's
    // presentation to its players, and the checkpoints. It knows nothing of
    // how a mission's triggers read; its Luau runtime does.
    [C3ScriptGlobal("mission", Enums = new[] { typeof(C3ObjectUsage), typeof(C3ResourceKind), typeof(C3MissionConditionKind), typeof(C3MissionActionKind), typeof(C3MissionComparison) })]
    internal sealed partial class C3MissionScriptApi
    {
        private readonly C3ServerScripts scripts;

        public C3MissionScriptApi(C3ServerScripts scripts) => this.scripts = scripts;

        private Mission Runtime => scripts.MissionEffects ?? throw new C3LuaException("The match runs no mission.");

        [C3ScriptFunction("definition")]
        private C3MissionDefinitionData Definition() => scripts.MissionDefinition();

        [C3ScriptFunction("count")]
        private int Count(C3MissionCountData request) => Runtime.Count(
            request.Units == null ? null : Ids(request.Units), Area(request.Area), request.Slots, request.Buildings, request.Acting);

        [C3ScriptFunction("find")]
        private string[] Find(C3MissionFindData request) => Names(Runtime.Find(
            request.Candidates == null ? null : Ids(request.Candidates), Area(request.Area),
            request.Slot, request.Sid, request.Usage, request.Idle));

        [C3ScriptFunction("bounds")]
        private C3MissionAreaData? Bounds(C3MissionBoundsData request) =>
            Runtime.Bounds(Ids(request.Units), request.Average, request.Radius) is { } area
                ? new C3MissionAreaData { X = area.Center.x, Y = area.Center.y, Width = area.Size.x, Height = area.Size.y }
                : null;

        // Each unit's owner, 0 for one no longer living.
        [C3ScriptFunction("owners")]
        private uint[] Owners(C3MissionUnitsData request) => Runtime.Owners(Ids(request.Units));

        [C3ScriptFunction("seats")]
        private C3MissionSeatData[] Seats() => Runtime.Seats()
            .Select(seat => new C3MissionSeatData { Slot = (int)seat.Slot.Value, Human = seat.Human }).ToArray();

        [C3ScriptFunction("spawn")]
        private string[] Spawn(C3MissionSpawnData request) => Names(Runtime.Spawn(
            Slot(request.Slot), request.Definition, new float2(request.X, request.Y), request.Count, request.Facing));

        // Takes the living units out of the match at once, with no death.
        [C3ScriptFunction("destroy")]
        private string[] Destroy(C3MissionUnitsData request) => Names(Runtime.Destroy(Ids(request.Units)));

        [C3ScriptFunction("transfer")]
        private void Transfer(C3MissionUnitsData request, int slot) => Runtime.Transfer(Ids(request.Units), Slot(slot));

        // Moves the living units by the offset at once.
        [C3ScriptFunction("shift")]
        private void Shift(C3MissionUnitsData request, float x, float y) => Runtime.Shift(Ids(request.Units), new float2(x, y));

        [C3ScriptFunction("playable")]
        private void Playable(C3MissionUnitsData request, bool playable) => Runtime.SetPlayable(Ids(request.Units), playable);

        [C3ScriptFunction("visible")]
        private void Visible(C3MissionUnitsData request, bool visible) => Runtime.SetVisible(Ids(request.Units), visible);

        [C3ScriptFunction("set_resource")]
        private void SetResource(int slot, C3ResourceKind kind, int amount) => Runtime.SetResource(Slot(slot), kind, amount);

        // Whether the slot may produce the definition ("country/object").
        [C3ScriptFunction("allow")]
        private void Allow(int slot, string definition, bool allowed) => Runtime.Allow(Slot(slot), definition, allowed);

        // Whether the slot may research the upgrade ("country/upgrade").
        [C3ScriptFunction("allow_research")]
        private void AllowResearch(int slot, string research, bool allowed) => Runtime.AllowResearch(Slot(slot), research, allowed);

        [C3ScriptFunction("complete_research")]
        private void CompleteResearch(int slot, string research) => Runtime.CompleteResearch(Slot(slot), research);

        // The gatherers among the units work the resource around the point.
        [C3ScriptFunction("gather")]
        private void Gather(C3MissionUnitsData request, C3ResourceKind resource, float x, float y) =>
            Runtime.Gather(Ids(request.Units), resource, new float2(x, y));

        // Whether the catalogs define the "country/object" or "country/research".
        [C3ScriptFunction("defines")]
        private bool Defines(string name) => Runtime.Defines(name);

        // The first living mine or ferry within the area, which units may enter.
        [C3ScriptFunction("shelter")]
        private string? Shelter(C3MissionAreaData area) =>
            Runtime.Shelter(Area(area)!.Value) is { } id ? id.Value.ToString(CultureInfo.InvariantCulture) : null;

        // Each officer among the units forms a squad of the formation, with
        // the troop of the country (empty for the officer's) when given.
        [C3ScriptFunction("squad")]
        private void Squad(C3MissionUnitsData request, string formation, string country, string troop) =>
            Runtime.Squad(Ids(request.Units), formation, country, troop);

        // A mission bot of the difficulty plays each AI country the roster
        // seats whose slot is among slots; the others stay idle.
        [C3ScriptFunction("ai_seats")]
        private void AiSeats(C3MissionSeatsData request) => Runtime.SetAiSeats(request.Slots, request.Difficulty);

        // A bot of the difficulty plays the slot; nil leaves it idle.
        [C3ScriptFunction("ai")]
        private void Ai(int slot, int? difficulty) => Runtime.SetAi(Slot(slot), difficulty);

        [C3ScriptFunction("outcome")]
        private void Outcome(int slot, bool victory)
        {
            scripts.MissionTrusted("mission.outcome");
            Runtime.DeclareOutcome(Slot(slot), victory);
        }

        // A tag toward the achievements of the mission's players, as the
        // map's trigger names it.
        [C3ScriptFunction("achievement")]
        private void Achievement(string tag) => Runtime.ReportAchievement(tag);

        [C3ScriptFunction("camera")]
        private void Camera(int slot, float x, float y, float seconds) => Runtime.MoveCamera(slot, new float2(x, y), seconds);

        [C3ScriptFunction("select")]
        private void Select(int slot, C3MissionUnitsData request, bool clear) => Runtime.Select(slot, Ids(request.Units), clear);

        [C3ScriptFunction("reveal")]
        private void Reveal(int slot, float x, float y, float radius) => Runtime.Reveal(Slot(slot), new float2(x, y), radius);

        [C3ScriptFunction("reset_reveals")]
        private void ResetReveals() => Runtime.ResetReveals();

        [C3ScriptFunction("dialog")]
        private void Dialog(C3MissionDialogData request) => Runtime.ShowDialog(request.Slot, request.Peer, request.Text == null
            ? C3MissionDialogMessage.Closed()
            : new C3MissionDialogMessage(true, request.Query, request.Text.Table, request.Text.Key, request.Portrait, request.Paused,
                request.Answers.Select(answer => new C3MissionDialogAnswer(answer.Result, answer.Text.Table, answer.Text.Key, answer.Enabled))
                    .ToArray(), Runtime.Tick));

        [C3ScriptFunction("pause")]
        private void Pause(bool held) => Runtime.SetDialogPause(held);

        [C3ScriptFunction("publish")]
        private void Publish(C3MissionPresentationData view) => Runtime.Publish(view.Slot, view.Table, view.Name, view.Difficulty,
            view.Objectives.Select(item => new C3MissionObjectiveView(item.Index, item.Text.Table, item.Text.Key, item.Done, item.Time)).ToArray(),
            view.Markers.Select(item => new Mission.Marker(item.Index, item.Kind, item.Prop, new float2(item.X, item.Y),
                item.Entities == null ? null : Ids(item.Entities))).ToArray(),
            view.Reveals.Select(item => new C3MissionRevealView(new float2(item.X, item.Y), item.Radius)).ToArray(),
            Ids(view.Unplayable));

        // A checkpoint save once the running trigger's actions are done.
        [C3ScriptFunction("save")]
        private void Save()
        {
            scripts.MissionTrusted("mission.save");
            Runtime.RequestCheckpointSave();
        }

        // The last checkpoint reloads.
        [C3ScriptFunction("reload")]
        private void Reload()
        {
            scripts.MissionTrusted("mission.reload");
            Runtime.RequestCheckpointLoad();
        }

        private static PlayerSlotId Slot(int slot) =>
            slot is >= 1 and <= 64 ? new PlayerSlotId((uint)slot) : throw new C3LuaException($"No slot {slot}.");

        private static Mission.Area? Area(C3MissionAreaData? area) => area == null
            ? null
            : new Mission.Area(new float2(area.X, area.Y), new float2(area.Width, area.Height));

        private static WorldEntityId[] Ids(string[] values) => Array.ConvertAll(values, value =>
            ulong.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out ulong id)
                ? new WorldEntityId(id) : throw new C3LuaException("Invalid mission entity ID."));

        private static string[] Names(WorldEntityId[] ids) => Array.ConvertAll(ids,
            id => id.Value.ToString(CultureInfo.InvariantCulture));
    }
}
