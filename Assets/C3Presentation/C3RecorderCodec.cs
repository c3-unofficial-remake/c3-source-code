// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using C3World;

namespace C3Presentation
{
    internal static class C3RecorderCodec
    {
        private const int MaximumItems = 65535, MaximumValues = 1 << 20;

        internal static byte[] Encode(C3PlacedCameras cameras, C3RecordingSegments segments)
        {
            var names = new List<ByteRow>();
            var units = new List<UnitRow>();
            var placed = new List<CameraRow>();
            foreach (C3PlacedCamera camera in cameras.All)
            {
                byte[] name = Encoding.UTF8.GetBytes(camera.Name);
                placed.Add(new CameraRow { Number = camera.Number, Pose = camera.Pose, NameStart = names.Count, NameCount = name.Length });
                names.AddRange(name.Select(value => new ByteRow { Value = value }));
            }
            CameraReference Reference(C3SegmentCamera camera)
            {
                switch (camera)
                {
                    case C3SegmentCamera.Live: return default;
                    case C3SegmentCamera.Player player: return new CameraReference { Kind = CameraKind.Player, Player = player.Slot.Value };
                    case C3SegmentCamera.Placed at: return new CameraReference { Kind = CameraKind.Placed, Placed = at.Camera.Number };
                    case C3SegmentCamera.Squad squad:
                        var reference = new CameraReference { Kind = CameraKind.Squad, UnitStart = units.Count, UnitCount = squad.Units.Count, Offset = squad.Offset };
                        units.AddRange(squad.Units.Select(unit => new UnitRow { Value = unit.Value }));
                        return reference;
                    default: throw new ArgumentOutOfRangeException(nameof(camera));
                }
            }
            SegmentRow[] saved = segments.All.Select(segment => new SegmentRow
            {
                HasStart = segment.Start.HasValue, Start = segment.Start ?? 0,
                HasEnd = segment.End.HasValue, End = segment.End ?? 0,
                StartCamera = Reference(segment.StartCamera), EndCamera = Reference(segment.EndCamera),
                Easing = segment.Easing, Speed = segment.Speed, InterfaceShown = segment.InterfaceShown
            }).ToArray();
            var tables = new List<C3SnapshotTable>();
            var writer = new C3SnapshotWriter("", default, new C3SnapshotStrings(), tables);
            writer.Row("recorder", new RecorderRow { Next = cameras.NextNumber });
            writer.Rows("cameras", placed.ToArray());
            writer.Rows("names", names.ToArray());
            writer.Rows("segments", saved);
            writer.Rows("units", units.ToArray());
            return C3RowTables.Pack(tables);
        }

        internal static (C3PlacedCameras Cameras, C3RecordingSegments Segments) Decode(byte[]? bytes, bool interfaceShown)
        {
            var cameras = new C3PlacedCameras();
            var segments = new C3RecordingSegments(interfaceShown);
            if (bytes == null || bytes.Length == 0) return (cameras, segments);
            C3SnapshotReader tables = C3RowTables.Unpack(bytes, name => name is "names" or "units" ? MaximumValues : MaximumItems);
            byte[] names = tables.Rows<ByteRow>("names").Select(row => row.Value).ToArray();
            UnitRow[] units = tables.Rows<UnitRow>("units");
            var placed = new Dictionary<int, C3PlacedCamera>();
            var ordered = new List<C3PlacedCamera>();
            foreach (CameraRow row in tables.Rows<CameraRow>("cameras"))
            {
                Slice(row.NameStart, row.NameCount, names.Length);
                if (row.Number < 1 || row.Number == int.MaxValue || placed.ContainsKey(row.Number)) throw new InvalidDataException("Invalid placed camera number.");
                var camera = new C3PlacedCamera(row.Number, row.Pose) { Name = Encoding.UTF8.GetString(names, row.NameStart, row.NameCount) };
                placed.Add(row.Number, camera);
                ordered.Add(camera);
            }
            int next = tables.Row<RecorderRow>("recorder").Next;
            cameras.Restore(ordered, Math.Max(Math.Max(1, next), ordered.Count == 0 ? 1 : ordered.Max(camera => camera.Number) + 1));
            C3SegmentCamera Reference(CameraReference row)
            {
                switch (row.Kind)
                {
                    case CameraKind.Live: return new C3SegmentCamera.Live();
                    case CameraKind.Player when row.Player > 0 && row.Player <= C3ControlSet.MaximumSlot:
                        return new C3SegmentCamera.Player(new PlayerSlotId(row.Player));
                    case CameraKind.Placed:
                        return placed.TryGetValue(row.Placed, out C3PlacedCamera camera) ? new C3SegmentCamera.Placed(camera) : new C3SegmentCamera.Live();
                    case CameraKind.Squad:
                        Slice(row.UnitStart, row.UnitCount, units.Length);
                        var squad = new WorldEntityId[row.UnitCount];
                        for (int index = 0; index < squad.Length; index++)
                        {
                            ulong value = units[row.UnitStart + index].Value;
                            if (value == 0 || value > WorldEntityId.MaximumValue) throw new InvalidDataException("Invalid squad unit number.");
                            squad[index] = new WorldEntityId(value);
                        }
                        return new C3SegmentCamera.Squad(squad, row.Offset);
                    default: throw new InvalidDataException("Unknown segment camera kind.");
                }
            }
            SegmentRow[] saved = tables.Rows<SegmentRow>("segments");
            var restored = new List<C3RecordingSegment>();
            foreach (SegmentRow row in saved)
            {
                if (row.Easing is not (C3SegmentEasing.Smooth or C3SegmentEasing.Linear) || !float.IsFinite(row.Speed) || row.Speed <= 0)
                    throw new InvalidDataException("Invalid recording segment settings.");
                restored.Add(new C3RecordingSegment
                {
                    Start = row.HasStart ? row.Start : null, End = row.HasEnd ? row.End : null,
                    StartCamera = Reference(row.StartCamera), EndCamera = Reference(row.EndCamera),
                    Speed = row.Speed, Easing = row.Easing, InterfaceShown = row.InterfaceShown
                });
            }
            if (restored.Count > 0) segments.Restore(restored);
            return (cameras, segments);
        }

        private static void Slice(int start, int count, int length)
        {
            if (start < 0 || count < 0 || start > length || count > length - start)
                throw new InvalidDataException("Invalid recorder list range.");
        }

        [C3SnapshotRow("replay-recorder")]
        private struct RecorderRow { public int Next; }

        [C3SnapshotRow("replay-placed-camera")]
        private struct CameraRow
        {
            public int Number, NameStart, NameCount;
            public C3CameraPose Pose;
        }

        [C3SnapshotRow("replay-recorder-name")]
        private struct ByteRow { public byte Value; }

        [C3SnapshotRow("replay-recorder-unit")]
        private struct UnitRow { public ulong Value; }

        private enum CameraKind : byte { Live, Player, Placed, Squad }

        private struct CameraReference
        {
            public CameraKind Kind;
            public uint Player;
            public int Placed, UnitStart, UnitCount;
            public C3CameraPose Offset;
        }

        [C3SnapshotRow("replay-recording-segment")]
        private struct SegmentRow
        {
            public bool HasStart, HasEnd;
            public ulong Start, End;
            public CameraReference StartCamera, EndCamera;
            public C3SegmentEasing Easing;
            public float Speed;
            public bool InterfaceShown;
        }
    }
}
