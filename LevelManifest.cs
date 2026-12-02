using CUE4Parse_Conversion.Landscape;
using CUE4Parse.UE4.Assets;
using CUE4Parse.UE4.Assets.Exports;
using CUE4Parse.UE4.Assets.Exports.Actor;
using CUE4Parse.UE4.Assets.Exports.Component;
using CUE4Parse.UE4.Assets.Exports.Component.Landscape;
using CUE4Parse.UE4.Assets.Exports.Component.SplineMesh;
using CUE4Parse.UE4.Assets.Exports.Component.StaticMesh;
using CUE4Parse.UE4.Objects.Core.Math;
using CUE4Parse.UE4.Objects.UObject;
using Newtonsoft.Json;

namespace GolfzonExport;

/// <summary>
/// Writes a level's *scene* - what is placed where - as JSON, which is the one thing every other
/// export type in this tool does not capture.
///
/// The rest of the pipeline extracts assets: meshes, textures, audio, the landscape heightfield. All of
/// it lands at the origin with no record of placement, so on its own it cannot rebuild a level. A census
/// of ScreenGolf's Practice_park1 shows what that leaves on the floor: 183 StaticMeshActors, 3,474
/// SplineMeshComponents (on a golf course: cart paths, fairway edging, fences - a large share of the
/// visible detail), plus the single-instance lighting and atmosphere actors that decide what the whole
/// scene looks like. None of that is geometry to convert; it is transforms and property values, and it
/// only makes sense as data.
///
/// The output is deliberately a manifest rather than an Unreal-native format (.t3d, or cooked assets
/// copied into a project). Cooked .uasset files cannot be opened in the editor - cooking strips the
/// editor-only data the import pipeline needs - so a new project has to re-import assets from the
/// interchange files this tool already writes, which means every asset reference here has to survive
/// being re-pointed at a re-imported asset. A manifest can say both things at once: the original
/// package path (identity) and the file we exported for it (where to import from).
/// </summary>
public static class LevelManifest
{
    /// <summary>
    /// Exports whose class names are realized but never contribute to the scene description, skipped so
    /// one .umap does not cost a full deserialization of every export it holds.
    ///
    /// The landscape entries are the expensive ones and the reason this list exists at all: on
    /// Practice_park1 the LandscapeComponent / collision / per-component material-instance exports alone
    /// are ~3,100 of ~8,000, and the landscape's real geometry is already handled properly by
    /// `--types landscape`, so realizing them here would be pure cost.
    ///
    /// LandscapeSplineSegment / LandscapeSplineControlPoint are skipped for a different reason: they are
    /// the editor-side definition a spline is *regenerated* from, while the SplineMeshComponents this
    /// does capture are the already-generated visible result. Reconstructing from the components is both
    /// simpler and closer to what the level actually renders.
    /// </summary>
    private static readonly HashSet<string> SkipClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "LandscapeComponent", "LandscapeHeightfieldCollisionComponent", "LandscapeMaterialInstanceConstant",
        "LandscapeSplineSegment", "LandscapeSplineControlPoint", "LandscapeSplinesComponent",
        "Texture2D", "Model", "MaterialInstanceDynamic", "NavigationSystemModuleConfig",
    };

    /// <summary>
    /// Scene components that <see cref="OtherComponents"/> deliberately does not capture: either they hold
    /// nothing but a transform (a bare SceneComponent is a Blueprint's attach point) or they are editor
    /// gizmos that never render in a shipped build. Without this the section is 1,100 rows of nothing on a
    /// course whose interesting classes number a few dozen.
    /// </summary>
    private static readonly HashSet<string> UninterestingComponents = new(StringComparer.OrdinalIgnoreCase)
    {
        "SceneComponent", "ArrowComponent", "BillboardComponent", "DrawSphereComponent",
        "TextRenderComponent",
    };

    private sealed class Vec
    {
        public double X { get; init; }
        public double Y { get; init; }
        public double Z { get; init; }
        public static Vec From(FVector v) => new() { X = v.X, Y = v.Y, Z = v.Z };
    }

    private sealed class Transform
    {
        public required Vec Location { get; init; }
        /// <summary>Quaternion (x,y,z,w). Primary, because it has no axis-order ambiguity to get wrong
        /// on the way into Unreal; <see cref="RotationEuler"/> is derived and for humans reading the
        /// file.</summary>
        public required double[] Rotation { get; init; }
        /// <summary>Unreal's own Pitch/Yaw/Roll, in degrees.</summary>
        public required Vec RotationEuler { get; init; }
        public required Vec Scale { get; init; }

        public static Transform From(FTransform t)
        {
            var e = t.Rotation.Rotator();
            return new Transform
            {
                Location = Vec.From(t.Translation),
                Rotation = [t.Rotation.X, t.Rotation.Y, t.Rotation.Z, t.Rotation.W],
                RotationEuler = new Vec { X = e.Pitch, Y = e.Yaw, Z = e.Roll },
                Scale = Vec.From(t.Scale3D),
            };
        }
    }

    private sealed class AssetRef
    {
        /// <summary>Mount path without extension - the asset's identity in the original game.</summary>
        public required string Package { get; init; }
        public required string ObjectName { get; init; }
        /// <summary>Where this tool's own export of that asset is expected to land, relative to the
        /// stage's output root. Derived from the package path, which is exactly how the mesh/texture
        /// exporters name their files, so the importer can resolve it without a second index.</summary>
        public string? File { get; init; }
    }

    private sealed class SplineParams
    {
        public required Vec StartPos { get; init; }
        public required Vec StartTangent { get; init; }
        public required double[] StartScale { get; init; }
        public required double[] StartOffset { get; init; }
        public required double StartRoll { get; init; }
        public required Vec EndPos { get; init; }
        public required Vec EndTangent { get; init; }
        public required double[] EndScale { get; init; }
        public required double[] EndOffset { get; init; }
        public required double EndRoll { get; init; }
    }

    /// <summary>
    /// The path prefix the landscape stage writes a Landscape's chunk files under, relative to that
    /// stage's own output root - i.e. <c>&lt;prefix&gt;_chunk000of015.glb</c> and a
    /// <c>&lt;prefix&gt;_chunk000of015/</c> folder of weightmap PNGs beside it.
    ///
    /// Shared with <c>Program.ExportLandscapeChunked</c>, which is what actually names those files:
    /// duplicating the derivation would mean the manifest could quietly start pointing at paths the
    /// exporter no longer writes. The chunk *count* deliberately is not part of this - it depends on the
    /// --landscape-chunk value the landscape stage ran with, which the level stage has no way to know, so
    /// consumers glob for the suffix instead of predicting it.
    /// </summary>
    public static string ChunkPathPrefix(ALandscapeProxy landscape)
    {
        var ownerName = landscape.Owner?.Name ?? landscape.GetPathName();
        var fixedName = landscape.Owner?.Provider?.FixPath(ownerName) ?? ownerName;
        var packagePath = fixedName.Contains('.') ? fixedName[..fixedName.LastIndexOf('.')] : fixedName;
        return LandscapeExporter.GetExportSavePath(packagePath, landscape.Name);
    }

    /// <summary>
    /// The landscape-wide quad-space rectangle its chunk meshes' UV0 spans, or null when no component
    /// resolves.
    ///
    /// Worth recording because of an asymmetry that is invisible from the chunk files themselves:
    /// MeshConverter writes UV0 as <c>vertX * scaleFactor + SectionBaseX</c> - absolute quad coordinates,
    /// shared by every chunk of the same landscape - while UV1 is normalised 0-1 against only the
    /// *batch* ExportLandscapeChunked handed that call, so UV1 means something different in every chunk.
    /// UV0 is therefore the only channel an importer can use to address the landscape as a whole, and it
    /// needs this rectangle to turn it into 0-1: <c>(uv0 - min) / (max - min + 1)</c>. That is what lets a
    /// course-wide baked texture (the game's real terrain colour, exported by the texture pass as
    /// <c>T_&lt;map&gt;_BaseTexture</c>) be wired onto chunks that each know nothing of their neighbours.
    ///
    /// Deliberately the same min/max walk the exporter does, over the same components in the same order,
    /// so the numbers agree by construction rather than by coincidence.
    /// </summary>
    private static object? QuadExtent(ALandscapeProxy landscape)
    {
        int minX = int.MaxValue, minY = int.MaxValue, maxX = int.MinValue, maxY = int.MinValue;
        foreach (var componentRef in landscape.LandscapeComponents)
        {
            var component = componentRef.Load<ULandscapeComponent>();
            component?.GetComponentExtent(ref minX, ref minY, ref maxX, ref maxY);
        }
        if (minX == int.MaxValue) return null;
        return new
        {
            MinX = minX,
            MinY = minY,
            MaxX = maxX,
            MaxY = maxY,
            Width = maxX - minX + 1,
            Height = maxY - minY + 1,
        };
    }

    /// <summary>
    /// Builds the manifest and writes it as JSON. Returns false when the package holds no level at all,
    /// so the caller can report it the same way an ordinary "nothing of the selected types" skip is.
    /// </summary>
    public static bool TryWrite(IPackage package, string path, string meshExtension,
                               DirectoryInfo baseDir, out string savedPath, Action<string>? note = null)
    {
        savedPath = "";
        if (package is not Package legacy) return false;

        var staticMeshes = new List<object>();
        var splineMeshes = new List<object>();
        // Instanced (foliage/HISM) components: one entry per component, carrying all of its instances.
        var instancedMeshes = new List<object>();
        var instanceTotal = 0;
        var environment = new List<object>();
        var decals = new List<object>();
        var landscapes = new List<object>();
        var blueprints = new List<object>();
        // Scene components with no typed handler - see the USceneComponent case for why they are kept.
        var otherComponents = new List<object>();
        var unresolved = new List<object>();
        var classTally = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        // Actor labels live on the actor, but the transform and the mesh reference live on its
        // component, so the two have to be paired up. Walking components and asking for their owning
        // actor is the direction that works: AttachParent/Outer chains lead component -> actor, and an
        // actor's own component list is not reliably present in cooked data.
        var labelByComponent = new Dictionary<UObject, AActor>();
        var actors = new List<AActor>();

        for (var i = 0; i < legacy.ExportMap.Length; i++)
        {
            var className = legacy.ExportMap[i].ClassIndex.Name;
            classTally[className] = classTally.GetValueOrDefault(className) + 1;
            if (SkipClasses.Contains(className)) continue;

            UObject export;
            try
            {
                export = legacy.ExportsLazy[i].Value;
            }
            catch (Exception e)
            {
                unresolved.Add(new { Name = legacy.ExportMap[i].ObjectName.Text, Class = className, Error = Describe(e) });
                continue;
            }

            if (export is AActor actor) actors.Add(actor);
        }

        foreach (var actor in actors)
        {
            var root = actor.GetOrDefault<FPackageIndex?>("RootComponent")?.Load<USceneComponent>();
            if (root != null) labelByComponent[root] = actor;
        }

        // Second pass over the realized exports: components carry the placement, so they are what
        // actually produces manifest entries.
        for (var i = 0; i < legacy.ExportMap.Length; i++)
        {
            var className = legacy.ExportMap[i].ClassIndex.Name;
            if (SkipClasses.Contains(className)) continue;

            UObject export;
            try { export = legacy.ExportsLazy[i].Value; }
            catch { continue; }

            switch (export)
            {
                // Order matters: USplineMeshComponent derives from UStaticMeshComponent, so it has to be
                // tested first or every spline mesh would be recorded as an ordinary static mesh and
                // lose the spline deformation that is the whole point of it.
                case USplineMeshComponent spline:
                {
                    var meshRef = MakeAssetRef(spline.GetStaticMesh(), meshExtension);
                    if (meshRef == null) { unresolved.Add(new { Name = spline.Name, Class = className, Reason = "no static mesh" }); break; }
                    var p = spline.SplineParams;
                    splineMeshes.Add(new
                    {
                        Name = spline.Name,
                        Mesh = meshRef,
                        Transform = Transform.From(spline.GetAbsoluteTransform()),
                        ForwardAxis = spline.ForwardAxis.ToString(),
                        SplineUpDir = Vec.From(spline.SplineUpDir),
                        SplineBoundaryMin = spline.SplineBoundaryMin,
                        SplineBoundaryMax = spline.SplineBoundaryMax,
                        Spline = new SplineParams
                        {
                            StartPos = Vec.From(p.StartPos),
                            StartTangent = Vec.From(p.StartTangent),
                            StartScale = [p.StartScale.X, p.StartScale.Y],
                            StartOffset = [p.StartOffset.X, p.StartOffset.Y],
                            StartRoll = p.StartRoll,
                            EndPos = Vec.From(p.EndPos),
                            EndTangent = Vec.From(p.EndTangent),
                            EndScale = [p.EndScale.X, p.EndScale.Y],
                            EndOffset = [p.EndOffset.X, p.EndOffset.Y],
                            EndRoll = p.EndRoll,
                        },
                    });
                    break;
                }

                // Order matters here for the same reason as the spline case above, and it matters more:
                // UInstancedStaticMeshComponent also derives from UStaticMeshComponent, but it keeps its
                // placements in PerInstanceSMData rather than in its own transform. Handled as an
                // ordinary static mesh it yields exactly ONE placement for what is usually thousands of
                // instances - which is precisely why an extracted course arrived with terrain and
                // buildings but no trees and no grass: painted foliage is all HISM components.
                case UInstancedStaticMeshComponent ism:
                {
                    // GetInstances walks the Template chain, so instances that live on the archetype
                    // rather than on this component are still found - but only when CUE4Parse managed to
                    // set Template at all. See LoadTemplate: for a Blueprint-placed component it usually
                    // did not, and then both the mesh and the instance array are sitting on a template
                    // this component does not know it has.
                    var instances = ism.GetInstances();
                    var instancedMeshRef = MakeAssetRef(ism.GetStaticMesh(), meshExtension);
                    var ismTemplateNote = ism.Template != null ? "template already linked" : null;
                    if (instancedMeshRef == null || instances.Length == 0)
                    {
                        var template = LoadTemplate(legacy, legacy.ExportMap[i].TemplateIndex, out var how);
                        ismTemplateNote = how;
                        if (template is UInstancedStaticMeshComponent templateIsm)
                        {
                            instancedMeshRef ??= MakeAssetRef(templateIsm.GetStaticMesh(), meshExtension);
                            if (instances.Length == 0) instances = templateIsm.GetInstances();
                        }
                        else if (template is UStaticMeshComponent templateSmc)
                        {
                            instancedMeshRef ??= MakeAssetRef(templateSmc.GetStaticMesh(), meshExtension);
                        }
                    }
                    if (instancedMeshRef == null)
                    {
                        // The instance count goes in the note: "no static mesh" on a component that
                        // would have placed 3,000 things is a very different loss from one that would
                        // have placed none, and the manifest is the only place that is visible.
                        unresolved.Add(new
                        {
                            Name = ism.Name, Class = className,
                            Reason = "no static mesh", InstanceCount = instances.Length,
                            // Which link broke, and whose component this was: without these two the only
                            // thing a missing forest tells you is that it is missing.
                            Template = ismTemplateNote,
                            Outer = OuterPath(legacy, i),
                        });
                        break;
                    }
                    // No instance data: fall through to the ordinary static-mesh path rather than
                    // dropping the component. Cooked ISMs do not always carry PerInstanceSMData - the
                    // deserializer skips it entirely on some paths and the instances live in render data
                    // that is not recoverable - and treating that as "nothing to place" silently lost 24
                    // placements on Aberdeen_in_02 that the old code did emit. One mesh at the
                    // component's own transform is what this used to do; it is not right, but it is a
                    // great deal better than an empty space, and the manifest says which entries they
                    // are so nobody mistakes them for real instancing.
                    if (instances.Length == 0)
                    {
                        labelByComponent.TryGetValue(ism, out var fallbackOwner);
                        staticMeshes.Add(new
                        {
                            Name = fallbackOwner?.Name ?? ism.Name,
                            Label = fallbackOwner?.ActorLabel,
                            ActorClass = fallbackOwner?.ExportType ?? className,
                            ComponentName = ism.Name,
                            Mesh = instancedMeshRef,
                            Transform = Transform.From(ism.GetAbsoluteTransform()),
                            Materials = OverrideMaterials(ism),
                            InstancedWithoutInstanceData = true,
                        });
                        break;
                    }

                    labelByComponent.TryGetValue(ism, out var instancedOwner);
                    instancedMeshes.Add(new
                    {
                        Name = instancedOwner?.Name ?? ism.Name,
                        Label = instancedOwner?.ActorLabel,
                        ActorClass = instancedOwner?.ExportType ?? className,
                        ComponentName = ism.Name,
                        Mesh = instancedMeshRef,
                        // The component's own placement. Instances stay in COMPONENT space, exactly as
                        // the game stores them, so the importer spawns one actor at this transform and
                        // adds each instance with world_space=False - nobody has to redo the
                        // multiplication, and nobody can get it subtly wrong.
                        Transform = Transform.From(ism.GetAbsoluteTransform()),
                        InstanceCount = instances.Length,
                        Instances = instances.Select(x => Transform.From(x.TransformData)).ToList(),
                        Materials = OverrideMaterials(ism),
                    });
                    instanceTotal += instances.Length;
                    break;
                }

                case UStaticMeshComponent smc:
                {
                    var meshRef = MakeAssetRef(smc.GetStaticMesh(), meshExtension);
                    string? smcTemplateNote = null;
                    if (meshRef == null)
                    {
                        // Same Blueprint-template hole as the instanced case above.
                        var template = LoadTemplate(legacy, legacy.ExportMap[i].TemplateIndex, out var how);
                        smcTemplateNote = how;
                        if (template is UStaticMeshComponent templateSmc)
                            meshRef = MakeAssetRef(templateSmc.GetStaticMesh(), meshExtension);
                    }
                    if (meshRef == null)
                    {
                        unresolved.Add(new
                        {
                            Name = smc.Name, Class = className, Reason = "no static mesh",
                            Template = smcTemplateNote, Outer = OuterPath(legacy, i),
                        });
                        break;
                    }
                    labelByComponent.TryGetValue(smc, out var owner);
                    staticMeshes.Add(new
                    {
                        Name = owner?.Name ?? smc.Name,
                        Label = owner?.ActorLabel,
                        ActorClass = owner?.ExportType ?? className,
                        ComponentName = smc.Name,
                        Mesh = meshRef,
                        Transform = Transform.From(smc.GetAbsoluteTransform()),
                        Materials = OverrideMaterials(smc),
                    });
                    break;
                }

                case UDecalComponent decal:
                {
                    labelByComponent.TryGetValue(decal, out var owner);
                    decals.Add(new
                    {
                        Name = owner?.Name ?? decal.Name,
                        Label = owner?.ActorLabel,
                        Transform = Transform.From(decal.GetAbsoluteTransform()),
                        Material = MakeAssetRef(decal.GetOrDefault<FPackageIndex?>("DecalMaterial"), null),
                        DecalSize = decal.TryGetValue(out FVector size, "DecalSize") ? Vec.From(size) : null,
                        SortOrder = decal.GetOrDefault<int>("SortOrder"),
                    });
                    break;
                }

                // Everything else that is a scene component, as transform-plus-properties.
                //
                // This exists because the classes that matter most on this game have no typed handler and
                // never will: GZMassiveGrassComponent and GZDeferredRoad generate their geometry at load
                // time, so there is no mesh to reference and nothing for a case above to match - and a
                // switch on type means they were previously dropped without ever being counted. Their
                // *inputs* are ordinary serialized properties though (a grass component's mesh list and
                // densities, a spline's SplineCurves control points), and those reconstruct the content
                // even when the output cannot be extracted.
                //
                // Deliberately generic rather than a case per GZ class: the point is that an unrecognised
                // component ends up in the manifest as data instead of vanishing, whatever the game calls
                // it. SplineComponent lands here too, which is where the 934 cart paths come from.
                case USceneComponent scene when !UninterestingComponents.Contains(className):
                {
                    labelByComponent.TryGetValue(scene, out var owner);
                    otherComponents.Add(new
                    {
                        Name = scene.Name,
                        Class = className,
                        Owner = owner?.Name ?? OuterPath(legacy, i),
                        OwnerClass = owner?.ExportType,
                        Transform = Transform.From(scene.GetAbsoluteTransform()),
                        Note = "no typed handler - properties captured verbatim so the content can be rebuilt by hand",
                        Properties = RawProperties(scene),
                    });
                    break;
                }
            }
        }

        // Lighting and atmosphere are one instance each, so rather than hand-pick properties (and
        // silently drop whichever ones this particular course happens to rely on) their full property
        // set is embedded verbatim. CUE4Parse already knows how to serialize a UObject's properties, and
        // at one instance apiece the size is irrelevant.
        foreach (var actor in actors)
        {
            if (!IsEnvironmentActor(actor)) continue;
            var root = actor.GetOrDefault<FPackageIndex?>("RootComponent")?.Load<USceneComponent>();
            environment.Add(new
            {
                Name = actor.Name,
                Label = actor.ActorLabel,
                Class = actor.ExportType,
                Transform = root != null ? Transform.From(root.GetAbsoluteTransform()) : null,
                // The component holds the interesting values (Intensity, LightColor, fog density, ...);
                // the actor is mostly a shell around it, so both go in.
                Actor = RawProperties(actor),
                Component = root != null ? RawProperties(root) : null,
            });
        }

        // The landscape. Its geometry is not here - `--types landscape` writes that as chunked .glb - but
        // its *placement* is, and that was the gap this section closes: without it the chunks have no
        // recorded transform, and since MeshConverter builds landscape vertices as (vertCoord + relLoc)
        // they are in the Landscape actor's local space, not world space. Dropping them at the origin is
        // only correct if that actor happens to sit at identity, which nothing guaranteed.
        foreach (var actor in actors)
        {
            if (actor is not ALandscapeProxy lp) continue;
            var root = actor.GetOrDefault<FPackageIndex?>("RootComponent")?.Load<USceneComponent>();
            landscapes.Add(new
            {
                Name = actor.Name,
                Label = actor.ActorLabel,
                Class = actor.ExportType,
                Transform = root != null ? Transform.From(root.GetAbsoluteTransform()) : null,
                // Called out rather than silently defaulted to identity: if this is ever true the chunks
                // cannot be placed correctly and the importer should say so instead of guessing.
                TransformMissing = root == null,
                // Consumers glob "<ChunkPathPrefix>_chunk*.glb" under the landscape stage's output root;
                // see ChunkPathPrefix for why the count is not predicted here.
                ChunkPathPrefix = ChunkPathPrefix(lp),
                ComponentCount = lp.LandscapeComponents.Length,
                NaniteComponentCount = lp.NaniteComponents.Length,
                lp.ComponentSizeQuads,
                lp.SubsectionSizeQuads,
                lp.NumSubsections,
                SectionOffset = new { X = lp.LandscapeSectionOffset.X, Y = lp.LandscapeSectionOffset.Y },
                // See QuadExtent: the rectangle chunk UV0 spans, needed to address the whole course.
                QuadExtent = QuadExtent(lp),
                Guid = lp.LandscapeGuid.ToString(),
                // Recorded for the layered material that still has to be rebuilt by hand - the extracted
                // per-layer weightmap PNGs sit next to each chunk.
                Material = MakeAssetRef(lp.LandscapeMaterial, null),
            });
        }

        // Blueprint actors cannot be reconstructed from cooked data - their construction script and
        // component tree are compiled Blueprint bytecode, not serialized placement - so they are
        // recorded as "here is a thing of this class, at this transform" and flagged for manual work
        // rather than quietly omitted, which would leave a hole nobody notices.
        foreach (var actor in actors)
        {
            if (!actor.ExportType.EndsWith("_C", StringComparison.Ordinal)) continue;
            var root = actor.GetOrDefault<FPackageIndex?>("RootComponent")?.Load<USceneComponent>();
            blueprints.Add(new
            {
                Name = actor.Name,
                Label = actor.ActorLabel,
                Class = actor.ExportType,
                Transform = root != null ? Transform.From(root.GetAbsoluteTransform()) : null,
                Note = "blueprint actor - class must be recreated by hand; only its class and placement are recoverable",
                Properties = RawProperties(actor),
            });
        }

        var manifest = new
        {
            Umap = path,
            Tool = "GolfzonExport",
            // Everything below is in Unreal's own units and coordinate system, straight out of the
            // package - no conversion applied - so an Unreal-side importer needs no inverse transform.
            Units = "unreal (cm, left-handed Z-up)",
            MeshFileExtension = meshExtension,
            Counts = new
            {
                StaticMeshes = staticMeshes.Count,
                SplineMeshes = splineMeshes.Count,
                // Both numbers: components is what the importer iterates, instances is what actually
                // appears in the level, and on foliage those differ by three orders of magnitude.
                InstancedComponents = instancedMeshes.Count,
                Instances = instanceTotal,
                Decals = decals.Count,
                Environment = environment.Count,
                Landscapes = landscapes.Count,
                Blueprints = blueprints.Count,
                OtherComponents = otherComponents.Count,
                Unresolved = unresolved.Count,
            },
            StaticMeshes = staticMeshes,
            SplineMeshes = splineMeshes,
            InstancedMeshes = instancedMeshes,
            Decals = decals,
            Environment = environment,
            Landscapes = landscapes,
            Blueprints = blueprints,
            OtherComponents = otherComponents,
            Unresolved = unresolved,
            ExportClassTally = classTally.OrderByDescending(kv => kv.Value).ToDictionary(kv => kv.Key, kv => kv.Value),
        };

        if (staticMeshes.Count == 0 && splineMeshes.Count == 0 && instancedMeshes.Count == 0 &&
            environment.Count == 0 && decals.Count == 0 && blueprints.Count == 0 && landscapes.Count == 0)
        {
            note?.Invoke($"       level: nothing placeable found in {path}");
            return false;
        }

        var withoutExt = path.Contains('.') ? path[..path.LastIndexOf('.')] : path;
        var dest = new FileInfo(Path.Combine(baseDir.FullName,
            $"{withoutExt.Replace('/', Path.DirectorySeparatorChar)}.level.json"));
        dest.Directory!.Create();
        File.WriteAllText(dest.FullName, JsonConvert.SerializeObject(manifest, Formatting.Indented));
        savedPath = dest.FullName;
        return true;
    }

    /// <summary>
    /// The export's outer as a path, which for a component is the actor that owns it. Cheap enough to call
    /// on an unresolved entry (it never realizes the outer) and it is the difference between "some
    /// component has no mesh" and "BP_TreeSpawner's component has no mesh".
    /// </summary>
    private static string? OuterPath(Package pkg, int exportIndex)
    {
        try { return pkg.ResolvePackageIndex(pkg.ExportMap[exportIndex].OuterIndex)?.GetPathName(); }
        catch { return null; }
    }

    /// <summary>
    /// The component template an export was instanced from, found even when CUE4Parse's own
    /// <c>UObject.Template</c> is null. <paramref name="how"/> receives a one-word account of which route
    /// worked (or where it stopped), which is what makes an unresolved entry actionable.
    ///
    /// This exists because of a specific hole. A Blueprint actor placed in a level serializes its
    /// components as exports of the *level* package, but the values the Blueprint set on them - the static
    /// mesh, the instance array - stay on the class's component template over in the Blueprint package.
    /// Every CUE4Parse accessor that reaches for those (<c>GetStaticMesh</c>, <c>GetInstances</c>) walks
    /// <c>UObject.Template</c>, and Package.cs assigns that with <c>as ResolvedExportObject</c>: a
    /// cross-package template that falls back to a ResolvedImportObject - which happens whenever the import's
    /// outer chain does not match export-for-export - silently becomes null. The component then looks like
    /// one with no mesh and no instances, which is exactly how a course arrives with no trees.
    ///
    /// The fallback is deliberately looser than ResolveImport: it matches the template's object name inside
    /// its own outermost package and ignores the outer chain. Component-template names are unique within a
    /// Blueprint in practice, and a wrong-but-same-named match is a far smaller error than dropping
    /// thousands of instances.
    /// </summary>
    private static UObject? LoadTemplate(Package pkg, FPackageIndex? templateIndex, out string how)
    {
        how = "no template index";
        if (templateIndex == null || templateIndex.IsNull) return null;

        try
        {
            var direct = pkg.ResolvePackageIndex(templateIndex)?.Object?.Value;
            if (direct != null) { how = "template resolved"; return direct; }
        }
        catch (Exception e) { how = $"template threw: {Describe(e)}"; return null; }

        if (!templateIndex.IsImport) { how = "template export did not load"; return null; }

        try
        {
            var import = pkg.ImportMap[-templateIndex.Index - 1];
            // Walk out to the package-level import, which is the only one carrying a mount path.
            var outerMost = templateIndex;
            while (true)
            {
                var outerIndex = pkg.ImportMap[-outerMost.Index - 1].OuterIndex;
                if (outerIndex.IsNull || !outerIndex.IsImport) break;
                outerMost = outerIndex;
            }

            var packageName = pkg.ImportMap[-outerMost.Index - 1].ObjectName.Text;
            if (packageName.StartsWith("/Script/", StringComparison.Ordinal))
            {
                how = $"template is native ({packageName})";
                return null;
            }
            if (pkg.Provider == null || !pkg.Provider.TryLoadPackage(packageName, out var owner))
            {
                how = $"template package missing: {packageName}";
                return null;
            }
            foreach (var export in owner.GetExports())
            {
                if (!string.Equals(export.Name, import.ObjectName.Text, StringComparison.Ordinal)) continue;
                how = $"template by name in {packageName}";
                return export;
            }
            how = $"template {import.ObjectName.Text} not in {packageName}";
            return null;
        }
        catch (Exception e)
        {
            how = $"template lookup threw: {Describe(e)}";
            return null;
        }
    }

    private static bool IsEnvironmentActor(AActor actor) => actor is
        ADirectionalLight or ASkyLight or ASkyAtmosphere or AVolumetricCloud or AExponentialHeightFog or
        APostProcessVolume or ALight or AWindDirectionalSource or ALocalFogVolume;

    /// <summary>
    /// The export's own property block, as CUE4Parse would serialize it. Wrapped because a single
    /// unserializable property must not take the whole manifest down with it.
    /// </summary>
    private static object? RawProperties(UObject export)
    {
        try
        {
            return Newtonsoft.Json.Linq.JObject.Parse(JsonConvert.SerializeObject(export));
        }
        catch (Exception e)
        {
            return new { Error = Describe(e) };
        }
    }

    private static List<AssetRef?>? OverrideMaterials(UStaticMeshComponent smc)
    {
        var overrides = smc.GetOrDefault<FPackageIndex[]?>("OverrideMaterials");
        if (overrides == null || overrides.Length == 0) return null;
        return overrides.Select(m => MakeAssetRef(m, null)).ToList();
    }

    /// <summary>
    /// Turns a package index into the manifest's package-path-plus-expected-file pair. Returns null for
    /// a null/unset reference so callers can tell "no asset" from "an asset we could not name".
    /// </summary>
    private static AssetRef? MakeAssetRef(FPackageIndex? index, string? extension)
    {
        if (index == null || index.IsNull) return null;

        var resolved = index.ResolvedObject;
        if (resolved == null) return null;

        var objectName = resolved.Name.Text;
        // GetPathName yields "<package>.<object>"; the package half is what maps onto a mount path and
        // therefore onto the file the mesh/texture stages wrote.
        var pathName = resolved.GetPathName();
        var packagePath = pathName.Contains('.') ? pathName[..pathName.LastIndexOf('.')] : pathName;
        packagePath = packagePath.TrimStart('/');

        return new AssetRef
        {
            Package = packagePath,
            ObjectName = objectName,
            File = extension == null ? null : $"{packagePath}.{extension}",
        };
    }

    private static string Describe(Exception e) => $"{e.GetType().Name}: {e.Message}";
}
