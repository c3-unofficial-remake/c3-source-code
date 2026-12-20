// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;
using UnityEngine;

namespace C3UI.Screens.UnitControl
{
    public enum UnitControlTypeFilter { Keep, Exclude }

    public enum UnitControlCommandKind
    {
        None, SelectionType, SelectFormation, CentreSelection, SelectIdlePeasants, SelectIdleMines,
        SelectControlGroup, SelectControlGroupType,
        AttackMove, Guard, GroundAttack, Patrol, SetRally,
        CancelGuard, HoldPosition, ReleasePosition, EnableAttack, DisableAttack,
        FormationShape, FormationSize, FillSquad, DisbandSquad, CreateSquad, SetFormation,
        Market, MarketAccept, Research, Produce, OpenGate, CloseGate,
        UnloadMine, ReleaseMineWorkers, UnloadFerry, UnloadPassengers, Build
    }

    public readonly struct UnitControlCommand
    {
        private readonly string? value;

        public UnitControlCommand(UnitControlCommandKind kind, string value = "")
        {
            Kind = kind;
            this.value = value;
        }

        public UnitControlCommandKind Kind { get; }
        public string Value => value ?? string.Empty;
    }

    public readonly struct UnitControlCommandInput
    {
        public UnitControlCommandInput(int mouseButton, EventModifiers modifiers, int clickCount = 1)
        {
            MouseButton = mouseButton;
            Modifiers = modifiers;
            ClickCount = clickCount;
        }

        public int MouseButton { get; }
        public EventModifiers Modifiers { get; }
        public int ClickCount { get; }
        public bool IsPrimary => MouseButton == 0;
        public bool IsSecondary => MouseButton == 1;
    }

    public interface UnitControlActions
    {
        bool CanUseFreeCamera { get; }
        bool FreeCameraEnabled { get; }
        void SetFreeCamera(bool enabled);

        void OpenGameMenu();

        // Pauses or resumes as the Pause key does; the server decides.
        void SetPaused(bool paused);

        // A server command (C3ServerCommands); its replies come back as
        // chat notices.
        void SendServerCommand(string name, IReadOnlyList<string> arguments);

        // A line of Luau or a script in the match's client runtime (/exec),
        // in a development build or a match with cheats; its answer or
        // failure comes back, maybe once it waited.
        bool CanExecute { get; }
        void Execute(string line, System.Action<string> answer, System.Action<string> fail);

        // Ends the scenario playing (/stop), back where it was started from.
        void StopScenario();

        // The cheats window, in a match with cheats.
        bool CanOpenCheats { get; }
        void OpenCheats();

        // Escape under every open layer (C3Layers): cancels an order mode or
        // placement, or else clears the selection. True when it cancelled.
        bool CancelOnEscape();

        void SelectCommand(string commandId, UnitControlCommand command, UnitControlCommandInput input);

        // The local player's plan queue; none for a viewer who commands no side.
        C3PlanQueue? Plans { get; }

        // Makes one of a plan item now, as its unit control cell would; does
        // nothing where that cell could not be used.
        void MakePlanned(UnitControlCommand command);

        void FilterSelectionTypes(IReadOnlyCollection<string> types, UnitControlTypeFilter filter);

        bool CanChatToAllies { get; }
        // Tab's team channel: a human teammate would read it.
        bool CanChatToTeam { get; }

        void SubmitChatMessage(string message, bool alliesOnly);

        // The match speed (C3MatchSpeeds), its presets, and asking the
        // server for another, as the speed keys do.
        float MatchSpeed { get; }
        C3World.C3MatchPresets MatchPresets { get; }
        void RequestMatchSpeed(float speed);

        void MoveCameraToMinimap(Vector2 normalizedPosition, bool smooth);

        // A feed line's place: where its object stands now if the viewer
        // still sees it, else where the fact happened.
        void MoveCameraToPlace(ulong entityId, Vector3 position);

        // A right click on the minimap, as on the ground at that point;
        // append is Shift.
        void OrderToMinimap(Vector2 normalizedPosition, bool append);

        // The ping key (interface:ping) is held where this player may ping:
        // a left click pings instead of acting.
        bool PingHeld { get; }

        // A ping of the minimap's point, 0..1 from its bottom left.
        void PingMinimap(Vector2 normalizedPosition);

        // A ping of a unit control cell's action.
        void PingCommand(UnitControlCommandState command);
        // Pings a fact a part of the HUD shows (C3PingTopics), as the HUD
        // shows it; aboutSelection: it is the selected object's, such as a
        // stat.
        void PingInfo(string topic, string label, uint[] values, bool aboutSelection);

        // Pings the object the unit control shows, own, an ally's or an
        // enemy's in sight.
        void PingSelection();

        // Pings a plan of the plan queue: what the player means to make and,
        // unless 0, how many.
        void PingPlan(UnitControlCommand command, string title, uint count);

        // A chunk of a line drawn on the minimap, its points 0..1 from its
        // bottom left (C3MinimapSketch).
        void DrawMinimap(uint strokeId, uint sequence, uint offset, IReadOnlyList<Vector2> normalizedPoints);

        // Ctrl is held where this player may ping: a left drag on the
        // minimap draws a line.
        bool DrawHeld { get; }

        // The line this player draws, whole as it grows, its points 0..1
        // from the minimap's bottom left: shown at once, one line from its
        // first point to the end of its life.
        void ShowOwnDrawing(uint strokeId, IReadOnlyList<Vector2> normalizedPoints);

        // An object this player commands, alive and finished, that makes the
        // item of a build, produce or research command.
        bool TryOwnMaker(UnitControlCommand command, out ulong maker, out Vector3 position);

        // Selects the object of this id alone if this player commands it and
        // it lives; whether it did.
        bool SelectOwn(ulong entityId);
    }
}
