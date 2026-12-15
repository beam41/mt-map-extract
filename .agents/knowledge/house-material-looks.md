# House viewer: white textures and constant-only materials

How the 2026-12 house-viewer "everything is white" bug was found and fixed
(ASEAN Motor Club `amc-web` `/house/<name>` viewer, `amc-backend` house API,
`mt-map-extract` `house-server` GLB exporter).

There were **two independent bugs** that both rendered as "white":

1. Every model was untextured — no `images` / `textures` at all in the GLB.
2. After textures were fixed, **33 of 510** models still had one flat-white
   material each, because three engine materials have no properties to read.

---

## 1. Symptom and first triage

`https://www.aseanmotorclub.com/house/<name>` rendered every building white.
The viewer (`amc-web/src/lib/components/HouseViewer/scene.ts`) uses the stock
three.js `GLTFLoader`, so a white render means the GLB itself has no texture.

- `amc-web` only *renders* the GLBs; `amc-backend`
  (`src/amc/api/house_routes.py`) only *serves* whatever is in
  `<DATA_PATH>/house-models/` (`/srv/www/house-models/` on the web host).
- The bug therefore lives in the files produced by **`mt-map-extract`'s
  `house-server` exporter** (`house-server/out/house-server/glb-v<N>/`).

Quick GLB check (parse the JSON chunk, look for `images` / `textures`):

```bash
python3 - <<'PY' <file.glb>
import json, struct, sys
b = open(sys.argv[1], 'rb').read()
clen, _ = struct.unpack('<II', b[12:20])
j = json.loads(b[20:20+clen])
print(sys.argv[1], 'images', len(j.get('images', [])), 'textures', len(j.get('textures', [])),
      'materials', len(j.get('materials', [])))
PY
```

The published set on both hosts had `images 0 textures 0` for every model.

## 2. Root cause of the missing textures: fontconfig

`house-server` embeds textures by decoding the pak image and re-encoding it
with **SkiaSharp**. On the headless Linux hosts SkiaSharp's PNG encode needs
fontconfig's shared library at runtime; without it the encode threw and the
exporter **silently continued with an empty image list**, writing a GLB with
zero `images`.

Fix: run `house-server` with the fontconfig library directory on
`LD_LIBRARY_PATH`:

```
LD_LIBRARY_PATH=/nix/store/<...>-fontconfig-2.16.2-lib/lib:<publish-dir>
```

Also check the exporter logs: `texture ... failed to decode` / `Texture ...`
warnings are printed via `ILogger` — a "0 images" GLB is never legitimate for a
textured material.

Re-export with fontconfig on the loader path produced the full 510-GLB set with
embedded textures. That set was published and `HOUSE_MODELS_VERSION` bumped
(`amc-backend` PR #506 -> `?v=2`).

## 3. Root cause of the remaining 33 white models: constant-only materials

After the re-export, a scan for materials that have **neither
`baseColorTexture` nor `baseColorFactor`** (glTF default base colour is white
`[1,1,1,1]`) found 33 model files:

- 31 files use `M_Streetlamp` / `M_Streetlamp_Inst` — the lamp lens on street
  lamps, wall lights, floor lights, floodlight poles and the ceiling lights in
  `Depot_*`, `LargeGarage_01`, `TownHouse_*`, `SmallHouse_*`,
  `FishingVil_House_*`.
- 1 file `Furniture_Mirror_01` uses `Mirror_Mat` — a flat white mirror.
- 1 file `Furniture_TV_03` uses `Mat_TVScreen` — a flat white TV screen.

Why: those three materials are **base `Material` assets** (not instances) in
the game pak. Their appearance is baked into the shader graph; they expose
**no diffuse texture and no colour/scalar parameters**. `CMaterialParams2` /
`GetParams()` therefore returns nothing, and `GlbExporter.Material()` fell
through to its fallback `WithBaseColor(0.8, 0.8, 0.8, 1)` -> white.

Proving it with the pak (needs the dotnet 10 SDK from nix):

```bash
dotnet tools/explore/bin/Release/net10.0/explore.dll find  <pak> M_Streetlamp
dotnet tools/explore/bin/Release/net10.0/explore.dll props <pak> MotorTown/Content/Objects/Light/M_Streetlamp
dotnet tools/explore/bin/Release/net10.0/explore.dll dump  <pak> MotorTown/Content/Objects/Light/M_Streetlamp
```

`dump` prints the full export JSON (`LightIntensity` scalar, 2.5 on the `_Inst`
variant, no texture refs); `mt-viewer`'s `tools/mtmats` with an
`extraMaterialsJson` argument prints the same chain.

### Fix: `GlbExporter.ConstantLooks`

`house-server/GlbExporter.cs` now has a name-keyed table consulted **before**
`CMaterialParams2`. Keyed by material **name** because the pak exposes nothing
else to distinguish them. Values are linear, as glTF factors expect:

| Material | baseColor | emissive | metallic | roughness |
|---|---|---|---|---|
| `M_Streetlamp` | `[1, 0.95, 0.83, 1]` | `[1, 0.90, 0.68]` | 0 | 0.5 |
| `M_Streetlamp_Inst` | `[1, 0.95, 0.83, 1]` | `[1, 0.90, 0.68]` | 0 | 0.5 |
| `Mirror_Mat` | `[0.68, 0.76, 0.83, 1]` | — | 1 | 0.03 |
| `Mat_TVScreen` | `[0.012, 0.018, 0.024, 1]` | `[0.01, 0.02, 0.025]` | 0.25 | 0.15 |

Code (in `Material()`, right after the `if (material is not null)` check):

```csharp
if (ConstantLooks.TryGetValue(material.Name, out var look))
{
    builder.WithBaseColor(look.BaseColor);
    if (look.Emissive is { } emissive) builder.WithEmissive(emissive);
    builder.WithMetallicRoughness(look.Metallic, look.Roughness);
    return cache[key] = builder;
}
```

Visual intent, verified against in-game look with a before/after render:
- streetlamp lens = warm glowing white (`LightIntensity` 2.5 in game),
- mirror = full-metal near-mirror-smooth,
- TV screen = near-black CRT glass with a faint emissive glow.

## 4. Regenerating only the affected 33 GLBs

No need to re-export the whole 510-model set:

1. Build a publish of the patched `house-server` (dotnet 10 nix SDK):
   `dotnet publish -c Release -r linux-x64 --self-contained false -o <pubdir>`.
2. Start it on a **new** `--CacheDir` (a used cache dir can serve stale GLBs):

   ```bash
   LD_LIBRARY_PATH=<fontconfig-lib>:<pubdir> dotnet house-server.dll \
     --Pak /root/upload/resource/MotorTown-Windows.pak \
     --Aes /root/upload/resource/aes \
     --Usmap /root/upload/resource/Mappings.usmap \
     --CacheDir /tmp/hs-cache-v8-<stamp> --WorldTtlMinutes 100000 \
     --urls http://127.0.0.1:5199
   ```

   Cold build of the model catalog takes ~60 s before the port answers.
3. Fetch only the 33 affected `GET /api/buildings/<key>/<step>.glb`.
4. Stop the server, then publish the 33 files to both hosts.

Scanning helper: `motortown-house-viewer` skill
`scripts/scan_glb_white_materials.py <dir>` lists every GLB whose materials
include one without both `baseColorTexture` and `baseColorFactor`; the
inventory used here is `/opt/data/cache/scratch/white_models.json`.

## 5. Publishing (atomic swap, never in-place)

On each host (`asean-mt-server` prod and `amc-peripheral`), over
`/srv/www/house-models`:

```bash
cp -al "$DEST" "$STAGE"                     # hardlink snapshot of the live set
for f in <new glbs>; do
  name=$(basename "$f")
  [ -f "$DEST/$name" ] || exit 1            # only replace existing files
  rm -f "$STAGE/$name"                      # UNLINK first! writing through a
  cp "$f" "$STAGE/$name"                    # hardlink would corrupt live+stage
  chmod 644 "$STAGE/$name"; chown root:root "$STAGE/$name"
done
mv "$DEST" "$DEST.bak-<ts>"; mv "$STAGE" "$DEST"
```

Keep the `.bak-<ts>` set as rollback. Never leave the set with a file missing
or empty (a ~160 B GLB stub is wrong; absence is the "nothing to draw"
signal).

Gotcha verified here: **`rm` before `cp`** is mandatory — `cp` into a path that
is still a hardlink to the live file writes the new bytes into both copies.

## 6. Version bump: the part that is easy to forget

GLBs are served `Cache-Control: public, max-age=31536000, immutable` under
`?v=<HOUSE_MODELS_VERSION>`. Once a browser has fetched `?v=2`, it will never
refetch; changing bytes at the same URL does nothing for existing visitors.

So **any byte change to the published set needs a version bump**, done as a
matching set:

1. `amc-backend` `src/amc_backend/settings.py`:
   `HOUSE_MODELS_VERSION = int(os.environ.get("HOUSE_MODELS_VERSION", "3"))`
   and the two `?v=` assertions in `src/amc/test_house_viewer.py`.
2. `amc-web` `src/lib/api/houseViewer.ts`: `GROUND_TEXTURE_VERSION = 3` —
   this mirrors the backend constant (per its docblock) and builds the ground
   PNG URLs (`/api/houses/ground/<kind>.png?v=N`) client-side. Bump it together
   with the backend even when the ground PNG bytes did not change, so the mirror
   invariant holds.
3. `amc-server` pin bump PR: gitlink `amc-backend` + `flake.lock` in one commit
   (`pin_amc_backend.py`, verify `.github/scripts/check-pin-drift.py` reports
   the pins in sync).
4. Deploy prod: `dh deploy --skip-checks --restart-be root@asean-mt-server`
   (the alejandra gate trips on pre-existing beammp-server-flake drift).

`HOUSE_MODELS_VERSION` lives only as the `settings.py` default in amc-backend;
there is no env override to update in the flake.

## 7. Post-deploy verification (what was actually checked)

- `GET https://server.aseanmotorclub.com/api/houses/Biyang_01` -> 51 buildings,
  every `modelUrl` ends `?v=3`.
- `GET /api/houses/models/Depot_01/1.glb?v=3` -> `M_Streetlamp` has
  `emissiveFactor [1, 0.9, 0.68]` and `baseColorFactor [1, 0.95, 0.83, 1]`.
- `GET /api/houses/models/Furniture_TV_03/0.glb?v=3` -> `Mat_TVScreen`
  near-black + faint emissive.
- `GET /api/houses/models/Furniture_Mirror_01/0.glb?v=3` -> `Mirror_Mat`
  `roughnessFactor ~0.03` (metallicFactor omitted = glTF default 1.0).
- `GET /api/houses/ground/color.png?v=3` -> 200 image/png 2,033,448 B.
- Live `amc-web` node chunk for the house route has `qa=3` (ground texture
  version compiled into the bundle).

## 8. Checklist for next time

- [ ] Is the GLB actually untextured, or just one material? Scan
      `baseColorTexture`/`baseColorFactor` per material, not just `images`.
- [ ] Is fontconfig on `LD_LIBRARY_PATH` for the exporter? (texture-embed
      regression, this exact bug).
- [ ] Constant-only engine materials: add name -> factors to `ConstantLooks`
      (do NOT try to extract a texture that does not exist).
- [ ] Re-export with a fresh `--CacheDir`; fetch only the changed models.
- [ ] Publish with `cp -al` + **rm then cp** + atomic `mv`; keep `.bak-<ts>`.
- [ ] Bump `HOUSE_MODELS_VERSION` (amc-backend) **and** `GROUND_TEXTURE_VERSION`
      (amc-web) if bytes changed, then pin bump amc-server and deploy.

## Related files

- `mt-map-extract`: `house-server/GlbExporter.cs` (`ConstantLooks`, `Material`),
  `house-server/HouseStore.cs`.
- `amc-backend`: `src/amc_backend/settings.py` (`HOUSE_MODELS_VERSION`),
  `src/amc/api/house_routes.py`, `src/amc/test_house_viewer.py`.
- `amc-web`: `src/lib/api/houseViewer.ts` (`GROUND_TEXTURE_VERSION`),
  `src/lib/components/HouseViewer/scene.ts`.
