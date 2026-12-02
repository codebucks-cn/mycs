# Rebuilding a Golfzon course in Unreal

Two script runs with one manual step between them: creating a Landscape has no Python API in UE 5.3
(`ALandscape::Import` is C++ only), and only a real Landscape grows landscape grass. Numbers below are
Aberdeen's — read yours from your export's `landscape_maps/.../landscape_info.json`.

## 1. Extract

`GolfzonExport.exe` with no arguments gives the GUI: paks, AES key, `.usmap`, course `.umap`, output
folder, all stages on. Publish it first if needed:

```
dotnet publish Tools/GolfzonExport/GolfzonExport.csproj -c Release -r win-x64 --self-contained true -p:CUE4PARSE_SKIP_NATIVE=true -o app
```

`out_gui\` must end up with `level\` `meshes\` `textures\` `landscape_maps\` `foliage\`. The last two
decide whether grass is possible: cooked data holds grass only as foliage parameters plus a landscape
weightmap, with no instances cooked. `textures\` carries the course's own terrain colour
(`T_<map>_BaseTexture.png`), which is what the landscape material is built around.

`landscape\` - the terrain as chunked `.glb` meshes - is optional and by far the slowest stage. Nothing
needs it unless you pass `--landscape-chunks` (§3).

Copy all five `.py` scripts into `app\` together. `unreal_import_level.py` calls the other four from its
own directory; separated, the grass and material passes silently do nothing.

## 2. Create the project

**Games → Blank**, no starter content. **Edit → Plugins → enable Python Editor Script Plugin**, restart.
Open **Window → Output Log**.

> `py <file>` is a **Cmd**-mode command. In **Python** mode the same line is a `SyntaxError` before
> anything runs. After pasting any Python one-liner, switch the dropdown back to **Cmd**.

## 3. Run 1 — import and place everything

```
py "D:\path\to\app\unreal_import_level.py" --out_gui "D:\path\to\out_gui" --level_name Aberdeen_out_01
```

`--level_name` is the map, as a bare name — the only flag that says which course this is. It finds the
manifest under `level\`, the landscape under `landscape_maps\`, and **names the level after the map**
(`/Game/Extracted/Aberdeen_out_01`), so a second course imports into its own level instead of colliding
with the first. `level\` and `landscape_maps\` each hold a folder per map once `out_gui\` has been used
more than once, and there is deliberately no way to name those two separately: pointing them at different
maps is what leaves a level's actors floating over the wrong ground (§6).

Leave it off and the name comes from the manifest's own `Umap` — fine while exactly one map is present,
and a refusal listing your options as soon as there are two. It is never guessed.

Real paths, not placeholders. Takes a while, so read `out_gui\unreal_import.log` afterwards rather than the
console. It imports the meshes and builds a material per slot from the sidecars, places every static,
instanced and spline-mesh actor, rebuilds the `GZDeferredRoad` decal ribbons, places the lighting, then builds
the grass types and the landscape material with its **Landscape Grass Output** node, and ends with
`ONE STEP LEFT` because there is no Landscape yet.

### Several maps in one project

`--level_name` is also what keeps two courses apart in the Content Browser. Everything generated whose
*content* is map-specific is written per map:

| asset | path |
| --- | --- |
| level | `/Game/Extracted/<map>` |
| ribbon meshes | `/Game/Extracted/Ribbons/<map>/SM_<material>` |
| grass types | `/Game/Extracted/Grass/<map>/LGT_<layer>` |
| landscape material | `/Game/Extracted/Landscape/M_<map>_Landscape` |
| landscape chunks | `/Game/Extracted/Landscape/<umap package path>/...` |

Everything else stays shared, because it is the same game asset under the same name in every course:
imported prop meshes, their materials, the extracted textures, and the ribbon edge materials. Those are
reused when they already exist rather than rebuilt, so a later import cannot change what an earlier
course draws.

The three per-map folders above are why. Before this, a ribbon mesh was `SM_MI_Edge_Fairway` for every
course, and its vertices are baked relative to *that* course's centroid with the actor spawned at that
centroid. Importing a second course deleted and rebuilt the mesh at the same package path, so the first
course's actors — still at the first centroid — started drawing the second course's strips: **the map you
imported first has floating fairways, and re-importing it moves the problem to the other map.** The grass
types (`LGT_Grass_01` in both) and the landscape material (`M_Landscape_0_Landscape` in both, rebuilt with
`--replace`) collided the same way.

If a project already has maps imported by an older script, re-import each of them with `--level_name` and
delete the leftovers at the shared paths (`/Game/Extracted/Ribbons/SM_*`, `/Game/Extracted/Grass/LGT_*`,
`/Game/Extracted/Landscape/M_Landscape_0_Landscape`) once nothing references them.

### The terrain comes from the heightmap, not from meshes

The chunk meshes are **not placed by default**. They are a second copy of the whole terrain as static
meshes at full resolution — hundreds of them, all resident in video memory — and the Landscape does not
need them: its heights, its layers and the create-dialog recipe all come from
`landscape_maps\...\landscape_info.json`, which run 1 and run 2 read directly. Once the Landscape is
filled the chunks only z-fight with it and hide its grass, which is why hiding them used to be step 1 of
finishing.

Pass `--landscape-chunks` when you want them anyway: on a course's first import they are ground that
exists immediately, and a reference for checking the component count and the terrain colour before the
Landscape does. `--skip-landscape` is still accepted and now does nothing.

## 4. Create the empty Landscape by hand

The material to assign is `M_<map>_Landscape`, and run 1 builds it with the course's real terrain colour
in it: it hands `unreal_landscape_material.py` the baked texture the texture stage wrote for this map
(`out_gui\textures\...\T_<map>_BaseTexture.png`), sampled once across the whole landscape through a
**LandscapeLayerCoords** node rather than per component. The layer blend stays wired behind it — that is
what keeps the layer rows in the create dialog — so the layers and the grass still work exactly as before.

The log says which it used:

```
grass: landscape base colour from T_Aberdeen_in_01_BaseTexture.png
           Base Color: T_Aberdeen_in_01_BaseTexture across the whole landscape
```

If it says the per-layer blend instead, the material is flat swatches and the landscape will look nothing
like the course. Either the texture stage was not exported for this map, or the file's name does not carry
the umap's own name (the match is deliberately strict — a bare `*_BaseTexture` would happily paint the
course with some prop's texture). `--no-landscape-baked` turns it off on purpose;
`--landscape-baked-flip-v` flips V if the terrain colour comes out mirrored front-to-back, and it applies
to the chunk meshes and the landscape together.

Mode dropdown → **Landscape → New → Create New** (*not* Import from File — that dialog wants a file path
in every layer row, and one wrong row means starting over).

1. **Material** first: `M_<map>_Landscape` in `/Game/Extracted/Landscape/`, built by run 1. The layer
   rows stay empty until it is set.
2. **Layers**: `+` on each row → **Weight-Blended Layer (normal)** → Save. Aberdeen has nine: `BASE`,
   `FAIRWAYBUNKER`, `FAIRWAY`, `GREENBUNKER`, `GREEN`, `HEAVYROUGH`, `LIGHTROUGH`, `MUD`, `TEMP01`.
3. **Section size** `255 x 255` quads, 1 section per component.
4. **Components** `17 x 17`. The resolution readout must then say **4336 x 4336**, the heightmap's exact
   size. This is the one field with no second chance: wrong, and the fill leaves part of the terrain flat,
   needing the landscape deleted and redone. Scale and location can be sloppy; run 2 overwrites them.
5. **Enable Edit Layers OFF** — with it on the importers write elsewhere and the terrain stays flat.
6. **Create**. It is flat, and it already carries the course's terrain colour. Flat is correct - run 2
   puts the heights in.

## 5. Run 2 — fill it, with that level still open

```
py "D:\path\to\app\unreal_import_level.py" --out_gui "D:\path\to\out_gui" --level_name Aberdeen_out_01 --push-only
```

**Use the same `--level_name` as run 1.** This run does nothing but choose a landscape and write it into
the open level, so the map name is the only thing deciding whether the result is right. See §6.

`--push-only` fills the open level's Landscape and places nothing — without it you get a second copy of
every actor. It sets the sidecar's exact transform, pushes the heightmap and every weightmap through a
render target byte-exact, and saves the level (heights and paint live in the level, not an asset).

In the log, the self test must read back what it wrote, and the heightmap must show **four different**
values near the sidecar's `PixelMedian` (32369). Identical values mean the material drew nothing, and the
push is refused rather than flattening the terrain. A weightmap reading zero at all four points is
normal — a fairway is a ribbon tens of metres wide across four kilometres.

## 6. Check the log named the right map

Two lines near the top of `unreal_import.log` have to agree:

```
umap     : U1Project/Content/Course/Maps/Korea/Aberdeen/Aberdeen_out_01.umap
level    : Aberdeen_out_01 (--level_name)
push: filling 'Landscape' from ...\Aberdeen\Aberdeen_out_01\Landscape_0
```

If the `push:` path names a different map than `umap`, the level has one map's actors standing on another
map's ground. Every height is then wrong by the difference between the two landscapes' Z transforms, which
shows up as **fairway ribbons and props floating in the air** — they are at their own map's correct
altitude, and the terrain below them is not. Nothing is wrong with the actors; do not snap them down.

Re-run step 5 with the right `--level_name`. The script now refuses an ambiguous choice instead of taking
whichever map the filesystem listed first, so a mismatch this bad needs the two flags to actively disagree.

## 7. Finish

1. **Build → Build Landscape.** Grass does not appear until the grass maps are built.
2. **Hide the chunk meshes** — only if you imported with `--landscape-chunks`; they z-fight with the
   Landscape and hide its grass. Python mode:
   ```python
   import unreal; s=unreal.get_editor_subsystem(unreal.EditorActorSubsystem); c=[a for a in s.get_all_level_actors() if "chunk" in a.get_actor_label().lower()]; print(len(c)); [a.set_is_temporarily_hidden_in_editor(True) for a in c]
   ```
   Same line with `"chunk"` swapped for `"water_plane"` (pale washed-out view). For the dark bands along fairway edges, use `--fix-ribbons` instead - see below.
3. **Fly to ground level.** Grass culls at 100 m, so a correct course looks bare from any altitude.

## Troubleshooting

`py "D:\path\to\app\unreal_landscape_report.py"` describes what the open level holds: landscape actors, material, layer names, and whether those names match the exported weightmaps.

| Symptom | Cause |
| --- | --- |
| `SyntaxError` under `py` | Output Log is in Python mode. Switch to Cmd. |
| Flat, or one flat colour | The push wrote a blank map — read the self-test and readback lines. |
| Filled in part, rest flat | Wrong component count. Delete the Landscape, redo step 4. |
| No grass | Grass maps not built; or the ground is still chunk meshes (`--landscape-chunks`), not a Landscape. |
| Landscape looks flat green/tan, nothing like the course | No baked terrain texture was found for this map, so Base Color is the per-layer blend. See §4. |
| Landscape colour mirrored front-to-back | Re-run with `--landscape-baked-flip-v`. |
| Ribbons/props floating in the air | The landscape came from a different map than the manifest. Compare the `umap` and `push:` lines — see §6. |
| Fairways float in the map you imported *first* | Two maps sharing one ribbon mesh. Re-import both with `--level_name` — see "Several maps in one project". |
| Grass on rough, not greens | A `FoliageType` sharing no token with its layer - add `--grass-map TYPE=LAYER`. |
| Dark bands along fairway edges | Ribbons drawn as opaque grey meshes. Re-run with `--fix-ribbons` to make them decals; a re-export gives them their real sidecars. |
| A fix seems not to work | Check the `script :` line in the log — it prints the version and path of the file that actually ran. |

Not recoverable from cooked data: Blueprint construction scripts, the original material graphs (you get base
colour plus normal), and spline-drawn aprons, which have no weightmap to grow from.
