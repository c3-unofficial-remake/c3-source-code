// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3Decals;
using UnityEngine;

namespace C3Objects
{
    public enum C3MapObjectKind : byte
    {
        Unit,
        Building,
        Environment,
        Miscellaneous
    }

    public readonly struct C3MapObjectEulerTransform
    {
        public C3MapObjectEulerTransform(float pitch, float roll, float turn)
        {
            if (!float.IsFinite(pitch) ||
                !float.IsFinite(roll) ||
                !float.IsFinite(turn))
            {
                throw new ArgumentException(
                    "Cossacks object Euler angles must be finite.");
            }

            Pitch = pitch;
            Roll = roll;
            Turn = turn;
        }

        public float Pitch { get; }
        public float Roll { get; }
        public float Turn { get; }
    }

    public readonly struct C3MapObjectRecord
    {
        internal C3MapObjectRecord(
            int serializedIndex,
            Vector3 position,
            Vector3 scale,
            Vector2 orientation,
            bool hasSerializedTransform,
            string? customName,
            string baseName,
            string raceName,
            string playerName,
            bool isPlayable,
            C3MapDecalRecord? decal,
            C3MapObjectEulerTransform? eulerTransform,
            string? meshNameOverride,
            string? materialNameOverride,
            int importedUid = 0,
            string? countrySid = null,
            bool gateOpen = false,
            int scenarioGroupId = -1,
            int hitPoints = 0,
            float buildProgress = 1f,
            bool standGround = false,
            int upgradeLevel = 0)
        {
            UpgradeLevel = upgradeLevel;
            StandGround = standGround;
            HitPoints = hitPoints;
            BuildProgress = buildProgress;
            GateOpen = gateOpen;
            ScenarioGroupId = scenarioGroupId;
            SerializedIndex = serializedIndex;
            CountrySid = countrySid;
            ImportedUid = importedUid;
            Position = position;
            Scale = scale;
            Orientation = orientation;
            HasSerializedTransform = hasSerializedTransform;
            CustomName = customName;
            BaseName = baseName;
            RaceName = raceName;
            PlayerName = playerName;
            IsPlayable = isPlayable;
            Decal = decal;
            EulerTransform = eulerTransform;
            MeshNameOverride = meshNameOverride;
            MaterialNameOverride = materialNameOverride;
        }

        public int SerializedIndex { get; }
        public int ImportedUid { get; }
        public Vector3 Position { get; }
        public Vector3 Scale { get; }
        public Vector2 Orientation { get; }
        public bool HasSerializedTransform { get; }
        public string? CustomName { get; }
        public string BaseName { get; }
        public string RaceName { get; }
        public string PlayerName { get; }
        public bool IsPlayable { get; }
        public C3MapDecalRecord? Decal { get; }
        public C3MapObjectEulerTransform? EulerTransform { get; }
        public string? MeshNameOverride { get; }
        public string? MaterialNameOverride { get; }
        // A gate the map saved open; others start closed.
        public bool GateOpen { get; }
        // Scenario group index from the map's object record, or -1 if ungrouped.
        public int ScenarioGroupId { get; }
        // The hit points the map saved, 0 for none saved.
        public int HitPoints { get; }
        // A building's construction progress as the map saved it, 1 once built.
        public float BuildProgress { get; }
        // A unit the map saved standing its ground.
        public bool StandGround { get; }
        // The level of its own upgrades the map saved.
        public int UpgradeLevel { get; }

        // A tree the map saved felled carries a stump model; it draws as its
        // tree until the world marks it a stump.
        public byte FelledStumpVariant(C3Gameplay.C3Scenery scenery) =>
            RaceName == "env" ? scenery.StumpOfMesh(MeshNameOverride) : (byte)0;

        public string? VisualMeshNameOverride(C3Gameplay.C3Scenery scenery) =>
            FelledStumpVariant(scenery) == 0 ? MeshNameOverride : null;
        public string? VisualMaterialNameOverride(C3Gameplay.C3Scenery scenery) =>
            FelledStumpVariant(scenery) == 0 ? MaterialNameOverride : null;

        // The record as the match starts: a field the map saved in any look
        // starts sown afresh, unripe and with no crop, as the world holds it
        // (C3FieldGrowth), so it draws that look and not the saved one.
        public C3MapObjectRecord Started(C3Gameplay.C3Scenery scenery) =>
            RaceName == "env" && scenery.IsField(BaseName)
                ? new C3MapObjectRecord(SerializedIndex, Position, Scale, Orientation, HasSerializedTransform,
                    CustomName, BaseName, RaceName, PlayerName, IsPlayable, Decal, EulerTransform, MeshNameOverride,
                    scenery.FieldLook((int)C3Gameplay.C3FieldVisualStage.Sprouting, winter: false), ImportedUid,
                    CountrySid, GateOpen, ScenarioGroupId, HitPoints, BuildProgress, StandGround, UpgradeLevel)
                : this;
        // The object's country when it is not its player's: start options
        // give players other countries' members.
        public string? CountrySid { get; }

        public static C3MapObjectRecord Create(
            int serializedIndex,
            Vector3 position,
            Vector3 scale,
            Vector2 orientation,
            bool hasSerializedTransform,
            string? customName,
            string baseName,
            string raceName,
            string playerName,
            bool isPlayable,
            C3MapDecalRecord? decal = null,
            C3MapObjectEulerTransform? eulerTransform = null,
            string? meshNameOverride = null,
            string? materialNameOverride = null,
            int importedUid = 0,
            string? countrySid = null,
            bool gateOpen = false,
            int scenarioGroupId = -1,
            int hitPoints = 0,
            float buildProgress = 1f,
            bool standGround = false,
            int upgradeLevel = 0)
        {
            return new C3MapObjectRecord(
                serializedIndex,
                position,
                scale,
                orientation,
                hasSerializedTransform,
                customName,
                baseName,
                raceName,
                playerName,
                isPlayable,
                decal,
                eulerTransform,
                meshNameOverride,
                materialNameOverride,
                importedUid,
                countrySid,
                gateOpen,
                scenarioGroupId,
                hitPoints,
                buildProgress,
                standGround,
                upgradeLevel);
        }

        public bool TryGetKind(out C3MapObjectKind kind)
        {
            switch (RaceName)
            {
                case "units":
                    kind = C3MapObjectKind.Unit;
                    return true;
                case "buildings":
                    kind = C3MapObjectKind.Building;
                    return true;
                case "env":
                    kind = C3MapObjectKind.Environment;
                    return true;
                case "misc":
                    kind = C3MapObjectKind.Miscellaneous;
                    return true;
                default:
                    kind = default;
                    return false;
            }
        }
    }


}
