// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;
using System.IO;
using C3Lua;
using C3Materials;
using C3Assets;
using UnityEngine;

namespace C3Objects
{
    // The object catalog as the asset stage hands it over (builtin
    // vanilla/assets/objects.luau): Lua reads the original's object, actor
    // and animation files and fills these rows. A row's Error says why its
    // part of a file does not map; whoever asks for that part gets it thrown.

    internal readonly struct C3ObjectModelAsset
    {
    }

    internal readonly struct C3AnimationTableAsset
    {
    }

    internal readonly struct C3TransformFrameListAsset
    {
    }

    // One name an object answers to in its kind (units, buildings, env,
    // misc): its file's name, then its base or custom name.
    [C3LuaRecord(Columns = true)]
    internal struct C3ObjectNameRow
    {
        public string Kind;
        public string FileName;
        public string Name;
        public string Key;
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3ObjectRow
    {
        public string Key;
        public C3ScalePropertyRow Scale;
        public C3DirectionUpPropertyRow DirectionUp;
        public C3OffsetPropertyRow Offset;
        public C3ActorPropertyRow Actor;
        public C3StateMachinePropertyRow StateMachine;
        public C3MaterialPropertyRow Material;
        public C3MovePropertyRow Move;
        public C3RotatePropertyRow Rotate;
        public C3FrameAnimationPropertyRow FrameAnimation;
        public C3AutoChildrenPropertyRow AutoChildren;
        public C3CollisionMaskPropertyRow CollisionMask;
        public C3CollisionMeshPropertyRow CollisionMesh;
        public C3ObjectStringPropertyRow Strings;
        public C3ObjectModelsRow Models;
        // A water plant: it stands at the water's surface over water.
        public bool Floats;

        public readonly C3ScalePropertyRow ScaleProperty => Part(Scale, Scale.Error);
        public readonly C3DirectionUpPropertyRow DirectionUpProperty => Part(DirectionUp, DirectionUp.Error);
        public readonly C3OffsetPropertyRow OffsetProperty => Part(Offset, Offset.Error);
        public readonly C3ActorPropertyRow ActorProperty => Part(Actor, Actor.Error);
        public readonly C3StateMachinePropertyRow StateMachineProperty => Part(StateMachine, StateMachine.Error);
        public readonly C3MaterialPropertyRow MaterialProperty => Part(Material, Material.Error);
        public readonly C3MovePropertyRow MoveProperty => Part(Move, Move.Error);
        public readonly C3RotatePropertyRow RotateProperty => Part(Rotate, Rotate.Error);
        public readonly C3FrameAnimationPropertyRow FrameAnimationProperty => Part(FrameAnimation, FrameAnimation.Error);
        public readonly C3AutoChildrenPropertyRow AutoChildrenProperty => Part(AutoChildren, AutoChildren.Error);
        public readonly C3CollisionMaskPropertyRow CollisionMaskProperty => Part(CollisionMask, CollisionMask.Error);
        public readonly C3CollisionMeshPropertyRow CollisionMeshProperty => Part(CollisionMesh, CollisionMesh.Error);
        public readonly C3ObjectStringPropertyRow StringProperty => Part(Strings, Strings.Error);

        private static T Part<T>(T part, string error) => error == null ? part : throw new InvalidDataException(error);
    }

    // The models the original's scripts switch an object and its first
    // child to, named after its actor, and the objects they make of it:
    // its construction stages (a ship's birth too) with their scaffold,
    // its death stages, a finished building's look and the object a dead
    // gun turns into.
    [C3LuaRecord(Columns = true)]
    internal struct C3ObjectModelsRow
    {
        public C3StageModelRow[] Stages;
        public C3StageModelRow[] Deaths;
        // The object its first child is.
        public string AttachmentObject;
        public C3CompletedBuildingRow Completed;
        public string Wreck;
    }

    // A stage's model and its first child's.
    [C3LuaRecord(Columns = true)]
    internal struct C3StageModelRow
    {
        public string Model;
        public string Attachment;
    }

    // A finished building: its first child, a scaffold of that material,
    // takes this model and material (WinterMaterial in winter), and it
    // gains these children where they exist.
    [C3LuaRecord(Columns = true)]
    internal struct C3CompletedBuildingRow
    {
        public string Replaces;
        public string Attachment;
        public string Material;
        public string WinterMaterial;
        public string[] Children;
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3ObjectStringPropertyRow
    {
        public string Error;
        public string CategorieName;
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3ActorPropertyRow
    {
        public string Error;
        public bool Enabled;
        public string LODActorName;
        public string DefaultMeshName;
        public IReadOnlyList<bool> UseableMeshes;
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3StateMachinePropertyRow
    {
        public string Error;
        public int StateMachineInterval;
        public bool Enabled;
        public bool Active;
        // The flight its script starts, if it flies a loop of points.
        public C3FlightRow Flight;
    }

    // A scenery script's flight: the object rises Height plus up to
    // HeightRange and loops round Points plus up to ExtraPoints random
    // points within Spread of where it stands, MoveStep a move step,
    // playing Animation; Forward is its model's front.
    [C3LuaRecord(Columns = true)]
    internal struct C3FlightRow
    {
        public bool Flies;
        public float Height;
        public float HeightRange;
        public float Spread;
        public int Points;
        public int ExtraPoints;
        public float MoveStep;
        public string Animation;
        public float ForwardX;
        public float ForwardY;
        public float ForwardZ;
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3MaterialPropertyRow
    {
        public string Error;
        public IReadOnlyList<C3MeshMaterialRow> Mesh;
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3MeshMaterialRow
    {
        public bool UseSeasonMaterial;
        public string DefaultMaterialName;
        public IReadOnlyList<string> UseableMaterials;
        public IReadOnlyList<string> UseableSummerMaterials;
        public IReadOnlyList<string> UseableWinterMaterials;
        public IReadOnlyList<string> UseableAutumnMaterials;
        public IReadOnlyList<string> UseableSpringMaterials;
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3ScalePropertyRow
    {
        public string Error;
        public float X;
        public float Y;
        public float Z;
        public bool RandomScale;
        public float MinimumScaleFactor;
        public float MaximumScaleFactor;

        public readonly Vector3 DefaultScale => new(X, Y, Z);
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3DirectionUpPropertyRow
    {
        public string Error;
        public float DefaultRollAngle;
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3OffsetPropertyRow
    {
        public string Error;
        public float X;
        public float Y;
        public float Z;
        public bool CollideWater;

        public readonly Vector3 Offset => new(X, Y, -Z);
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3MovePropertyRow
    {
        public string Error;
        public float MoveStep;
        public int MoveStepInterval;
        public float EpsilonDistance;
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3RotatePropertyRow
    {
        public string Error;
        public float TurnStep;
        public int TurnStepInterval;
        public float EpsilonAngle;
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3FrameAnimationPropertyRow
    {
        public string Error;
        public string FrameAnimationCyclesLibName;
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3AutoChildrenPropertyRow
    {
        public string Error;
        public bool Enabled;
        public IReadOnlyList<C3MeshChildrenRow> Mesh;
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3MeshChildrenRow
    {
        public bool Enabled;
        public IReadOnlyList<C3ChildPropertyRow> Children;
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3ChildPropertyRow
    {
        public bool Enabled;
        public bool Useable;
        public string BaseName;
        public string RaceName;
        public string DefaultMeshName;
        public IReadOnlyList<string> Mesh;
        public string DefaultMaterialName;
        public IReadOnlyList<string> Materials;
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3CollisionMaskPropertyRow
    {
        public string Error;
        public bool Enabled;
        public bool WritesCollision;
        public int Priority;
        public float ScaleFactor;
        public bool UsesObjectScale;
        public bool UsesObjectRotation;
        public IReadOnlyList<string> Mask;
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3CollisionMeshPropertyRow
    {
        public string Error;
        public bool Enabled;
        public bool CIEnabled;
        public bool Detection;
        public bool CIMovable;
        public float CIMass;
        public float CIIntersectRadius;
        public float CIDeltaStep;
        public float? CustomBoundingSphere;
        public string BoundingData;
        public string BoundingSpace;
        public float MinimumX;
        public float MinimumY;
        public float MinimumZ;
        public float MaximumX;
        public float MaximumY;
        public float MaximumZ;
        public bool UseCustomInSpacePartition;
        public bool UseCustomTransformed;
        public float CIEpsilonShift;
        public float CIMaxDistKoef;
        public float CIRotationSpeed;
        public float CIStuckAngle;
        public float CIEpsilonAngle;
        public float CIEpsilonMove;
        public float CIDistExtPointEpsilon;
        public float CIAvoidPointMaxAngle;
        public int CIMaxCollideCounter;

        public readonly Vector3 CustomBoundingAABBMin => new(MinimumX, MinimumY, MinimumZ);
        public readonly Vector3 CustomBoundingAABBMax => new(MaximumX, MaximumY, MaximumZ);
    }

    // A clip of an actor's animations: its frames, first to last. Kind is
    // the original's word for how the frames are stored.
    [C3LuaRecord(Columns = true)]
    internal struct C3AnimationClipRow
    {
        public string Name;
        public int First;
        public int Last;
        public string Kind;
    }

    // An actor the library names, with the actor file it points at.
    [C3LuaRecord(Columns = true)]
    internal struct C3ActorRow
    {
        public string LODActorName;
        public C3AssetPath Actor;
        public string MaterialLibraryInterfaceName;
        public string Error;
        public IReadOnlyList<C3ActorItemRow> Items;
        public C3AssetRef<C3AnimationTableAsset> Animations;
        // The clips said in the row itself, in the animation table's place.
        public IReadOnlyList<C3AnimationClipRow> Clips;
        public int Interval;
        // A ship hull's rocking, one root transform per animation frame.
        public C3AssetRef<C3TransformFrameListAsset> TransformFrames;
        public IReadOnlyList<C3ActorShaderLodRow> ShaderLods;

        // The row once its actor file is known to have mapped.
        public readonly C3ActorRow Checked() => Error == null ? this : throw new InvalidDataException(Error);

        public readonly bool HasAnimations => Animations.IsValid || Clips is { Count: > 0 };
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3ActorItemRow
    {
        public string Name;
        public IReadOnlyList<C3ActorLodRow> Lods;
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3ActorLodRow
    {
        public C3AssetRef<C3ObjectModelAsset> Model;
        public C3ObjectModelFormat Format;
    }

    // What a LOD's model file is: a static or morphing mesh, a skinned one,
    // or nothing the engine draws.
    internal enum C3ObjectModelFormat
    {
        None,
        Static,
        Skinned
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3ActorShaderLodRow
    {
        public int ShaderID;
        public int ShaderIDNoBones;
    }

    // A range one of the original's animation tables holds wrong, and the
    // end frame it should have.
    [C3LuaRecord(Columns = true)]
    internal struct C3AnimationFixRow
    {
        public C3AssetPath Table;
        public string Name;
        public int StartFrame;
        public int EndFrame;
        public int FixedEndFrame;
    }

    internal enum C3AnimationCycleActionType
    {
        None,
        Animation,
        ExecuteState,
        TrackPoint
    }

    // An animation cycle library the registry names, with its cycles.
    [C3LuaRecord(Columns = true)]
    internal struct C3AnimationCycleLibraryRow
    {
        public string Name;
        public string Error;
        public IReadOnlyList<C3AnimationCycleRow> Cycles;

        public readonly C3AnimationCycleLibraryRow Checked() => Error == null ? this : throw new InvalidDataException(Error);
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3AnimationCycleRow
    {
        public string Name;
        public string From;
        // Options: acoRandomFrame, acoRandomCycle, acoSmoothAnimation,
        // acoSkipActions.
        public bool RandomFrame;
        public bool RandomCycle;
        public bool Smooth;
        public bool SkipActions;
        public C3AnimationCycleActionRow Global;
        public C3OneOrMany<C3AnimationCycleActionRow> Items;
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3AnimationCycleActionRow
    {
        public C3AnimationCycleActionType Action;
        public float TrackPointMoveStep;
        public float TrackPointTurnStep;
        public string AnimationName;
        public string ExecuteStateName;
        public int NumberCycle;
        // The state a track point's end switches to.
        public string TrackPointIdleName;
    }

    // A material of a library, or with no library a brush material.
    [C3LuaRecord(Columns = true)]
    internal struct C3ObjectMaterialRow
    {
        public string Library;
        public string Name;
        public C3AssetRef<C3TextureAsset> Texture;
        public C3MaterialBlendMode BlendingMode;
        public C3MaterialFaceCulling FaceCulling;
        public C3MaterialTextureFormat TextureFormat;
        public bool NoLighting;
        public float TextureScaleX;
        public float TextureScaleY;
        public float TextureOffsetX;
        public float TextureOffsetY;
        public C3MaterialColorRow Ambient;
        public C3MaterialColorRow Diffuse;
        public C3MaterialColorRow Emission;
        public C3MaterialColorRow Specular;
        public float Shininess;
        public C3TextureMinFilter MinFilter;
        public C3TextureMagFilter MagFilter;
        public C3TextureWrap TextureWrap;
        public C3TextureFilteringQuality FilteringQuality;
        public bool IgnoreDdsDetailLevel;

        public readonly FilterMode FilterMode => MinFilter switch
        {
            C3TextureMinFilter.LinearMipmapLinear or C3TextureMinFilter.NearestMipmapLinear => FilterMode.Trilinear,
            C3TextureMinFilter.Nearest or C3TextureMinFilter.NearestMipmapNearest
                when MagFilter == C3TextureMagFilter.Nearest => FilterMode.Point,
            _ => FilterMode.Bilinear
        };
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3MaterialColorRow
    {
        public float Red;
        public float Green;
        public float Blue;
        public float Alpha;

        public readonly Color Color => new(Red, Green, Blue, Alpha);
    }

    // A custom shader of the registry, in the order actors index it by.
    [C3LuaRecord(Columns = true)]
    internal struct C3ShaderRow
    {
        public C3AssetPath Vertex;
        public C3AssetPath Fragment;
        public C3ObjectShaderProfile Profile;
        public bool Shadowed;
        public IReadOnlyList<string> Uniforms;
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3WallCustomRow
    {
        // The piece's object suffix (eurswa_02 is variation 2), and the
        // sprite of the wall raster (C3WallLayout) it draws.
        public int Variation;
        public int Sprite;
        public IReadOnlyList<C3ObjectCustomBuilderPointRow> BuilderPoints;
        // A gate's door cells in the map collision, open and closed: '1'
        // blocks, '0' clears and '2' leaves the cell, rows along original +Z.
        public string[] DoorOpen;
        public string[] DoorClosed;
    }

    // Where a damaged building smokes.
    [C3LuaRecord(Columns = true)]
    internal struct C3ObjectSmokeRow
    {
        public string Sid;
        public IReadOnlyList<C3ObjectSmokePointRow> Points;
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3ObjectSmokePointRow
    {
        public float Px;
        public float Py;
        public float Pz;
        public float Nx;
        public float Ny;
        public float Nz;
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3ObjectCustomBuilderPointRow
    {
        public float X;
        public float Y;
    }
}
