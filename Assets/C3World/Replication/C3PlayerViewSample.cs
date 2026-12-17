// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Unity.Collections;
using Unity.Mathematics;

namespace C3World
{
    [Flags]
    internal enum C3PlayerViewFields : uint
    {
        Camera = 1, Selection = 2, Pointer = 4, Hover = 8, Inputs = 16, Command = 32, Viewport = 64, Displayed = 128,
        Mode = 256, Ghosts = 512, Formation = 1024, Notice = 2048, Market = 4096, ControlGroups = 8192,
        FormationChoice = 16384, MinimapView = 32768, Plans = 65536
    }

    [Flags]
    internal enum C3PlayerPointerParts : byte { None = 0, Terrain = 1, Entity = 2 }

    internal enum C3PlayerHoverKind : byte { None, Command, Minimap, Element }

    // One player-view report or record; generated codec (C3WireTypes). A
    // client report leaves Player and Tick 0, the authority stamps them and
    // alone adds the camera and commands. The pointer is in screen pixels of
    // the viewport (origin bottom left).
    internal partial struct C3PlayerViewSample
    {
        public const string StorageId = "player-view-sample";
        public const int MaximumSelection = 50000;
        public const int MaximumInputs = 32;
        // The highest input kind there is: a kind added to the enum is valid
        // without touching the check.
        private static readonly C3PlayerInputKind LastInputKind =
            ((C3PlayerInputKind[])Enum.GetValues(typeof(C3PlayerInputKind))).Max();
        public const int MaximumHoverBytes = 128;
        public const int MaximumGhosts = 1024;
        public const int MaximumFormationCells = 4096;
        public const int ControlGroupCount = 10;
        public const int MaximumPlans = 256;
        // More than any match makes of one thing.
        public const int MaximumPlanCount = 100000;

        [C3Wire(C3WireEncoding.Var)] public uint Player;
        public ulong Tick;
        public C3PlayerViewFields Fields;
        [C3WireGroup(nameof(Fields), (ulong)C3PlayerViewFields.Displayed)]
        public ulong DisplayedTick;
        [C3WireGroup(nameof(Fields), (ulong)C3PlayerViewFields.Camera)]
        public C3PlayerCamera Camera;
        [C3WireGroup(nameof(Fields), (ulong)C3PlayerViewFields.Selection), C3WireRows(MaximumSelection),
         C3WireDelta(C3WireDeltaAttribute.Previous)]
        public ulong[] Selection;
        [C3WireGroup(nameof(Fields), (ulong)C3PlayerViewFields.Viewport)]
        public ushort ViewportWidth;
        [C3WireGroup(nameof(Fields), (ulong)C3PlayerViewFields.Viewport)]
        public ushort ViewportHeight;
        [C3WireGroup(nameof(Fields), (ulong)C3PlayerViewFields.Pointer)]
        public ushort PointerX;
        [C3WireGroup(nameof(Fields), (ulong)C3PlayerViewFields.Pointer)]
        public ushort PointerY;
        [C3WireGroup(nameof(Fields), (ulong)C3PlayerViewFields.Pointer)]
        public C3PlayerPointerParts PointerParts;
        [C3WireGroup(nameof(Fields), (ulong)C3PlayerViewFields.Pointer),
         C3WireGroup(nameof(PointerParts), (ulong)C3PlayerPointerParts.Terrain),
         C3WireQuantized(C3WireQuantization.Position)]
        public float3 Terrain;
        [C3WireGroup(nameof(Fields), (ulong)C3PlayerViewFields.Pointer),
         C3WireGroup(nameof(PointerParts), (ulong)C3PlayerPointerParts.Entity)]
        public WorldEntityId Entity;
        [C3WireGroup(nameof(Fields), (ulong)C3PlayerViewFields.Hover)]
        public C3PlayerHoverKind HoverKind;
        // UTF-8: a command identity, or the name of the HUD or dialog element.
        [C3WireGroup(nameof(Fields), (ulong)C3PlayerViewFields.Hover), C3WireRows(MaximumHoverBytes)]
        public byte[] HoverId;
        // Within the surface, in 1/65535: a command's from its top left, the
        // minimap's map UV from its bottom left, an element's from its top left.
        [C3WireGroup(nameof(Fields), (ulong)C3PlayerViewFields.Hover), C3Wire(C3WireEncoding.Fixed)]
        public ushort HoverX;
        [C3WireGroup(nameof(Fields), (ulong)C3PlayerViewFields.Hover), C3Wire(C3WireEncoding.Fixed)]
        public ushort HoverY;
        [C3WireGroup(nameof(Fields), (ulong)C3PlayerViewFields.Inputs), C3WireRows(MaximumInputs)]
        public C3PlayerInput[] Inputs;
        [C3WireGroup(nameof(Fields), (ulong)C3PlayerViewFields.Command)]
        public C3PlayerCommandKind CommandKind;
        [C3WireGroup(nameof(Fields), (ulong)C3PlayerViewFields.Command), C3WireRows(C3NetworkBatch.MessagePacketBytes)]
        public byte[] Command;
        // UTF-8: the armed command's identity, empty when none is.
        [C3WireGroup(nameof(Fields), (ulong)C3PlayerViewFields.Mode), C3WireRows(MaximumHoverBytes)]
        public byte[] Armed;
        // The game cursor's kind plus one; 0 is the system cursor.
        [C3WireGroup(nameof(Fields), (ulong)C3PlayerViewFields.Mode)]
        public byte Cursor;
        // A menu, statistics or settings window is open over the match.
        [C3WireGroup(nameof(Fields), (ulong)C3PlayerViewFields.Mode)]
        public bool InMenu;
        [C3WireGroup(nameof(Fields), (ulong)C3PlayerViewFields.Ghosts), C3WireRows(MaximumGhosts)]
        public C3PlayerGhost[] Ghosts;
        // Columns 0: no formation preview.
        [C3WireGroup(nameof(Fields), (ulong)C3PlayerViewFields.Formation)]
        public float3 FormationCenter;
        [C3WireGroup(nameof(Fields), (ulong)C3PlayerViewFields.Formation)]
        public float2 FormationDirection;
        [C3WireGroup(nameof(Fields), (ulong)C3PlayerViewFields.Formation), C3Wire(C3WireEncoding.Var)]
        public ushort FormationColumns;
        [C3WireGroup(nameof(Fields), (ulong)C3PlayerViewFields.Formation), C3Wire(C3WireEncoding.Var)]
        public ushort FormationRows;
        [C3WireGroup(nameof(Fields), (ulong)C3PlayerViewFields.Formation)]
        public float2 FormationCell;
        [C3WireGroup(nameof(Fields), (ulong)C3PlayerViewFields.Formation), C3WireRows(MaximumFormationCells)]
        public ushort[] FormationOccupied;
        // Authority only, like Command.
        [C3WireGroup(nameof(Fields), (ulong)C3PlayerViewFields.Notice)]
        public C3PlayerNoticeKind NoticeKind;
        [C3WireGroup(nameof(Fields), (ulong)C3PlayerViewFields.Notice), C3WireRows(C3NetworkBatch.MessagePacketBytes)]
        public byte[] Notice;
        [C3WireGroup(nameof(Fields), (ulong)C3PlayerViewFields.Market)]
        public C3ResourceKind MarketSell;
        [C3WireGroup(nameof(Fields), (ulong)C3PlayerViewFields.Market)]
        public C3ResourceKind MarketBuy;
        [C3WireGroup(nameof(Fields), (ulong)C3PlayerViewFields.Market), C3Wire(C3WireEncoding.Var)]
        public int MarketAmount;
        [C3WireGroup(nameof(Fields), (ulong)C3PlayerViewFields.Market), C3Wire(C3WireEncoding.Var)]
        public int MarketQuote;
        // One row per member: its group's number and its id, sorted.
        [C3WireGroup(nameof(Fields), (ulong)C3PlayerViewFields.ControlGroups),
         C3WireRows(ControlGroupCount * MaximumSelection)]
        public byte[] GroupNumbers;
        [C3WireGroup(nameof(Fields), (ulong)C3PlayerViewFields.ControlGroups),
         C3WireRows(ControlGroupCount * MaximumSelection)]
        public ulong[] GroupMembers;
        // The chosen shape plus one (0: none) and how far its size is decreased.
        [C3WireGroup(nameof(Fields), (ulong)C3PlayerViewFields.FormationChoice)]
        public byte FormationShape;
        [C3WireGroup(nameof(Fields), (ulong)C3PlayerViewFields.FormationChoice)]
        public byte FormationDecrease;
        // C3PlayerMinimapView.
        [C3WireGroup(nameof(Fields), (ulong)C3PlayerViewFields.MinimapView), C3Wire(C3WireEncoding.Fixed)]
        public ushort MinimapX;
        [C3WireGroup(nameof(Fields), (ulong)C3PlayerViewFields.MinimapView), C3Wire(C3WireEncoding.Fixed)]
        public ushort MinimapY;
        [C3WireGroup(nameof(Fields), (ulong)C3PlayerViewFields.MinimapView), C3Wire(C3WireEncoding.Fixed)]
        public ushort MinimapSize;
        // The plan queue in its order.
        [C3WireGroup(nameof(Fields), (ulong)C3PlayerViewFields.Plans), C3WireRows(MaximumPlans)]
        public C3PlayerPlanItem[] Plans;

        public readonly C3PlayerMarketView Market => new(MarketSell, MarketBuy, MarketAmount, MarketQuote);

        public void SetMarket(C3PlayerMarketView market)
        {
            Fields |= C3PlayerViewFields.Market;
            MarketSell = market.Sell;
            MarketBuy = market.Buy;
            MarketAmount = market.Amount;
            MarketQuote = market.Quote;
        }

        public static C3PlayerViewSample Empty => new()
        {
            Selection = Array.Empty<ulong>(),
            HoverId = Array.Empty<byte>(),
            Inputs = Array.Empty<C3PlayerInput>(),
            Command = Array.Empty<byte>(),
            Armed = Array.Empty<byte>(),
            Ghosts = Array.Empty<C3PlayerGhost>(),
            FormationOccupied = Array.Empty<ushort>(),
            Notice = Array.Empty<byte>(),
            GroupNumbers = Array.Empty<byte>(),
            GroupMembers = Array.Empty<ulong>(),
            Plans = Array.Empty<C3PlayerPlanItem>()
        };

        public void SetPlans(IReadOnlyList<C3PlayerPlanItem> plans)
        {
            Fields |= C3PlayerViewFields.Plans;
            Plans = plans.ToArray();
        }

        public void SetControlGroups(IReadOnlyList<(int Group, WorldEntityId Id)> members)
        {
            Fields |= C3PlayerViewFields.ControlGroups;
            GroupNumbers = members.Select(member => (byte)member.Group).ToArray();
            GroupMembers = members.Select(member => member.Id.Value).ToArray();
        }

        public readonly C3PlayerMinimapView MinimapView => new(MinimapX, MinimapY, MinimapSize);

        public void SetMinimapView(C3PlayerMinimapView view)
        {
            Fields |= C3PlayerViewFields.MinimapView;
            (MinimapX, MinimapY, MinimapSize) = (view.X, view.Y, view.Size);
        }

        public void SetFormationChoice(C3PlayerFormationChoice choice)
        {
            Fields |= C3PlayerViewFields.FormationChoice;
            FormationShape = (byte)(choice.Shape + 1);
            FormationDecrease = (byte)choice.Decrease;
        }

        // The packets the authority sends one player alone that are notices.
        internal static C3PlayerNoticeKind? NoticeOf(C3NetworkPacketKind kind) => kind switch
        {
            C3NetworkPacketKind.Notification => C3PlayerNoticeKind.Notification,
            C3NetworkPacketKind.CommandRejected => C3PlayerNoticeKind.CommandRejected,
            C3NetworkPacketKind.EconomyCommandResult => C3PlayerNoticeKind.EconomyResult,
            _ => null
        };

        public void SetFormation(C3PlayerFormation? formation)
        {
            Fields |= C3PlayerViewFields.Formation;
            FormationCenter = formation?.Center ?? default;
            FormationDirection = formation?.Direction ?? default;
            FormationColumns = (ushort)(formation?.Columns ?? 0);
            FormationRows = (ushort)(formation?.Rows ?? 0);
            FormationCell = formation?.Cell ?? default;
            FormationOccupied = formation?.Occupied.Select(cell => (ushort)cell).ToArray() ?? Array.Empty<ushort>();
        }

        public readonly C3PlayerFormation? Formation => FormationColumns == 0 ? null : new C3PlayerFormation(
            FormationCenter, FormationDirection, FormationColumns, FormationRows, FormationCell,
            Array.AsReadOnly(FormationOccupied.Select(cell => (int)cell).ToArray()));

        public readonly bool Has(C3PlayerViewFields fields) => (Fields & fields) != 0;

        public readonly float3? TerrainPoint => (PointerParts & C3PlayerPointerParts.Terrain) != 0 ? Terrain : null;

        public readonly WorldEntityId? PointerEntity =>
            (PointerParts & C3PlayerPointerParts.Entity) != 0 ? Entity : null;

        public readonly C3PlayerUiHover? UiHover
        {
            get
            {
                float2 position = new float2(HoverX, HoverY) / 65535f;
                return HoverKind switch
                {
                    C3PlayerHoverKind.Command => new C3PlayerUiHover.Command(Encoding.UTF8.GetString(HoverId), position),
                    C3PlayerHoverKind.Minimap => new C3PlayerUiHover.Minimap(position),
                    C3PlayerHoverKind.Element => new C3PlayerUiHover.Element(Encoding.UTF8.GetString(HoverId), position),
                    _ => null
                };
            }
        }

        public void SetHover(C3PlayerUiHover? hover)
        {
            Fields |= C3PlayerViewFields.Hover;
            HoverKind = hover switch
            {
                C3PlayerUiHover.Command => C3PlayerHoverKind.Command,
                C3PlayerUiHover.Minimap => C3PlayerHoverKind.Minimap,
                C3PlayerUiHover.Element => C3PlayerHoverKind.Element,
                _ => C3PlayerHoverKind.None
            };
            HoverId = hover switch
            {
                C3PlayerUiHover.Command command => Encoding.UTF8.GetBytes(command.CommandId),
                C3PlayerUiHover.Element element => Encoding.UTF8.GetBytes(element.Name),
                _ => Array.Empty<byte>()
            };
            float2 position = hover == null ? float2.zero : math.round(math.saturate(hover.Position) * 65535);
            HoverX = (ushort)position.x;
            HoverY = (ushort)position.y;
        }

        public void SetPointer(ushort x, ushort y, float3? terrain, WorldEntityId? entity)
        {
            Fields |= C3PlayerViewFields.Pointer;
            PointerX = x;
            PointerY = y;
            PointerParts = (terrain.HasValue ? C3PlayerPointerParts.Terrain : 0) |
                (entity.HasValue ? C3PlayerPointerParts.Entity : 0);
            Terrain = terrain.GetValueOrDefault();
            Entity = entity.GetValueOrDefault();
        }

        partial void Unmarshalled()
        {
            bool invalid = Fields == 0 || Player >= C3RosterCodec.MaximumPlayers ||
                Has(C3PlayerViewFields.Camera) && !Camera.Valid ||
                Has(C3PlayerViewFields.Pointer) && (PointerParts & ~(C3PlayerPointerParts.Terrain | C3PlayerPointerParts.Entity)) != 0 ||
                PointerEntity is { } entity && (entity.Value == 0 || entity.Value > WorldEntityId.MaximumValue) ||
                TerrainPoint is { } terrain && math.any(math.abs(terrain) > 1000000) ||
                HoverKind > C3PlayerHoverKind.Element ||
                (HoverKind is C3PlayerHoverKind.Command or C3PlayerHoverKind.Element) != (HoverId.Length > 0);
            ulong previous = 0;
            foreach (ulong id in Selection)
            {
                invalid |= id <= previous || id > WorldEntityId.MaximumValue;
                previous = id;
            }

            foreach (C3PlayerInput input in Inputs)
                invalid |= input.Kind > LastInputKind ||
                    (input.Modifiers & ~(C3PlayerModifiers.Shift | C3PlayerModifiers.Control | C3PlayerModifiers.Alt)) != 0;
            foreach (C3PlayerGhost ghost in Ghosts)
                invalid |= (ghost.Flags & ~(C3PlayerGhostFlags.Valid | C3PlayerGhostFlags.Preview | C3PlayerGhostFlags.Unit |
                    C3PlayerGhostFlags.OwnPose)) != 0 || !math.all(math.isfinite(ghost.Position)) ||
                    math.any(math.abs(ghost.Position) > 1000000) || !math.isfinite(ghost.Facing);
            long cells = (long)FormationColumns * FormationRows;
            invalid |= Has(C3PlayerViewFields.Formation) && (cells > MaximumFormationCells ||!math.all(math.isfinite(FormationCenter)) ||
                !math.all(math.isfinite(FormationDirection)) || !math.all(math.isfinite(FormationCell)) ||
                FormationOccupied.Any(cell => cell >= cells));
            invalid |= Has(C3PlayerViewFields.Notice) && (NoticeKind is < C3PlayerNoticeKind.Notification or > C3PlayerNoticeKind.EconomyResult || Notice.Length == 0);
            invalid |= Has(C3PlayerViewFields.Market) &&
                (MarketSell > C3ResourceKind.Coal || MarketBuy > C3ResourceKind.Coal || MarketAmount < 0 || MarketQuote < 0);
            invalid |= Has(C3PlayerViewFields.MinimapView) && !MinimapView.Valid;
            foreach (C3PlayerPlanItem plan in Plans)
                invalid |= plan.Kind > C3PlayerPlanKind.Research || plan.Count < 0 || plan.Count > MaximumPlanCount ||
                    plan.Kind != C3PlayerPlanKind.Research && plan.Definition == 0;
            invalid |= GroupNumbers.Length != GroupMembers.Length;
            for (int index = 0; index < GroupMembers.Length && !invalid; index++)
                invalid |= GroupNumbers[index] >= ControlGroupCount || GroupMembers[index] == 0 ||
                    GroupMembers[index] > WorldEntityId.MaximumValue || index > 0 &&
                    (GroupNumbers[index], GroupMembers[index]).CompareTo((GroupNumbers[index - 1], GroupMembers[index - 1])) <= 0;
            if (invalid) throw new C3WireFormatException("The player-view sample is invalid.");
            // Checks the order's kind and request.
            if (Has(C3PlayerViewFields.Command)) _ = new C3RecordedPlayerCommand(CommandKind, Command);
            if (HoverId.Length > 0)
            {
                try { new UTF8Encoding(false, true).GetString(HoverId); }
                catch (ArgumentException) { throw new C3WireFormatException("The hovered surface name is invalid."); }
            }
            if (Armed.Length > 0)
            {
                try { new UTF8Encoding(false, true).GetString(Armed); }
                catch (ArgumentException) { throw new C3WireFormatException("The armed command is invalid."); }
            }
        }
    }

    // Read-only inspection at the playback tick. Selection is a sampled set;
    // inputs and commands retain their authority receipt tick, including
    // across seeking.
    public sealed class C3RecordedPlayerView
    {
        // Recent orders kept for inspection.
        public const int MaximumCommands = 32;
        public C3PlayerCamera? Camera { get; private set; }
        public ulong CameraTick { get; private set; }
        public IReadOnlyList<WorldEntityId> Selection { get; private set; } = Array.Empty<WorldEntityId>();
        public ulong? SelectionTick { get; private set; }
        // Viewport pixels the pointer is in.
        public int2? Viewport { get; private set; }
        public int2? Pointer { get; private set; }
        public float3? Cursor { get; private set; }
        public WorldEntityId? CursorEntity { get; private set; }
        public ulong? CursorTick { get; private set; }
        public C3PlayerUiHover? UiHover { get; private set; }
        public ulong? UiHoverTick { get; private set; }
        // The tick the player's client was presenting at its latest report.
        public ulong? DisplayedTick { get; private set; }
        private readonly List<(ulong Tick, C3RecordedPlayerCommand Command)> commands = new();
        public IReadOnlyList<(ulong Tick, C3RecordedPlayerCommand Command)> Commands { get; }
        private readonly List<(ulong Tick, C3RecordedPlayerInput Input)> inputs = new();
        public IReadOnlyList<(ulong Tick, C3RecordedPlayerInput Input)> Inputs { get; }
        // The armed command (empty when none), the game cursor's kind plus
        // one, and whether a menu was open.
        public string ArmedCommand { get; private set; } = string.Empty;
        public byte CursorKind { get; private set; }
        public bool InMenu { get; private set; }
        public ulong? ModeTick { get; private set; }
        public IReadOnlyList<C3PlayerGhost> Ghosts { get; private set; } = Array.Empty<C3PlayerGhost>();
        public ulong? GhostsTick { get; private set; }
        public C3PlayerFormation? Formation { get; private set; }
        public ulong? FormationTick { get; private set; }
        public C3PlayerMarketView? Market { get; private set; }
        public ulong? MarketTick { get; private set; }
        // Members of the player's numbered groups, by group then id.
        public IReadOnlyList<(int Group, WorldEntityId Id)> ControlGroups { get; private set; } =
            Array.Empty<(int, WorldEntityId)>();
        public ulong? ControlGroupsTick { get; private set; }
        public C3PlayerFormationChoice? FormationChoice { get; private set; }
        public ulong? FormationChoiceTick { get; private set; }
        public C3PlayerMinimapView? MinimapView { get; private set; }
        public ulong? MinimapViewTick { get; private set; }
        public IReadOnlyList<C3PlayerPlanItem> Plans { get; private set; } = Array.Empty<C3PlayerPlanItem>();
        public ulong? PlansTick { get; private set; }
        // Recent notices, like the commands.
        private readonly List<(ulong Tick, C3RecordedPlayerNotice Notice)> notices = new();
        public IReadOnlyList<(ulong Tick, C3RecordedPlayerNotice Notice)> Notices { get; }
        // Every command, notice and input this view took, kept or not.
        public int CommandsAdded { get; private set; }
        public int NoticesAdded { get; private set; }
        public int InputsAdded { get; private set; }
        private ulong viewportTick;
        private ulong displayedAt;

        public C3RecordedPlayerView()
        {
            Inputs = inputs.AsReadOnly();
            Commands = commands.AsReadOnly();
            Notices = notices.AsReadOnly();
        }

        internal void Apply(in C3PlayerViewSample sample)
        {
            ulong tick = sample.Tick;
            if (sample.Has(C3PlayerViewFields.Camera)) { Camera = sample.Camera; CameraTick = tick; }
            if (sample.Has(C3PlayerViewFields.Selection))
            {
                WorldEntityId[] selection = new WorldEntityId[sample.Selection.Length];
                for (int index = 0; index < selection.Length; index++) selection[index] = new WorldEntityId(sample.Selection[index]);
                Selection = Array.AsReadOnly(selection);
                SelectionTick = tick;
            }
            if (sample.Has(C3PlayerViewFields.Viewport))
            { Viewport = new int2(sample.ViewportWidth, sample.ViewportHeight); viewportTick = tick; }
            if (sample.Has(C3PlayerViewFields.Displayed)) { DisplayedTick = sample.DisplayedTick; displayedAt = tick; }
            if (sample.Has(C3PlayerViewFields.Pointer))
            {
                Pointer = new int2(sample.PointerX, sample.PointerY);
                Cursor = sample.TerrainPoint;
                CursorEntity = sample.PointerEntity;
                CursorTick = tick;
            }
            if (sample.Has(C3PlayerViewFields.Hover)) { UiHover = sample.UiHover; UiHoverTick = tick; }
            if (sample.Has(C3PlayerViewFields.Command))
            {
                commands.Add((tick, new C3RecordedPlayerCommand(sample.CommandKind, sample.Command)));
                CommandsAdded++;
                if (commands.Count > MaximumCommands) commands.RemoveRange(0, commands.Count - MaximumCommands);
            }
            if (sample.Has(C3PlayerViewFields.Mode))
            {
                ArmedCommand = Encoding.UTF8.GetString(sample.Armed);
                CursorKind = sample.Cursor;
                InMenu = sample.InMenu;
                ModeTick = tick;
            }
            if (sample.Has(C3PlayerViewFields.Ghosts)) { Ghosts = Array.AsReadOnly(sample.Ghosts.ToArray()); GhostsTick = tick; }
            if (sample.Has(C3PlayerViewFields.Formation)) { Formation = sample.Formation; FormationTick = tick; }
            if (sample.Has(C3PlayerViewFields.Market)) { Market = sample.Market; MarketTick = tick; }
            if (sample.Has(C3PlayerViewFields.ControlGroups))
            {
                var members = new (int, WorldEntityId)[sample.GroupMembers.Length];
                for (int index = 0; index < members.Length; index++)
                    members[index] = (sample.GroupNumbers[index], new WorldEntityId(sample.GroupMembers[index]));
                ControlGroups = Array.AsReadOnly(members);
                ControlGroupsTick = tick;
            }
            if (sample.Has(C3PlayerViewFields.FormationChoice))
            {
                FormationChoice = new C3PlayerFormationChoice(sample.FormationShape - 1, sample.FormationDecrease);
                FormationChoiceTick = tick;
            }
            if (sample.Has(C3PlayerViewFields.MinimapView)) { MinimapView = sample.MinimapView; MinimapViewTick = tick; }
            if (sample.Has(C3PlayerViewFields.Plans)) { Plans = Array.AsReadOnly(sample.Plans.ToArray()); PlansTick = tick; }
            if (sample.Has(C3PlayerViewFields.Notice))
            {
                notices.Add((tick, new C3RecordedPlayerNotice(sample.NoticeKind, sample.Notice.ToArray())));
                NoticesAdded++;
                if (notices.Count > MaximumCommands) notices.RemoveRange(0, notices.Count - MaximumCommands);
            }
            ulong? displayed = sample.Has(C3PlayerViewFields.Displayed) ? sample.DisplayedTick : null;
            InputsAdded += sample.Inputs.Length;
            foreach (C3PlayerInput input in sample.Inputs)
                inputs.Add((tick, new C3RecordedPlayerInput(input, Cursor, CursorEntity, UiHover, displayed)));
            if (inputs.Count > C3PlayerViewSample.MaximumInputs)
                inputs.RemoveRange(0, inputs.Count - C3PlayerViewSample.MaximumInputs);
        }

        // Samples that rebuild this view: past inputs first, each with the
        // pointer and hover it was made under, then the current state.
        internal IEnumerable<C3PlayerViewSample> Checkpoint(int player)
        {
            foreach (var (tick, recorded) in inputs)
            {
                C3PlayerViewSample sample = Sampled(player, tick);
                sample.Fields |= C3PlayerViewFields.Inputs;
                sample.Inputs = new[] { recorded.Input };
                sample.SetPointer(recorded.Input.X, recorded.Input.Y, recorded.Cursor, recorded.Entity);
                sample.SetHover(recorded.UiHover);
                if (recorded.DisplayedTick is { } displayed)
                {
                    sample.Fields |= C3PlayerViewFields.Displayed;
                    sample.DisplayedTick = displayed;
                }
                yield return sample;
            }
            foreach (var (tick, command) in commands)
            {
                C3PlayerViewSample sample = Sampled(player, tick);
                sample.Fields = C3PlayerViewFields.Command;
                sample.CommandKind = command.Kind;
                sample.Command = command.EncodedCommand.ToArray();
                yield return sample;
            }
            foreach (var (tick, notice) in notices)
            {
                C3PlayerViewSample sample = Sampled(player, tick);
                sample.Fields = C3PlayerViewFields.Notice;
                sample.NoticeKind = notice.Kind;
                sample.Notice = notice.Payload.ToArray();
                yield return sample;
            }
            if (ModeTick is { } modeTick)
            {
                C3PlayerViewSample sample = Sampled(player, modeTick);
                sample.Fields = C3PlayerViewFields.Mode;
                sample.Armed = Encoding.UTF8.GetBytes(ArmedCommand);
                sample.Cursor = CursorKind;
                sample.InMenu = InMenu;
                yield return sample;
            }
            if (MarketTick is { } marketTick)
            {
                C3PlayerViewSample sample = Sampled(player, marketTick);
                sample.SetMarket(Market!.Value);
                yield return sample;
            }
            if (ControlGroupsTick is { } groupsTick)
            {
                C3PlayerViewSample sample = Sampled(player, groupsTick);
                sample.SetControlGroups(ControlGroups);
                yield return sample;
            }
            if (FormationChoiceTick is { } choiceTick)
            {
                C3PlayerViewSample sample = Sampled(player, choiceTick);
                sample.SetFormationChoice(FormationChoice!.Value);
                yield return sample;
            }
            if (PlansTick is { } plansTick)
            {
                C3PlayerViewSample sample = Sampled(player, plansTick);
                sample.SetPlans(Plans);
                yield return sample;
            }
            if (MinimapViewTick is { } minimapTick)
            {
                C3PlayerViewSample sample = Sampled(player, minimapTick);
                sample.SetMinimapView(MinimapView!.Value);
                yield return sample;
            }
            if (GhostsTick is { } ghostsTick)
            {
                C3PlayerViewSample sample = Sampled(player, ghostsTick);
                sample.Fields = C3PlayerViewFields.Ghosts;
                sample.Ghosts = Ghosts.ToArray();
                yield return sample;
            }
            if (FormationTick is { } formationTick)
            {
                C3PlayerViewSample sample = Sampled(player, formationTick);
                sample.SetFormation(Formation);
                yield return sample;
            }
            if (Camera is { } camera)
            {
                C3PlayerViewSample sample = Sampled(player, CameraTick);
                sample.Fields = C3PlayerViewFields.Camera;
                sample.Camera = camera;
                yield return sample;
            }
            if (SelectionTick is { } selectionTick)
            {
                C3PlayerViewSample sample = Sampled(player, selectionTick);
                sample.Fields = C3PlayerViewFields.Selection;
                sample.Selection = Selection.Select(id => id.Value).ToArray();
                yield return sample;
            }
            if (Viewport is { } viewport)
            {
                C3PlayerViewSample sample = Sampled(player, viewportTick);
                sample.Fields = C3PlayerViewFields.Viewport;
                sample.ViewportWidth = (ushort)viewport.x;
                sample.ViewportHeight = (ushort)viewport.y;
                yield return sample;
            }
            if (CursorTick is { } cursorTick)
            {
                C3PlayerViewSample sample = Sampled(player, cursorTick);
                sample.SetPointer((ushort)Pointer!.Value.x, (ushort)Pointer.Value.y, Cursor, CursorEntity);
                yield return sample;
            }
            if (UiHoverTick is { } hoverTick)
            {
                C3PlayerViewSample sample = Sampled(player, hoverTick);
                sample.SetHover(UiHover);
                yield return sample;
            }
            if (DisplayedTick is { } displayedTick)
            {
                C3PlayerViewSample sample = Sampled(player, displayedAt);
                sample.Fields = C3PlayerViewFields.Displayed;
                sample.DisplayedTick = displayedTick;
                yield return sample;
            }
        }

        private static C3PlayerViewSample Sampled(int player, ulong tick)
        {
            C3PlayerViewSample sample = C3PlayerViewSample.Empty;
            sample.Player = (uint)player;
            sample.Tick = tick;
            return sample;
        }
    }

    internal static class C3PlayerViewCodec
    {
        public static byte[] Recorded(in C3PlayerViewSample sample)
        {
            C3WireWriter writer = new(64, Allocator.Temp);
            try
            {
                sample.Marshal(ref writer);
                return writer.ToArray();
            }
            finally { writer.Dispose(); }
        }

        public static void Apply(Dictionary<int, C3RecordedPlayerView> tracks, ReadOnlySpan<byte> bytes)
        {
            C3WireReader reader = new(bytes);
            C3PlayerViewSample sample = C3PlayerViewSample.Unmarshal(ref reader);
            reader.EnsureComplete();
            Apply(tracks, sample);
        }

        public static void Apply(Dictionary<int, C3RecordedPlayerView> tracks, in C3PlayerViewSample sample)
        {
            if (!tracks.TryGetValue((int)sample.Player, out C3RecordedPlayerView track))
                tracks.Add((int)sample.Player, track = new C3RecordedPlayerView());
            track.Apply(sample);
        }
    }
}
