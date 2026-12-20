// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using C3Decals;
using C3Gameplay;
using C3Navigation;
using C3Presentation;
using C3Rendering;
using C3Runtime;
using C3Assets;
using C3Terrain;
using C3World;
using UnityEngine;
using UnityEngine.Rendering;
using Unity.Mathematics;
using Unity.Profiling;

namespace C3Objects
{
    internal readonly struct C3WallGhostPiece
    {
        public C3ReplicaRenderTemplate? Template { get; }
        public Vector3 Position { get; }
        public bool Valid { get; }
        public float Facing { get; }
        // A unit's ghost fades whole, as its single placement preview blinks.
        public bool Unit { get; }
        // An object without a construction site is drawn in the entity's own
        // pose, as ShowObjectPreview draws it, without the template's roll.
        public bool OwnPose { get; }
        // The model's content, for the player-view track.
        public ContentKey? Content { get; }
        // Drawn over the ground, not under it: a deposit's pit shows through
        // the ground it has not cut yet (a Landscape template's).
        public bool Through { get; }

        public C3WallGhostPiece(C3ReplicaRenderTemplate? template, Vector3 position, bool valid, float facing = 0f,
            bool unit = false, bool ownPose = false, ContentKey? content = null, bool through = false)
        {
            Through = through;
            Content = content;
            Template = template;
            Position = position;
            Valid = valid;
            Facing = facing;
            Unit = unit;
            OwnPose = ownPose;
        }
    }

    // The ground around Center a weapon can reach: from Minimum, inside
    // which it cannot fire, out to Maximum. An outline draws only the ring
    // at Maximum: its object's Outline-th shorter weapon reach, inside its
    // zone, from 1 to MaximumOutline; 0 is the zone itself.
    internal readonly struct C3RangeIndicator : IEquatable<C3RangeIndicator>
    {
        // Weapon slots past the longest.
        internal const int MaximumOutline = 3;

        public C3RangeIndicator(Vector3 center, float minimum, float maximum, int outline = 0)
        {
            Center = center;
            Minimum = minimum;
            Maximum = maximum;
            Outline = outline;
        }

        public Vector3 Center { get; }
        public float Minimum { get; }
        public float Maximum { get; }
        public int Outline { get; }

        public bool Equals(C3RangeIndicator other) =>
            Center == other.Center && Minimum == other.Minimum && Maximum == other.Maximum &&
            Outline == other.Outline;
    }

    internal sealed class C3MoveOrderFeedback
    {
        private static readonly ProfilerMarker PreviewMarker = new("C3.Presentation.ConstructionPreview.Bind");
        private static readonly int BaseMapId = Shader.PropertyToID("_BaseMap");
        private static readonly int OpacityId = Shader.PropertyToID("_Opacity");
        private static readonly int ObjectOpacityId = Shader.PropertyToID("_ObjectOpacity");
        private static readonly int AlphaCutoffId = Shader.PropertyToID("_AlphaCutoff");
        private static readonly int AmbientColorId =
            Shader.PropertyToID("_AmbientColor");
        private static readonly int DiffuseColorId =
            Shader.PropertyToID("_DiffuseColor");
        private static readonly int EmissionColorId =
            Shader.PropertyToID("_EmissionColor");
        private static readonly int SourceBlendId = Shader.PropertyToID("_SrcBlend");
        private static readonly int DestinationBlendId =
            Shader.PropertyToID("_DstBlend");
        private static readonly int ZWriteId = Shader.PropertyToID("_ZWrite");
        private static readonly int AnimationStateId =
            Shader.PropertyToID("_C3AnimationState");
        private static readonly int AnimationBlendSourceId =
            Shader.PropertyToID("_C3AnimationBlendSource");
        private static readonly int AnimationTransitionId =
            Shader.PropertyToID("_C3AnimationTransition");

        private readonly C3Process process;
        private readonly Unity.Entities.World world;

        private float Now => C3AnimationClock.Seconds(world);
        private readonly Transform parent;
        private readonly C3MatchControlClient? matchControl;
        private readonly List<ActiveMarker> activeMarkers = new();
        private Material[]? formationMaterials;
        private Texture2D[]? formationTextures;
        private C3AssetSet formationAssets;
        private bool formationAssetsChanged;
        private bool contentChanged;
        private C3TextureFiltering formationTextureFiltering;
        private C3ObjectRenderResources? markerResources;
        private C3ResolvedObject? markerDefinition;
        private C3ObjectRenderAsset[]? markerParts;
        private C3ResolvedObject? rallyDefinition;
        private C3ObjectRenderAsset[]? rallyParts;
        private readonly List<C3TerrainIndicator> rallyMarkers = new();
        private readonly Dictionary<(C3ResolvedObject Definition, bool Overlay), (Mesh Mesh, Material Material, Texture2D Source)> markerShapes = new();
        private readonly List<Matrix4x4>[] formationInstances = { new(), new(), new() };
        private Mesh? formationCell;
        private Mesh? formationDirection;
        private float formationCellScale;
        // The stretch brush fades its alpha linearly, in when shown and out
        // on its last layout when hidden, whether by an order or a cancel.
        private const float FormationFadeInSeconds = 0.2f;
        private const float FormationFadeOutSeconds = 0.3f;
        [C3Runtime.C3ProcessShared("constant table")]
        private static readonly float[] FormationOpacities = { 0.45f, 0.175f, 0.6f };
        private bool formationShown;
        private float formationFade;
        private readonly List<C3TerrainIndicator> landingMarkers = new();
        private readonly List<C3TerrainIndicator> landingSpotMarkers = new();
        private readonly List<C3TerrainIndicator> startMarkers = new();
        private readonly string gameRoot;
        private readonly C3ObjectVisualResolver visualResolver;
        private C3ReplicaRenderTemplate? constructionPreview;
        private GameObject? constructionFootprint;
        private readonly Dictionary<Vector4, Mesh> footprintShapes = new();
        private readonly MaterialPropertyBlock footprintProperties = new();
        private readonly List<GameObject> pendingSites = new();
        private Material? constructionFootprintMaterial;
        private readonly List<ConstructionPreviewMaterial> previewMaterials = new();
        private Mesh? previewCanopy;
        private GameObject? constructionPreviewObject;
        private Quaternion constructionPreviewRotation;
        private float constructionPreviewStartedAt;
        private bool constructionPreviewValid;
        private string? constructionPreviewBaseName;
        private C3BuildingDecalTemplate? constructionPreviewDecal;
        private GameObject? constructionPreviewDecalObject;
        private List<WallGhost?> wallGhosts = new();
        private readonly HashSet<GhostMaterials> wallPreviewMaterials = new();
        private Matrix4x4 wallPreviewParentMatrix;
        private bool wallPreviewNeedsShow;
        private int idleGhostCount;
        private int peakPreviewCount;
        // Every ghost of a template shares its materials, one set per
        // validity: the pulse is the same for all of them.
        private readonly Dictionary<(C3ReplicaRenderTemplate Template, bool Unit, bool Through), GhostMaterials> ghostMaterials = new();
        private readonly List<C3RangeIndicator> selectionRanges = new();
        private readonly List<C3RangeIndicator> placementRanges = new();
        private readonly List<C3RangeIndicator> shownRanges = new();
        internal readonly C3RangeZones rangeZones = new();
        internal GameObject? PreviewObject => constructionPreviewObject;
        internal int ActiveMarkerCount => activeMarkers.Count;
        // What placement and a right drag show now, for the player-view track.
        internal (C3ConstructionDefinition Definition, Vector3 Position, bool Valid, float Facing)? ShownPreview
            { get; private set; }
        internal IReadOnlyList<C3WallGhostPiece> ShownPieces { get; private set; } = Array.Empty<C3WallGhostPiece>();
        internal C3PlayerFormation? ShownFormation { get; private set; }
        internal IReadOnlyList<Matrix4x4> ShownCells => formationInstances[1];

        // Actual drawn preview poses, including mirrors and ghosts waiting for
        // their replicas. The terrain presentation can cut temporary mine holes.
        internal void CollectObjectPreviews(List<(string Model, RigidTransform Pose)> result)
        {
            Add(constructionPreviewBaseName, constructionPreviewObject);
            AddPieces(ShownPieces, wallGhosts);
            AddPieces(settling, settlingGhosts);

            void Add(string? model, GameObject? root)
            {
                if (model != null && root != null && root.activeInHierarchy)
                    result.Add((model, new RigidTransform(root.transform.rotation, root.transform.position)));
            }
            void AddPieces(IReadOnlyList<C3WallGhostPiece> pieces, List<WallGhost?> drawn)
            {
                for (int index = 0; index < Math.Min(pieces.Count, drawn.Count); index++)
                    if (pieces[index].Content is { } content)
                        Add(content.Value[(content.Value.LastIndexOf('/') + 1)..], drawn[index]?.Root);
            }
        }

        // world: the client world whose animation clock markers and ghosts play on.
        public C3MoveOrderFeedback(
            C3Process process,
            Unity.Entities.World world,
            Transform parent,
            string gameRoot,
            C3ObjectVisualResolver visualResolver,
            C3MatchControlClient? matchControl = null)
        {
            this.process = process;
            this.world = world;
            this.parent = parent;
            this.matchControl = matchControl;
            this.gameRoot = gameRoot;
            this.visualResolver = visualResolver;
            constructionFootprintMaterial = C3GeneratedObject.Mark(new Material(Shader.Find("C3/Selection Highlight")));
            constructionFootprintMaterial.SetFloat("_ZTest", (float)CompareFunction.LessEqual);
            constructionFootprintMaterial.renderQueue = (int)RenderQueue.Transparent;
            C3TerrainIndicator.Enable(constructionFootprintMaterial, 0.08f);
            constructionFootprint = CreateFootprint("C3 Construction Footprint");
            formationAssets = C3AssetSet.ForActiveGameRoot(process, gameRoot);
            formationTextureFiltering = process.Settings.Current.TextureFiltering;
            process.Install.Overrides.Changed += ApplyAssetOverrides;
            try
            {
                LoadFormationPreview();
            }
            catch (Exception exception)
            {
                DestroyFormationPreview();
                Debug.LogWarning(
                    "C3 formation preview is unavailable: " +
                    exception.Message,
                    parent);
            }

            try
            {
                LoadMoveArrow(gameRoot);
            }
            catch (Exception exception)
            {
                Debug.LogWarning(
                    "C3 move destination marker is unavailable: " +
                    exception.Message,
                    parent);
            }
        }

        public void Update()
        {
            if (contentChanged)
            {
                contentChanged = false;
                RefreshContent();
            }
            RefreshFormationTexturesForAssetOverrides();
            RefreshFormationFilteringForSettings();
            if (formationShown) formationFade = Mathf.Min(1f, formationFade + Time.deltaTime / FormationFadeInSeconds);
            else if (formationInstances[0].Count > 0 && (formationFade -= Time.deltaTime / FormationFadeOutSeconds) <= 0f)
                foreach (List<Matrix4x4> instances in formationInstances) instances.Clear();
            if (formationMaterials != null && formationCell != null)
            {
                for (int i = 0; i < formationMaterials.Length; i++)
                    formationMaterials[i].SetFloat(OpacityId, FormationOpacities[i] * formationFade);
                C3TerrainIndicator.DrawInstances(formationMaterials[0], formationCell, formationInstances[0], receiveShadows: true);
                C3TerrainIndicator.DrawInstances(formationMaterials[1], formationCell, formationInstances[1], receiveShadows: true);
                if (formationDirection != null)
                    C3TerrainIndicator.DrawInstances(formationMaterials[2], formationDirection, formationInstances[2],
                        receiveShadows: true);
            }
            float now = Now;
            if (constructionPreviewObject != null && constructionPreviewObject.activeSelf)
                TintPreview(previewMaterials, constructionPreviewValid, Time.time - constructionPreviewStartedAt);
            for (int index = activeMarkers.Count - 1; index >= 0; index--)
            {
                ActiveMarker marker = activeMarkers[index];
                // The clock is the presented match's: a replay's seek back
                // takes it before the marker was shown.
                if (now >= marker.ShownAt && now < marker.ExpiresAt)
                {
                    continue;
                }

                C3GeneratedObject.Destroy(marker.Root);
                activeMarkers.RemoveAt(index);
            }
        }

        // append adds another group's grid to those shown; the player view
        // keeps the first. arrow: whether this grid draws its facing arrow.
        public void ShowFormation(Vector3 center, int columns, int rows, IReadOnlyList<int> occupiedCells,
            Vector2 direction, float cellWidth, float cellHeight, bool append = false, bool arrow = true)
        {
            if (!append) foreach (List<Matrix4x4> instances in formationInstances) instances.Clear();
            if (formationMaterials == null || columns <= 0 || rows <= 0 || occupiedCells.Count == 0)
            {
                if (append) return;
                ShownFormation = null;
                formationShown = false;
                return;
            }
            if (!formationShown) formationFade = 0f;
            formationShown = true;
            if (!append || ShownFormation == null) ShownFormation = new C3PlayerFormation(center, direction, columns, rows, new float2(cellWidth, cellHeight),
                occupiedCells.ToArray());
            float scale = Mathf.Max(cellWidth, cellHeight);
            if (formationCell == null || scale > formationCellScale)
            {
                C3GeneratedObject.Destroy(formationCell);
                formationCell = C3TerrainIndicator.Quad("C3 Formation Cell", scale);
                formationCellScale = scale;
            }
            formationDirection ??= C3TerrainIndicator.Quad("C3 Formation Direction");
            direction.Normalize();
            Vector2 lateral = new(-direction.y, direction.x);
            Vector2 front = new Vector2(center.x, center.z) + direction * rows * cellHeight * 0.5f;
            Quaternion rotation = Quaternion.LookRotation(new Vector3(-direction.x, 0, -direction.y));
            int first = formationInstances[0].Count;
            for (int cell = 0; cell < columns * rows; cell++)
            {
                Vector2 p = front + lateral * ((cell % columns + 0.5f - columns * 0.5f) * cellWidth)
                    - direction * ((cell / columns + 0.5f) * cellHeight);
                formationInstances[0].Add(Matrix4x4.TRS(new Vector3(p.x, 0, p.y), rotation,
                    new Vector3(cellWidth, 1, cellHeight)));
            }
            foreach (int cell in occupiedCells) formationInstances[1].Add(formationInstances[0][first + cell]);
            if (!arrow) return;
            Vector2 tip = front + direction * 0.5f;
            formationInstances[2].Add(Matrix4x4.TRS(new Vector3(tip.x, 0, tip.y), rotation, new Vector3(1, 1, -1)));
        }

        public void HideFormation()
        {
            ShownFormation = null;
            if (!formationShown) return;
            formationShown = false;
            formationFade = 1f;
        }
        // A script's screen.part("orders", false): no destination arrows show.
        public bool MarkersHidden { get; set; }

        public void ShowDestination(Vector3 position)
        {
            if (markerDefinition == null || markerParts == null || MarkersHidden)
            {
                return;
            }

            C3TerrainIndicator marker = CreateDrapedMarker("C3 Move Arrow", markerDefinition, markerParts, overlay: true);
            marker.Show(new Vector2(position.x, position.z));
            GameObject root = marker.Root;
            MeshRenderer renderer = root.GetComponent<MeshRenderer>();
            renderer.shadowCastingMode = ShadowCastingMode.On;
            renderer.receiveShadows = true;
            // The original plays the arrow once and hides it at its end frame.
            C3ObjectRenderAsset main = markerParts[MainPart(markerDefinition)];
            float now = Now;
            ApplyAnimation(renderer, main, now, speed: -1f);
            float lifetime = main.Animations.Default.FrameCount * main.AnimationIntervalMilliseconds / 1000f;
            activeMarkers.Add(new ActiveMarker(root, now, now + lifetime));
        }

        internal IReadOnlyList<Vector3> ShownRallyPoints { get; private set; } = Array.Empty<Vector3>();

        public void ShowRallyPoints(IReadOnlyList<Vector3> positions)
        {
            ShownRallyPoints = positions.ToArray();
            if (rallyDefinition == null || rallyParts == null) return;
            while (rallyMarkers.Count > positions.Count)
            {
                int last = rallyMarkers.Count - 1;
                rallyMarkers[last].Destroy();
                rallyMarkers.RemoveAt(last);
            }
            for (int index = 0; index < positions.Count; index++)
            {
                if (index == rallyMarkers.Count)
                    rallyMarkers.Add(CreateDrapedMarker("C3 Rally Point", rallyDefinition, rallyParts, overlay: true));
                rallyMarkers[index].Show(new Vector2(positions[index].x, positions[index].z));
            }
        }

        // A moored ferry's landing point: the rally marker draped over the
        // shore.
        public void ShowLandingPoints(IReadOnlyList<Vector2> positions) =>
            ShowPoints(landingMarkers, "C3 Landing Point", positions);

        // The landing spots a move preview's ferries are sent to.
        public void ShowLandingSpots(IReadOnlyList<Vector2> positions) =>
            ShowPoints(landingSpotMarkers, "C3 Landing Spot", positions);

        // The editor's start points (C3EditorObjectTool), drawn as the rally marker.
        // Each in its side's colour: the marker's texture is plain red, so it
        // takes the colour on white (C3MapObject.shader's team colour).
        // The rally marker with the move order's arrows held still around it
        // (StartArrowPose).
        public void ShowStartPoints(IReadOnlyList<(Vector2 At, Color Color)> starts) =>
            ShowColouredPoints(startMarkers, startArrows, "C3 Start Point", "C3 Start Arrow", starts, ref startColor);

        private void ShowColouredPoints(List<C3TerrainIndicator> markers, List<C3TerrainIndicator> arrows, string name,
            string arrowName, IReadOnlyList<(Vector2 At, Color Color)> points, ref MaterialPropertyBlock? colour)
        {
            List<Vector2> at = points.Select(point => point.At).ToList();
            ShowPoints(markers, name, at);
            // The rally marker small, inside the arrows' ring and drawn over them.
            foreach (C3TerrainIndicator marker in markers)
            {
                marker.Root.transform.localScale = new Vector3(.4f, 1f, .4f);
                marker.Root.GetComponent<MeshRenderer>().sortingOrder = 1;
            }
            if (markerDefinition != null && markerParts != null)
                for (int index = 0; index < at.Count; index++)
                {
                    if (index == arrows.Count)
                        arrows.Add(CreateDrapedMarker(arrowName, markerDefinition, markerParts, overlay: true));
                    arrows[index].Show(at[index]);
                }
            for (int index = at.Count; index < arrows.Count; index++) arrows[index].Hide();
            colour ??= new MaterialPropertyBlock();
            for (int index = 0; index < points.Count; index++)
                foreach (List<C3TerrainIndicator> shown in new[] { markers, arrows })
                {
                    if (index >= shown.Count) continue;
                    var renderer = shown[index].Root.GetComponent<MeshRenderer>();
                    renderer.GetPropertyBlock(colour);
                    if (shown == arrows)
                    {
                        C3ObjectAnimationClip clip = markerParts![MainPart(markerDefinition!)].Animations.Default;
                        colour.SetVector("_C3MarkerState",
                            new Vector4(0f, clip.StartFrame + (int)(clip.FrameCount * StartArrowPose), 0f, 1f));
                    }
                    colour.SetTexture("_BaseMap", Texture2D.whiteTexture);
                    colour.SetVector("_TeamColor", points[index].Color);
                    // Unlit, in the side's own colour: light past full washes a blue towards cyan.
                    colour.SetFloat("_NoLighting", 1f);
                    colour.SetFloat("_UseTeamColor", 1f);
                    renderer.SetPropertyBlock(colour);
                }
        }

        private MaterialPropertyBlock? startColor;

        // The editor's cursor (C3EditorObjectTool.Cursor): the rally marker's
        // X, small, unlit in a pale steel blue, which reads on grass and sand
        // without matching a side's colour, the gizmo's or the selection's.
        private C3TerrainIndicator? cursorMarker;
        private MaterialPropertyBlock? cursorColor;
        private static readonly Color CursorTint = new(.72f, .80f, .88f);

        public void ShowCursor(Vector2? at)
        {
            if (at is not { } point || rallyDefinition == null || rallyParts == null)
            {
                cursorMarker?.Hide();
                return;
            }
            cursorMarker ??= CreateDrapedMarker("C3 Editor Cursor", rallyDefinition, rallyParts, overlay: true);
            cursorMarker.Show(point);
            cursorMarker.Root.transform.localScale = new Vector3(.6f, 1f, .6f);
            var renderer = cursorMarker.Root.GetComponent<MeshRenderer>();
            renderer.GetPropertyBlock(cursorColor ??= new MaterialPropertyBlock());
            cursorColor.SetTexture("_BaseMap", Texture2D.whiteTexture);
            cursorColor.SetVector("_TeamColor", CursorTint);
            cursorColor.SetFloat("_NoLighting", 1f);
            cursorColor.SetFloat("_UseTeamColor", 1f);
            renderer.SetPropertyBlock(cursorColor);
        }
        private readonly List<C3TerrainIndicator> startArrows = new();
        // The point of the move order's clip where its four arrows are whole,
        // curving in at the marker.
        private const float StartArrowPose = .37f;

        private void ShowPoints(List<C3TerrainIndicator> markers, string name, IReadOnlyList<Vector2> positions)
        {
            if (rallyDefinition == null || rallyParts == null) return;
            for (int index = 0; index < positions.Count; index++)
            {
                if (index == markers.Count)
                    markers.Add(CreateDrapedMarker(name, rallyDefinition, rallyParts, overlay: true));
                markers[index].Show(positions[index]);
            }

            for (int index = positions.Count; index < markers.Count; index++)
                markers[index].Hide();
        }

        private C3TerrainIndicator CreateDrapedMarker(string name,
            C3ResolvedObject definition, C3ObjectRenderAsset[] parts, bool overlay = false)
        {
            var key = (definition, overlay);
            if (!markerShapes.TryGetValue(key, out var shape))
            {
                shape = CreateMarkerShape(name, definition, parts, overlay);
                markerShapes.Add(key, shape);
            }
            C3TerrainIndicator marker = new(name, parent, shape.Material, shape.Mesh);
            ApplyAnimation(marker.Root.GetComponent<MeshRenderer>(), parts[MainPart(definition)], Now);
            return marker;
        }

        private (Mesh Mesh, Material Material, Texture2D Source) CreateMarkerShape(string name,
            C3ResolvedObject definition, C3ObjectRenderAsset[] parts, bool overlay)
        {
            C3ObjectRenderResources resources = markerResources ??
                throw new InvalidOperationException("move marker resources are unavailable");
            int part = MainPart(definition);
            var model = resources.Parse(definition.Parts[part]);
            Matrix4x4 matrix = parent.localToWorldMatrix * definition.Basis.ModelToWorld(Vector3.zero);
            matrix.SetColumn(3, new Vector4(0, 0, 0, 1));
            Vector3[] positions = new Vector3[model.Vertices.Length];
            for (int i = 0; i < positions.Length; i++) positions[i] = matrix.MultiplyPoint3x4(model.Vertices[i]);
            int[] indices = (int[])model.Indices.Clone();
            if (matrix.determinant < 0)
                for (int i = 0; i < indices.Length; i += 3)
                    (indices[i + 1], indices[i + 2]) = (indices[i + 2], indices[i + 1]);
            // Animated markers can expand far beyond their first pose.
            // The full clip bounds bound every edge, including interpolated
            // poses, without any per-frame CPU skinning or mesh work.
            float animationDiameter = 0;
            if (model.Skinning != null)
            {
                Bounds bounds = model.Skinning.Bounds;
                Vector3 minimum = Vector3.positiveInfinity;
                Vector3 maximum = Vector3.negativeInfinity;
                for (int corner = 0; corner < 8; corner++)
                {
                    Vector3 point = bounds.center + Vector3.Scale(bounds.extents,
                        new Vector3((corner & 1) == 0 ? -1 : 1,
                            (corner & 2) == 0 ? -1 : 1, (corner & 4) == 0 ? -1 : 1));
                    point = matrix.MultiplyPoint3x4(point);
                    minimum = Vector3.Min(minimum, point);
                    maximum = Vector3.Max(maximum, point);
                }
                animationDiameter = new Vector2(maximum.x - minimum.x, maximum.z - minimum.z).magnitude;
            }
            Mesh mesh = C3TerrainIndicator.CreateMesh(name, positions, model.Uvs, indices,
                animationDiameter: animationDiameter);
            Material material = C3GeneratedObject.Mark(new Material(resources.Materials[parts[part].MaterialIndex]));
            C3TerrainIndicator.Enable(material, overlay: overlay);
            material.SetShaderPassEnabled("DepthNormals", false);
            // Only the go-to arrow's renderer casts (ShowDestination).
            material.SetShaderPassEnabled("ShadowCaster", true);
            material.SetFloat("_CastShadows", 1f);
            Texture2D source = C3TerrainIndicator.BindAnimation(material, model, matrix);
            return (mesh, material, source);
        }

        // A content reload replaces the textures the content's materials
        // held and destroys the old ones, so every copy made of a content
        // material is made again: the markers' shapes in place under the
        // markers shown, the previews and ghosts on their next show.
        private void RefreshContent()
        {
            DestroyConstructionPreview();
            foreach (WallGhost? ghost in wallGhosts.Concat(settlingGhosts)) ghost?.Destroy();
            wallGhosts.Clear();
            settlingGhosts.Clear();
            wallPreviewNeedsShow = true;
            DestroyGhostMaterials();
            if (markerShapes.Count == 0) return;
            var replaced = new Dictionary<Material, (Mesh Mesh, Material Material, Texture2D Source)>();
            var staleShapes = new List<(Mesh Mesh, Material Material, Texture2D Source)>();
            foreach (var key in markerShapes.Keys.ToList())
            {
                C3ObjectRenderAsset[] parts = ReferenceEquals(key.Definition, rallyDefinition) ? rallyParts! : markerParts!;
                var stale = markerShapes[key];
                var shape = CreateMarkerShape(stale.Mesh.name, key.Definition, parts, key.Overlay);
                markerShapes[key] = shape;
                replaced.Add(stale.Material, shape);
                staleShapes.Add(stale);
            }
            IEnumerable<GameObject> shown = rallyMarkers.Concat(landingMarkers).Concat(landingSpotMarkers)
                .Concat(startMarkers).Concat(startArrows).Select(marker => marker.Root)
                .Concat(activeMarkers.Select(marker => marker.Root));
            if (cursorMarker != null) shown = shown.Append(cursorMarker.Root);
            foreach (GameObject root in shown)
            {
                MeshRenderer renderer = root.GetComponent<MeshRenderer>();
                if (!replaced.TryGetValue(renderer.sharedMaterial, out var shape)) continue;
                renderer.sharedMaterial = shape.Material;
                root.GetComponent<MeshFilter>().sharedMesh = shape.Mesh;
            }
            foreach (var stale in staleShapes)
            {
                C3GeneratedObject.Destroy(stale.Mesh);
                C3GeneratedObject.Destroy(stale.Material);
                C3GeneratedObject.Destroy(stale.Source);
            }
        }

        private void DestroyGhostMaterials()
        {
            foreach (GhostMaterials materials in ghostMaterials.Values)
            {
                foreach (WallGhost ghost in materials.Idle) ghost.Destroy();
                foreach (ConstructionPreviewMaterial preview in materials.Valid) C3GeneratedObject.Destroy(preview.Material);
                foreach (ConstructionPreviewMaterial preview in materials.Invalid) C3GeneratedObject.Destroy(preview.Material);
            }
            idleGhostCount = 0;
            wallPreviewMaterials.Clear();
            ghostMaterials.Clear();
        }
        private static int MainPart(C3ResolvedObject definition)
        {
            for (int index = 0; index < definition.Parts.Count; index++)
            {
                if (definition.Parts[index].IsMain)
                    return index;
            }

            return 0;
        }

        public void ShowConstructionPreview(
            C3ConstructionDefinition definition,
            Vector3 position,
            bool valid,
            C3ReplicaRenderTemplate? template,
            float facing = 0f)
        {
            ShownPreview = (definition, position, valid, facing);
            if (!string.Equals(
                    constructionPreviewBaseName,
                    definition.ObjectSid,
                    StringComparison.OrdinalIgnoreCase))
            {
                DestroyConstructionPreview();
                constructionPreviewBaseName = definition.ObjectSid;
            }

            if (template != null && !ReferenceEquals(constructionPreview, template))
            {
                DestroyConstructionPreview();
                constructionPreviewBaseName = definition.ObjectSid;
                LoadConstructionPreview(definition, position, template);
            }
            constructionFootprint!.SetActive(constructionPreviewObject == null);
            if (constructionPreviewObject == null)
            {
                PlaceFootprint(constructionFootprint, position, C3BuildingTurn.Turn(definition.Footprint, C3BuildingTurn.Nearest(facing)),
                    valid ? Color.green : Color.red);
                return;
            }

            Matrix4x4 world = Matrix4x4.TRS(
                position,
                Quaternion.AngleAxis(facing, Vector3.up) * constructionPreviewRotation,
                Vector3.one);
            SetLocalMatrix(
                constructionPreviewObject.transform,
                parent.worldToLocalMatrix * world);
            if (constructionPreviewDecalObject != null &&
                constructionPreviewDecal != null)
            {
                (Mesh shape, Material material) = constructionPreviewDecal.Turned(C3BuildingTurn.Nearest(facing));
                constructionPreviewDecalObject.GetComponent<MeshFilter>().sharedMesh = shape;
                constructionPreviewDecalObject.GetComponent<MeshRenderer>().sharedMaterial = material;
                constructionPreviewDecalObject.transform.position = new Vector3(position.x, 0, position.z);
            }
            if (!constructionPreviewObject.activeSelf) constructionPreviewStartedAt = Time.time;
            constructionPreviewValid = valid;
            TintPreview(previewMaterials, valid, Time.time - constructionPreviewStartedAt);
            constructionPreviewObject.SetActive(true);
            constructionPreviewDecalObject?.SetActive(true);
        }

        public void ShowObjectPreview(string sid, Vector3 position, C3ReplicaRenderTemplate? template,
            float facing, Mesh? canopy = null)
        {
            if (template == null) return;
            if (!ReferenceEquals(constructionPreview, template) || previewCanopy != canopy)
            {
                DestroyConstructionPreview();
                LoadConstructionPreview(null, position, template, CutsGround(sid), canopy);
            }
            constructionPreviewBaseName = sid;
            constructionFootprint!.SetActive(false);
            SetLocalMatrix(constructionPreviewObject!.transform,
                parent.worldToLocalMatrix * Matrix4x4.TRS(position,
                    Quaternion.AngleAxis(facing, Vector3.up), Vector3.one));
            if (!constructionPreviewObject.activeSelf) constructionPreviewStartedAt = Time.time;
            TintPreview(previewMaterials, true, Time.time - constructionPreviewStartedAt);
            constructionPreviewObject.SetActive(true);
        }

        // The sites this client placed whose model is not drawn yet, as their
        // outline: a click answers at once even while the model loads.
        public void ShowPendingSites(IReadOnlyList<(Vector3 Position, IReadOnlyList<Unity.Mathematics.int2> Footprint)> sites)
        {
            while (pendingSites.Count < sites.Count) pendingSites.Add(CreateFootprint("C3 Pending Site"));
            for (int i = 0; i < pendingSites.Count; i++)
            {
                pendingSites[i].SetActive(i < sites.Count);
                if (i < sites.Count) PlaceFootprint(pendingSites[i], sites[i].Position, sites[i].Footprint, Color.white);
            }
        }

        // The selection's weapon ranges and the placement ghost's share one
        // zone; it is redrawn only when either changes.
        public void ShowSelectionRanges(IReadOnlyList<C3RangeIndicator> ranges) =>
            ShowRanges(selectionRanges, ranges);

        public void ShowPlacementRanges(IReadOnlyList<C3RangeIndicator> ranges) =>
            ShowRanges(placementRanges, process.Settings.Effective.ShowWeaponRanges ? ranges : Array.Empty<C3RangeIndicator>());

        private void ShowRanges(List<C3RangeIndicator> kept, IReadOnlyList<C3RangeIndicator> ranges)
        {
            if (Same(kept, ranges)) return;
            kept.Clear();
            for (int index = 0; index < ranges.Count; index++) kept.Add(ranges[index]);
            shownRanges.Clear();
            shownRanges.AddRange(selectionRanges);
            shownRanges.AddRange(placementRanges);
            rangeZones.Show(shownRanges);
        }

        private static bool Same(List<C3RangeIndicator> kept, IReadOnlyList<C3RangeIndicator> ranges)
        {
            if (kept.Count != ranges.Count) return false;
            for (int index = 0; index < kept.Count; index++)
                if (!kept[index].Equals(ranges[index])) return false;
            return true;
        }

        private GameObject CreateFootprint(string name)
        {
            GameObject root = new(name);
            root.transform.SetParent(parent, false);
            root.AddComponent<MeshFilter>();
            MeshRenderer renderer = root.AddComponent<MeshRenderer>();
            renderer.sharedMaterial = constructionFootprintMaterial;
            renderer.shadowCastingMode = ShadowCastingMode.Off;
            renderer.receiveShadows = false;
            C3GeneratedObject.MarkHierarchy(root);
            root.SetActive(false);
            return root;
        }

        private void PlaceFootprint(GameObject root, Vector3 position,
            IReadOnlyList<Unity.Mathematics.int2> footprint, Color color)
        {
            int minX = int.MaxValue, minZ = int.MaxValue, maxX = int.MinValue, maxZ = int.MinValue;
            foreach (Unity.Mathematics.int2 cell in footprint)
            {
                minX = Math.Min(minX, cell.x);
                maxX = Math.Max(maxX, cell.x);
                minZ = Math.Min(minZ, cell.y);
                maxZ = Math.Max(maxZ, cell.y);
            }
            Vector4 bounds = new((minX - 0.5f) * C3ConstructionPlacement.NavigationCellSize,
                -(maxZ + 0.5f) * C3ConstructionPlacement.NavigationCellSize,
                (maxX + 0.5f) * C3ConstructionPlacement.NavigationCellSize,
                -(minZ - 0.5f) * C3ConstructionPlacement.NavigationCellSize);
            if (!footprintShapes.TryGetValue(bounds, out Mesh mesh))
            {
                mesh = Outline("C3 Footprint", new Vector3[] { new(bounds.x, 0, bounds.y), new(bounds.z, 0, bounds.y),
                    new(bounds.z, 0, bounds.w), new(bounds.x, 0, bounds.w) });
                footprintShapes.Add(bounds, mesh);
            }
            ShowOutline(root, mesh, new Vector3(position.x, 0, position.z), color);
        }

        private void ShowOutline(GameObject root, Mesh mesh, Vector3 position, Color color)
        {
            root.GetComponent<MeshFilter>().sharedMesh = mesh;
            root.transform.position = position;
            footprintProperties.SetVector("_BaseColor", color);
            root.GetComponent<MeshRenderer>().SetPropertyBlock(footprintProperties);
            root.SetActive(true);
        }

        // A closed line through corners, draped on the ground, width metres wide.
        private static Mesh Outline(string name, IReadOnlyList<Vector3> corners, float width = .12f)
        {
            int count = corners.Count;
            Vector3[] vertices = new Vector3[count * 4];
            Vector2[] uvs = new Vector2[count * 4];
            int[] triangles = new int[count * 6];
            for (int edge = 0; edge < count; edge++)
            {
                Vector3 a = corners[edge], b = corners[(edge + 1) % count];
                Vector3 side = Vector3.Cross((b-a).normalized, Vector3.up) * (width / 2);
                int v = edge * 4;
                vertices[v] = a-side; vertices[v+1] = a+side;
                vertices[v+2] = b-side; vertices[v+3] = b+side;
                int t = edge * 6;
                triangles[t] = v; triangles[t+1] = v+1; triangles[t+2] = v+2;
                triangles[t+3] = v+1; triangles[t+4] = v+3; triangles[t+5] = v+2;
            }
            return C3TerrainIndicator.CreateMesh(name, vertices, uvs, triangles);
        }

        // The editor's selection shape (C3EditorObjectTool): a closed line
        // through these ground points, drawn as a footprint is but about as
        // thin as a unit ring's line, a guide rather than a band.
        private const float SelectionLineWidth = .05f;
        private GameObject? selectionShape;
        private Mesh? selectionShapeMesh;

        public void ShowSelectionShape(IReadOnlyList<Vector2> points, Color color)
        {
            if (points.Count < 2) return;
            selectionShape ??= CreateFootprint("C3 Selection Shape");
            C3GeneratedObject.Destroy(selectionShapeMesh);
            Vector2 origin = points[0];
            selectionShapeMesh = Outline("C3 Selection Shape",
                points.Select(point => new Vector3(point.x - origin.x, 0, point.y - origin.y)).ToArray(), SelectionLineWidth);
            ShowOutline(selectionShape, selectionShapeMesh, new Vector3(origin.x, 0, origin.y), color);
        }

        public void HideSelectionShape() => selectionShape?.SetActive(false);
        // One ghost per laid wall piece in its own colours, pulsing between
        // alpha 0.5 and 0.35 every 0.656 s, with red emission where the piece
        // would not be laid, as the original's construction blink without
        // colour does.
        public void ShowWallPreview(IReadOnlyList<C3WallGhostPiece> pieces)
        {
            ShownPieces = pieces;
            wallPreviewMaterials.Clear();
            wallPreviewParentMatrix = parent.worldToLocalMatrix;
            wallPreviewNeedsShow = false;
            ShowGhosts(wallGhosts, "C3 Wall Preview", pieces);
        }

        internal void PulseWallPreview()
        {
            if (wallPreviewNeedsShow || !wallPreviewParentMatrix.Equals(parent.worldToLocalMatrix))
            {
                ShowWallPreview(ShownPieces);
                return;
            }
            foreach (GhostMaterials materials in wallPreviewMaterials) Pulse(materials);
        }

        // A click or release leaves its ghosts up until the objects show up,
        // so nothing vanishes for the replication delay. Long enough for ping
        // and replication; a refusal drops them at once.
        private const float SettleSeconds = 2f;
        private readonly List<C3WallGhostPiece> settling = new();
        private readonly List<float> settlingUntil = new();
        private List<WallGhost?> settlingGhosts = new();
        public bool IsSettling => settling.Count > 0;
        // Bumps with every click or release that leaves ghosts.
        public int SettleGeneration { get; private set; }

        public void Settle(IReadOnlyList<C3WallGhostPiece> pieces)
        {
            // The released row's ghosts settle in place rather than a second
            // set built for them.
            if (settling.Count == 0)
            {
                (wallGhosts, settlingGhosts) = (settlingGhosts, wallGhosts);
                wallPreviewNeedsShow = true;
            }
            foreach (C3WallGhostPiece piece in pieces)
            {
                if (!piece.Valid) continue;
                settling.Add(piece);
                settlingUntil.Add(Time.time + SettleSeconds);
            }
            SettleGeneration++;
            ShowGhosts(settlingGhosts, "C3 Settling Preview", settling);
        }

        public void UpdateSettling(Func<Vector3, bool> arrived)
        {
            if (settling.Count == 0) return;
            for (int index = settling.Count - 1; index >= 0; index--)
                if (Time.time > settlingUntil[index] || arrived(settling[index].Position))
                {
                    settling.RemoveAt(index);
                    settlingUntil.RemoveAt(index);
                }
            ShowGhosts(settlingGhosts, "C3 Settling Preview", settling);
        }

        public void DropSettling()
        {
            settling.Clear();
            settlingUntil.Clear();
            foreach (WallGhost? ghost in settlingGhosts) ghost?.Root?.SetActive(false);
        }

        private static readonly Unity.Profiling.ProfilerMarker GhostsMarker = new("C3.Placement.ShowGhosts");

        private void ShowGhosts(List<WallGhost?> ghosts, string name, IReadOnlyList<C3WallGhostPiece> pieces)
        {
            using var sample = GhostsMarker.Auto();
            peakPreviewCount = Math.Max(peakPreviewCount, pieces.Count);
            // Return mismatches first so a turn can reuse pieces from either
            // end of the previous run.
            for (int index = 0; index < ghosts.Count; index++)
            {
                WallGhost? ghost = ghosts[index];
                if (ghost == null || index < pieces.Count && ghost.Matches(pieces[index])) continue;
                ReturnGhost(ghost);
                ghosts[index] = null;
            }
            if (ghosts.Count > pieces.Count) ghosts.RemoveRange(pieces.Count, ghosts.Count - pieces.Count);
            Matrix4x4 toLocal = parent.worldToLocalMatrix;
            for (int index = 0; index < pieces.Count; index++)
            {
                C3WallGhostPiece piece = pieces[index];
                if (index == ghosts.Count) ghosts.Add(null);
                if (piece.Template == null) continue;
                WallGhost? ghost = ghosts[index];
                if (ghost == null)
                {
                    GhostMaterials shared = GhostMaterialsOf(piece.Template, piece.Unit, piece.Through,
                        piece.Content is { } content && CutsGround(content.Value[(content.Value.LastIndexOf('/') + 1)..]));
                    ghosts[index] = ghost = RentGhost(shared, name, piece.Template, piece.Unit, piece.Through);
                }

                GhostMaterials materials = ghost.Materials!;
                if (ReferenceEquals(ghosts, wallGhosts)) wallPreviewMaterials.Add(materials);
                Pulse(materials);

                if (ghost.Valid != piece.Valid)
                {
                    List<ConstructionPreviewMaterial> tint = piece.Valid ? materials.Valid : materials.Invalid;
                    for (int part = 0; part < ghost.Renderers.Count; part++)
                        ghost.Renderers[part].sharedMaterial = tint[part].Material;
                    ghost.Valid = piece.Valid;
                }

                if (ghost.Name != name)
                {
                    ghost.Root!.name = name;
                    ghost.Name = name;
                }

                Matrix4x4 pose = toLocal * Matrix4x4.TRS(piece.Position,
                    Quaternion.Euler(0f, piece.Facing, 0f) * (piece.OwnPose ? Quaternion.identity : ghost.Rotation),
                    Vector3.one);
                if (!ghost.Posed || !pose.Equals(ghost.Pose))
                {
                    SetLocalMatrix(ghost.Root!.transform, pose);
                    ghost.Pose = pose;
                    ghost.Posed = true;
                    if (ghost.DecalObject != null && ghost.Decal != null)
                    {
                        (Mesh shape, Material material) = ghost.Decal.Turned(C3BuildingTurn.Nearest(piece.Facing));
                        ghost.DecalObject.GetComponent<MeshFilter>().sharedMesh = shape;
                        ghost.DecalObject.GetComponent<MeshRenderer>().sharedMaterial = material;
                        ghost.DecalObject.transform.SetPositionAndRotation(
                            new Vector3(piece.Position.x, 0f, piece.Position.z), parent.rotation);
                    }
                }

                if (!ghost.Root!.activeSelf) ghost.Root.SetActive(true);
            }
        }

        private WallGhost RentGhost(GhostMaterials materials, string name, C3ReplicaRenderTemplate template, bool unit, bool through)
        {
            if (materials.Idle.TryPop(out WallGhost ghost))
            {
                idleGhostCount--;
                return ghost;
            }

            ghost = new WallGhost { Template = template, Materials = materials, Unit = unit, Through = through,
                Name = name, Valid = true };
            ghost.Root = CreatePreviewObject(name, template, null, out ghost.Rotation, materials.Valid, ghost.Renderers);
            // A building's ghost lies on its decal, as its single preview does.
            if (!unit && !through && template.Decal is C3BuildingDecalTemplate decal)
            {
                ghost.Decal = decal;
                ghost.DecalObject = CreateDecalObject(decal);
                ghost.DecalObject.transform.SetParent(ghost.Root.transform, worldPositionStays: true);
                ghost.DecalObject.SetActive(true);
            }
            return ghost;
        }

        private void ReturnGhost(WallGhost ghost)
        {
            if (idleGhostCount >= 4 * peakPreviewCount)
            {
                ghost.Destroy();
                return;
            }
            ghost.Root!.SetActive(false);
            ghost.Materials!.Idle.Push(ghost);
            idleGhostCount++;
        }

        private void Pulse(GhostMaterials materials)
        {
            if (materials.Opaque || materials.PulsedFrame == Time.frameCount) return;
            materials.PulsedFrame = Time.frameCount;
            // A unit's body is not its model's main part.
            if (materials.Unit)
            {
                TintPreview(materials.Valid, true, Time.time, wholeModel: true);
                TintPreview(materials.Invalid, false, Time.time, wholeModel: true);
                return;
            }
            const float pulseSeconds = 0.525f * 1.25f;
            float phase = Mathf.PingPong(Time.time / pulseSeconds, 1f);
            float alpha = Mathf.Lerp(0.5f, 0.35f, phase);
            PulseGhost(materials.Valid, true, phase, alpha);
            PulseGhost(materials.Invalid, false, phase, alpha);
        }

        private static void PulseGhost(List<ConstructionPreviewMaterial> materials, bool valid, float phase,
            float alpha)
        {
            foreach (ConstructionPreviewMaterial preview in materials)
            {
                Material material = preview.Material;
                if (material.HasProperty(AmbientColorId))
                    material.SetColor(AmbientColorId, WithAlpha(preview.Ambient, alpha));
                if (material.HasProperty(DiffuseColorId))
                    material.SetColor(DiffuseColorId, WithAlpha(preview.Diffuse, alpha));
                // An alpha-clipped part (a field's blades) clips the faded
                // alpha: the cutoff fades with it, so the same texels draw.
                if (material.HasProperty(AlphaCutoffId) && preview.Diffuse.a > 0f)
                    material.SetFloat(AlphaCutoffId, preview.Cutoff * alpha / preview.Diffuse.a);
                if (material.HasProperty(EmissionColorId))
                {
                    material.SetColor(EmissionColorId, valid
                        ? WithAlpha(preview.Emission, alpha)
                        : new Color(Mathf.Lerp(0.8f, 0.6f, phase), 0f, 0f, alpha));
                }
            }
        }

        // The preview materials of each part a ghost draws, as
        // CreatePreviewObject makes them for a single preview.
        private GhostMaterials GhostMaterialsOf(C3ReplicaRenderTemplate template, bool unit, bool through,
            bool cutsGround)
        {
            if (ghostMaterials.TryGetValue((template, unit, through), out GhostMaterials? materials)) return materials;
            materials = new GhostMaterials { Opaque = cutsGround, Unit = unit };
            foreach (C3MapObjectBuilder.PartInstance part in template.Instance.Parts)
            {
                if (part.GatheringToolVariant != C3GatheringToolVariant.None) continue;
                foreach (List<ConstructionPreviewMaterial> set in new[] { materials.Valid, materials.Invalid })
                {
                    Material material = C3GeneratedObject.Mark(new Material(
                        template.Resources.Materials[part.Asset.MaterialIndex]));
                    if (!cutsGround) ConfigurePreviewMaterial(material);
                    if (through) material.SetFloat("_ZTest", (float)CompareFunction.Always);
                    set.Add(new ConstructionPreviewMaterial(material, part.IsMain));
                }
            }
            ghostMaterials.Add((template, unit, through), materials);
            return materials;
        }

        public void HideWallPreview()
        {
            ShownPieces = Array.Empty<C3WallGhostPiece>();
            wallPreviewMaterials.Clear();
            foreach (WallGhost? ghost in wallGhosts) ghost?.Root?.SetActive(false);
        }

        public void HideConstructionPreview()
        {
            ShownPreview = null;
            constructionFootprint?.SetActive(false);
            if (constructionPreviewObject != null)
            {
                constructionPreviewObject.SetActive(false);
            }

            constructionPreviewDecalObject?.SetActive(false);
            ShowPlacementRanges(Array.Empty<C3RangeIndicator>());
        }

        internal static void SetLocalMatrix(
            Transform transform,
            Matrix4x4 matrix)
        {
            Vector3 xAxis = matrix.GetColumn(0);
            Vector3 yAxis = matrix.GetColumn(1);
            Vector3 zAxis = matrix.GetColumn(2);
            Vector3 scale = new(xAxis.magnitude, yAxis.magnitude, zAxis.magnitude);
            if (scale.x <= float.Epsilon ||
                scale.y <= float.Epsilon ||
                scale.z <= float.Epsilon)
            {
                throw new InvalidDataException(
                    "Cossacks object transform has a zero scale");
            }

            if (Vector3.Dot(Vector3.Cross(xAxis, yAxis), zAxis) < 0f)
            {
                scale.x = -scale.x;
                xAxis = -xAxis;
            }

            xAxis.Normalize();
            yAxis.Normalize();
            zAxis.Normalize();
            transform.localPosition = new Vector3(
                matrix.m03,
                matrix.m13,
                matrix.m23);
            transform.localRotation = Quaternion.LookRotation(zAxis, yAxis);
            transform.localScale = scale;
        }

        public void Destroy()
        {
            process.Install.Overrides.Changed -= ApplyAssetOverrides;
            HideFormation();
            foreach (ActiveMarker marker in activeMarkers)
            {
                C3GeneratedObject.Destroy(marker.Root);
            }

            activeMarkers.Clear();
            foreach (C3TerrainIndicator marker in rallyMarkers) marker.Destroy();
            cursorMarker?.Destroy();
            rallyMarkers.Clear();
            foreach (C3TerrainIndicator marker in landingMarkers.Concat(landingSpotMarkers).Concat(startMarkers).Concat(startArrows))
                marker.Destroy();
            landingMarkers.Clear();
            landingSpotMarkers.Clear();
            startMarkers.Clear();
            startArrows.Clear();
            DestroyFormationPreview();
            foreach (var shape in markerShapes.Values)
            {
                C3GeneratedObject.Destroy(shape.Mesh);
                C3GeneratedObject.Destroy(shape.Material);
                C3GeneratedObject.Destroy(shape.Source);
            }
            markerShapes.Clear();
            C3GeneratedObject.Destroy(formationCell);
            C3GeneratedObject.Destroy(formationDirection);
            markerResources?.Destroy();
            markerResources = null;
            markerDefinition = null;
            markerParts = null;
            rallyDefinition = null;
            rallyParts = null;
            DestroyConstructionPreview();
            foreach (WallGhost? ghost in wallGhosts) ghost?.Destroy();
            wallGhosts.Clear();
            foreach (WallGhost? ghost in settlingGhosts) ghost?.Destroy();
            settlingGhosts.Clear();
            DestroyGhostMaterials();
            settling.Clear();
            settlingUntil.Clear();
            foreach (GameObject root in pendingSites) C3GeneratedObject.Destroy(root);
            C3GeneratedObject.Destroy(selectionShape);
            C3GeneratedObject.Destroy(selectionShapeMesh);
            foreach (Mesh mesh in footprintShapes.Values) C3GeneratedObject.Destroy(mesh);
            footprintShapes.Clear();
            rangeZones.Dispose();
            pendingSites.Clear();
            C3GeneratedObject.Destroy(constructionFootprint);
            C3GeneratedObject.Destroy(constructionFootprintMaterial);
            constructionFootprint = null;
            constructionFootprintMaterial = null;

        }

        private void LoadConstructionPreview(
            C3ConstructionDefinition? definition,
            Vector3 position,
            C3ReplicaRenderTemplate template,
            bool cutsGround = false, Mesh? canopy = null)
        {
            using var marker = PreviewMarker.Auto();
            constructionPreview = template;
            previewCanopy = canopy;
            try
            {
                constructionPreviewObject = CreatePreviewObject("C3 Construction Preview",
                    template, previewMaterials, out constructionPreviewRotation, cutsGround: cutsGround, canopy: canopy);
                LoadConstructionPreviewDecal(position);
            }
            catch
            {
                DestroyConstructionPreview();
                throw;
            }
        }

        private void LoadConstructionPreviewDecal(Vector3 position)
        {
            if (constructionPreview?.Decal is not C3BuildingDecalTemplate decal) return;
            constructionPreviewDecal = decal;
            constructionPreviewDecalObject = CreateDecalObject(decal);
            constructionPreviewDecalObject.SetActive(false);
        }

        private GameObject CreateDecalObject(C3BuildingDecalTemplate decal)
        {
            var decalObject = new GameObject("C3 Construction Preview Decal");
            decalObject.transform.SetParent(parent, worldPositionStays: false);
            decalObject.AddComponent<MeshFilter>().sharedMesh = decal.Shape;
            MeshRenderer renderer = decalObject.AddComponent<MeshRenderer>();
            renderer.sharedMaterial = decal.Material;
            renderer.shadowCastingMode = ShadowCastingMode.Off;
            renderer.receiveShadows = false;
            C3GeneratedObject.MarkHierarchy(decalObject);
            return decalObject;
        }

        private static Color WithAlpha(Color color, float alpha) => new(color.r, color.g, color.b, alpha);

        private void TintPreview(List<ConstructionPreviewMaterial> materials, bool valid, float elapsed,
            bool wholeModel = false)
        {
            // The original's construction blink; its loop skips the duplicate
            // final key.
            float legSeconds = 0.525f * 1.25f;
            float speed = matchControl?.Speed ?? C3MatchSpeeds.RealTime;
            if (speed > 0f) legSeconds *= speed;
            float phase = Mathf.PingPong(elapsed / legSeconds, 1f);
            float alpha = Mathf.Lerp(0.5f, valid ? 0.35f : 0.45f, phase);
            foreach (ConstructionPreviewMaterial preview in materials)
            {
                // AlphaChannel changes opacity; bUseColor=False keeps the
                // source material lighting colours, adding emission only when blocked.
                // The original recurses into children with mode 0 (opaque).
                bool tinted = preview.IsMain || wholeModel;
                preview.Material.SetFloat(ObjectOpacityId, tinted ? alpha : 1f);
                if (preview.Material.HasProperty(EmissionColorId))
                    preview.Material.SetColor(EmissionColorId, valid || !tinted ? preview.Emission :
                        new Color(Mathf.Lerp(0.8f, 0.6f, phase), 0f, 0f, preview.Emission.a));
            }
        }

        // shared: a ghost's materials, one per part drawn, instead of its own;
        // renderers collects the parts' renderers. cutsGround: the ghost
        // draws as the placed object does (CutsGround).
        private GameObject CreatePreviewObject(string name, C3ReplicaRenderTemplate template,
            List<ConstructionPreviewMaterial>? materials, out Quaternion rotation,
            List<ConstructionPreviewMaterial>? shared = null, List<MeshRenderer>? renderers = null,
            bool cutsGround = false, Mesh? canopy = null)
        {
            C3MapObjectBuilder.ObjectInstance instance = template.Instance;
            rotation = instance.RootMatrix.rotation;
            GameObject root = new(name);
            root.transform.SetParent(parent, worldPositionStays: false);
            float startTime = Now;
            for (int index = 0; index < instance.Parts.Length; index++)
            {
                C3MapObjectBuilder.PartInstance part = instance.Parts[index];
                // A fresh unit carries nothing: its tool and cargo parts stay
                // hidden until an animation asks for one.
                if (part.GatheringToolVariant != C3GatheringToolVariant.None || (canopy != null && !part.IsMain)) continue;
                GameObject partObject = new($"Part {index}");
                partObject.transform.SetParent(root.transform, worldPositionStays: false);
                SetLocalMatrix(partObject.transform, part.LocalMatrix);
                partObject.AddComponent<MeshFilter>().sharedMesh =
                    canopy != null ? canopy : template.Resources.Meshes[part.Asset.MeshIndex];
                Material material;
                if (shared != null) material = shared[renderers!.Count].Material;
                else
                {
                    material = C3GeneratedObject.Mark(new Material(
                        template.Resources.Materials[part.Asset.MaterialIndex]));
                    if (!cutsGround) ConfigurePreviewMaterial(material);
                    materials!.Add(new ConstructionPreviewMaterial(material, part.IsMain));
                }
                MeshRenderer renderer = partObject.AddComponent<MeshRenderer>();
                renderer.sharedMaterial = material;
                renderer.shadowCastingMode = ShadowCastingMode.Off;
                renderer.receiveShadows = false;
                ApplyAnimation(renderer, part.Asset, startTime);
                renderers?.Add(renderer);
            }

            C3GeneratedObject.MarkHierarchy(root);
            root.SetActive(false);
            return root;
        }

        // A deposit's ghost cuts its terrain hole as the placed deposit does
        // (C3DepositTerrainSystem). Its model is what fills the hole, so it
        // draws opaque: a faded one shows what lies under the terrain.
        private bool CutsGround(string? model) =>
            model != null && visualResolver.Scenery.DepositKind(model) != 0;

        private static void ConfigurePreviewMaterial(Material material)
        {
            material.name += " (Construction Preview)";
            material.SetOverrideTag("RenderType", "Transparent");
            material.SetFloat(SourceBlendId, (float)BlendMode.SrcAlpha);
            material.SetFloat(
                DestinationBlendId,
                (float)BlendMode.OneMinusSrcAlpha);
            material.SetFloat(ZWriteId, 1f);
            // Alpha-clipped cards (a field's wheat) are two-sided; culling
            // their backs drops half of them.
            if (material.GetFloat("_AlphaClip") < 0.5f) material.SetFloat("_Cull", (float)CullMode.Back);
            material.renderQueue = (int)RenderQueue.Transparent;
            material.SetShaderPassEnabled("DepthNormals", false);
            material.SetShaderPassEnabled("ShadowCaster", false);
        }

        private void DestroyConstructionPreview()
        {
            if (constructionPreviewDecalObject != null)
            {
                C3GeneratedObject.Destroy(constructionPreviewDecalObject);
                constructionPreviewDecalObject = null;
            }

            constructionPreviewDecal = null;
            if (constructionPreviewObject != null)
            {
                C3GeneratedObject.Destroy(constructionPreviewObject);
                constructionPreviewObject = null;
            }

            foreach (ConstructionPreviewMaterial preview in previewMaterials)
            {
                C3GeneratedObject.Destroy(preview.Material);
            }

            previewMaterials.Clear();
            previewCanopy = null;
            constructionPreview = null;
            constructionPreviewBaseName = null;
            constructionPreviewRotation = Quaternion.identity;
        }

        private void LoadFormationPreview()
        {
            Shader shader = Shader.Find("C3/Formation Preview");
            if (shader == null)
            {
                throw new InvalidOperationException(
                    "The C3 formation-preview shader is not available");
            }

            formationTextures = new Texture2D[3];
            formationTextures[0] = LoadFormationTexture(
                formationAssets,
                "formation square");
            formationTextures[1] = LoadFormationTexture(
                formationAssets,
                "formation arrow");
            formationTextures[2] = LoadFormationTexture(
                formationAssets,
                "formation move arrow");
            formationMaterials = new Material[3];
            formationMaterials[0] = CreateFormationMaterial(
                shader,
                "C3 Formation Square",
                formationTextures[0],
                FormationOpacities[0],
                0);
            formationMaterials[1] = CreateFormationMaterial(
                shader,
                "C3 Formation Unit Arrow",
                formationTextures[1],
                FormationOpacities[1],
                1);
            formationMaterials[2] = CreateFormationMaterial(
                shader,
                "C3 Formation Direction Arrow",
                formationTextures[2],
                FormationOpacities[2],
                2);
        }

        private void LoadMoveArrow(string gameRoot)
        {
            Shader objectShader = C3MapObjectBuilder.ResolveShader(null);
            markerResources = new C3ObjectRenderResources(
                process,
                gameRoot,
                objectShader,
                new[] { Color.white });
            try
            {
                C3Assets.C3AssetSet assets = C3Assets.C3AssetSet.ForGameRoot(gameRoot);
                markerDefinition = visualResolver.Resolve(
                    C3MapObjectKind.Miscellaneous,
                    assets.NamedValue("move arrow"));
                markerParts = new C3ObjectRenderAsset[
                    markerDefinition.Parts.Count];
                for (int index = 0; index < markerParts.Length; index++)
                {
                    markerParts[index] = markerResources.Resolve(
                        markerDefinition.Parts[index],
                        playerIndex: 0);
                }

                rallyDefinition = visualResolver.Resolve(C3MapObjectKind.Miscellaneous, assets.NamedValue("rally point"));
                rallyParts = new C3ObjectRenderAsset[rallyDefinition.Parts.Count];
                for (int index = 0; index < rallyParts.Length; index++)
                    rallyParts[index] = markerResources.Resolve(rallyDefinition.Parts[index], playerIndex: 0);

                markerResources.MarkGenerated();
            }
            catch
            {
                markerResources.Destroy();
                markerResources = null;
                throw;
            }
        }

        private void DestroyFormationPreview()
        {
            if (formationMaterials != null)
            {
                foreach (Material material in formationMaterials)
                {
                    C3GeneratedObject.Destroy(material);
                }
            }

            if (formationTextures != null)
            {
                foreach (Texture2D texture in formationTextures)
                {
                    C3GeneratedObject.Destroy(texture);
                }
            }

            formationMaterials = null;
            formationTextures = null;
        }

        private void RefreshFormationTexturesForAssetOverrides()
        {
            if (!formationAssetsChanged)
            {
                return;
            }

            Texture2D[]? activeTextures = formationTextures;
            Material[]? activeMaterials = formationMaterials;
            if (activeTextures == null || activeMaterials == null)
            {
                formationAssets = C3AssetSet.ForActiveGameRoot(process, gameRoot);
                formationAssetsChanged = false;
                return;
            }

            C3AssetSet activeAssets =
                C3AssetSet.ForActiveGameRoot(process, gameRoot);
            Texture2D[] replacements = new Texture2D[activeTextures.Length];
            try
            {
                replacements[0] = LoadFormationTexture(
                    activeAssets,
                    "formation square");
                replacements[1] = LoadFormationTexture(
                    activeAssets,
                    "formation arrow");
                replacements[2] = LoadFormationTexture(
                    activeAssets,
                    "formation move arrow");
                for (int index = 0; index < activeMaterials.Length; index++)
                {
                    activeMaterials[index].SetTexture(
                        BaseMapId,
                        replacements[index]);
                }

                formationTextures = replacements;
                formationAssets = activeAssets;
                formationAssetsChanged = false;
                foreach (Texture2D texture in activeTextures)
                {
                    C3GeneratedObject.Destroy(texture);
                }
            }
            catch (Exception exception)
            {
                foreach (Texture2D? texture in replacements)
                {
                    if (texture != null)
                    {
                        C3GeneratedObject.Destroy(texture);
                    }
                }

                Debug.LogWarning(
                    "C3 formation preview textures could not be refreshed: " +
                    exception.Message,
                    parent);
                formationAssets = activeAssets;
                formationAssetsChanged = false;
            }
        }

        private void RefreshFormationFilteringForSettings()
        {
            C3TextureFiltering filtering = process.Settings.Current.TextureFiltering;
            if (filtering == formationTextureFiltering)
            {
                return;
            }

            if (formationTextures != null)
            {
                foreach (Texture2D texture in formationTextures)
                {
                    process.Graphics.ApplyTextureFiltering(texture);
                }
            }

            formationTextureFiltering = filtering;
        }

        // The content's own holders reload on the same notification, in
        // an order this cannot rely on: the copies are made again on the
        // next Update, from what they reloaded.
        private void ApplyAssetOverrides()
        {
            contentChanged = true;
            formationAssetsChanged = formationAssets.HasAssetChanges(process);
        }

        private Texture2D LoadFormationTexture(
            C3AssetSet assets,
            string name)
        {
            return C3GeneratedObject.Mark(C3ObjectTextureReader.Read(
                process.Settings.Current,
                assets.Named(name),
                TextureWrapMode.Clamp,
                FilterMode.Bilinear,
                ignoreDetailLevel: true));
        }

        private static Material CreateFormationMaterial(
            Shader shader,
            string name,
            Texture texture,
            float opacity,
            int order)
        {
            Material material = C3GeneratedObject.Mark(new Material(shader)
            {
                name = name
            });
            material.SetTexture(BaseMapId, texture);
            material.SetFloat(OpacityId, opacity);
            C3TerrainIndicator.Enable(material, overlay: true);
            material.renderQueue += order;
            return material;
        }

        internal static void ApplyAnimation(
            Renderer renderer,
            C3ObjectRenderAsset asset,
            float startTime,
            float speed = 1f)
        {
            MaterialPropertyBlock block = new();
            C3ObjectAnimationClip animation = asset.Animations.Default;
            Vector4 state = new(
                startTime,
                animation.StartFrame,
                speed,
                animation.FrameCount);
            if (renderer.sharedMaterial.HasProperty("_C3MarkerSource") && renderer.sharedMaterial.GetFloat("_C3MarkerSource") > 0.5f)
                block.SetVector("_C3MarkerState", state);
            else
            {
                block.SetVector(AnimationStateId, state);
                block.SetVector(AnimationBlendSourceId, state);
                block.SetVector(AnimationTransitionId, Vector4.zero);
            }
            renderer.SetPropertyBlock(block);
        }

        private readonly struct ActiveMarker
        {
            public ActiveMarker(GameObject root, float shownAt, float expiresAt)
            {
                Root = root;
                ShownAt = shownAt;
                ExpiresAt = expiresAt;
            }

            public GameObject Root { get; }
            public float ShownAt { get; }
            public float ExpiresAt { get; }
        }

        private sealed class WallGhost
        {
            public readonly List<MeshRenderer> Renderers = new();
            public C3ReplicaRenderTemplate? Template;
            public GhostMaterials? Materials;
            public bool Unit;
            public bool Through;
            public GameObject? Root;
            public C3BuildingDecalTemplate? Decal;
            public GameObject? DecalObject;
            public Quaternion Rotation;
            public string? Name;
            public bool Valid;
            public Matrix4x4 Pose;
            public bool Posed;

            public bool Matches(C3WallGhostPiece piece) =>
                ReferenceEquals(Template, piece.Template) && Unit == piece.Unit && Through == piece.Through;

            public void Destroy()
            {
                C3GeneratedObject.Destroy(Root);
                Renderers.Clear();
                Root = null;
                Decal = null;
                DecalObject = null;
                Template = null;
                Materials = null;
                Posed = false;
            }
        }

        private sealed class GhostMaterials
        {
            public readonly List<ConstructionPreviewMaterial> Valid = new();
            public readonly List<ConstructionPreviewMaterial> Invalid = new();
            public readonly Stack<WallGhost> Idle = new();
            public bool Unit;
            public int PulsedFrame = -1;
            // A ghost that cuts the ground draws as placed, unpulsed.
            public bool Opaque;
        }

        private readonly struct ConstructionPreviewMaterial
        {
            public ConstructionPreviewMaterial(Material material, bool isMain)
            {
                Material = material;
                IsMain = isMain;
                Ambient = material.HasProperty(AmbientColorId)
                    ? material.GetColor(AmbientColorId)
                    : Color.white;
                Diffuse = material.HasProperty(DiffuseColorId)
                    ? material.GetColor(DiffuseColorId)
                    : Color.white;
                Emission = material.HasProperty(EmissionColorId)
                    ? material.GetColor(EmissionColorId)
                    : Color.black;
                Cutoff = material.HasProperty(AlphaCutoffId) ? material.GetFloat(AlphaCutoffId) : 0f;
            }

            public Material Material { get; }
            public bool IsMain { get; }
            public Color Ambient { get; }
            public Color Diffuse { get; }
            public Color Emission { get; }
            public float Cutoff { get; }
        }
    }
}
