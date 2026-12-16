# Niagara to Unity: CPU and GPU emitter compatibility

Status of what is confirmed and what is not. "Confirmed" means read in the code at the commit named, or run on synthetic input. Nothing here has been run on a real Fortnite Niagara dump or in Unity.

## The four ways an emitter reaches Unity

Decided in `niagara_core/niagara.py` (`System.__init__`) and `ParticleConverter.run_system`. The log now prints which one each emitter took (`==== where Unity differs from Unreal, per emitter ====`).

| Path | When | What Unity gets | What is lost |
|---|---|---|---|
| stateless | UE 5.4+ lightweight emitter, no scripts | Module settings worked out in `niagara_stateless.py` | Unreal's random draws are not reproduced: same ranges and curves, different particles |
| scripted (CPU) | CPU emitter with compiled scripts | Scripts replayed in the numpy VM (`niagara_vm.py`), then fitted to Particle System modules | See "What every replayed emitter loses" |
| gpu-cpu-script | GPU emitter whose cook kept the CPU spawn/update bytecode | Same as scripted | Same, plus any GPU-only data interface answers zero (listed in the log) |
| gpu-placeholder | GPU emitter whose cook kept only the compute shader | Disabled placeholder built from renderers, bounds, allocation count and any stored curves | Motion, lifetime and size are guesses |

## What every replayed emitter loses (confirmed in `NiagaraPorter.py` / `ParticleConverter.py`)

- Born values (position, velocity, sprite rotation, mesh orientation) are reduced to a min and max per component (`initial_ranges`). Unity draws each independently, so a link between two values of one particle is gone.
- Colour over life is the mean over all particles (`curves`, `stream_curves`), on 8 keys (`CURVE_POINTS`, the Unity gradient limit).
- Size is split into a shape and a start range when the particles share a shape (`size_spread`); otherwise it is averaged.
- Velocity over life is fitted as `v(a) = k(a) * v0 + A(a)`, one speed factor and one added velocity common to all particles (`motion_fit`). Per-particle forces are not kept.
- Colour keys whose largest channel is above 16 are scaled down with the hue kept (`StreamColourPeakCap` in `PorterPropBuilder.cs`, line 13, applied around line 1546). Before this change that was logged only inside Unity; the converter log now says it too.

## GPU emitters: what exists and what is missing

Porter MP (`kyoocreatives/FortnitePortingMaterialPorter`, tag `v4.3.7-mp.1.16.0`) runs GPU emitters from their compiled compute shaders. Read in that tag:

- Export side (C#): `MaterialPorter/NiagaraGpu.cs`, `ShaderCode.cs`, the CUE4Parse patches `UNiagaraScript.cs` (keeps `RawScriptResources`) and `FNiagaraShaderMapContent.cs` (reads data interface offsets), and `Effects.cs` which adds `MPGpu` to each GPU script export and `MPEmitterDataSets` to the system.
- Run side (Python): `niagara_dxbc.py` (an SM5 DXBC interpreter, about 830 lines), `niagara_gpu.py`, `niagara_view.py` (stand-in for the view uniform buffer), `niagara_bones.py`, `niagara_gpu_standin.py` (fallback).
- It stops, per emitter, on: half-precision attributes; any uniform buffer other than the view's; scene buffers (depth, distance fields); data interfaces outside the list it implements (curves, vector field, actor component, sprite/mesh renderer info, platform set, collision query, landscape, skeletal mesh, particle read, arrays); only the first shader permutation is used; SM5 is read first and SM6 containers are not decompressed.

The converter has none of this: `app/helper` contains no Niagara code at all, and its `asset` route returns FModel-style properties, so the dump has no `MPGpu`. `niagara_core` is an older copy of MP's Python core, without the GPU modules.

Verified difference between the two cores (diff of `niagara_vm.py` and `niagara_stateless.py`): MP has `spawn_scale` (Engine.Emitter.SpawnCountScale, default 1.0, so no change to output at default), a cache of decoded programs and compiled forms, and numpy speedups. The converter has the bytecode decode error report that MP lacks. Neither difference changes results at default settings.

### Order of work for GPU

1. Helper (C#, needs a Windows build): port `NiagaraGpu.cs`, `ShaderCode.cs`, the two CUE4Parse patches and the `MPGpu` / `MPEmitterDataSets` additions into `app/helper`, and make the `asset` route return them. Without this nothing else can run.
2. Core (Python): copy `niagara_dxbc.py`, `niagara_gpu.py`, `niagara_view.py`, `niagara_bones.py` into `niagara_core` and add MP's branch in `System.__init__` (try `niagara_gpu.Emitter`, on `Unsupported` fall to the current CPU-script path, then the placeholder).
3. Log: for each GPU emitter print which of {shader run, CPU scripts, placeholder} was used and the `Unsupported` reason. That reason list tells what to implement next.
4. Test on emitters that already work in MP before the rift test asset.

None of 1 and 2 can be tested without a real shader library and the helper built.

## Wings that do not flap: what the code shows, not the cause

Confirmed in `FortniteUnityPorter.py`:

- Local position is read as `float3(-IN.objPos.x, IN.objPos.z, IN.objPos.y) * 100.0` in the pixel stage (`LOCAL_X_FLIP`) and as `vpos.xzy * 100.0` in the vertex stage, so X is mirrored in one and not the other (`local_pos`, `lflip`).
- The vertex offset is added as `mul(unity_WorldToObject, wpoUE.xzy * 0.01) * lerp(1, mean scale, _PorterWpoScale) [* porterSize]` with no X flip on the output.
- With particle streams the offset is multiplied by `porterSize` = `PorterParticleSize(v)`: the particle's drawn size now divided by the size the converter expects at that age (`_PorterSizeRef` and the size curve), documented in the shader as 1 until the particle system or its size is changed. The handoff described it as relative to the middle of the size range; the code reads as a ratio to the expected size at that age, which is not the same thing. Not run.

Whether any of these stops the wings is unknown. The `WPO:` and `GRAPH:` log lines from the earlier logging patch on the wing material will show whether WPO is set, converted or lost.

## Not done

- Patch 339c1e6 (mesh LocalPosition, `applyActiveColorSpace`, UV2 warning) is not on GitHub and is not in this repo; it has not been redone.
- Per-particle rotation/transform in shaders, UV2/UV3 to shaders, exact per-particle values, GPU shader execution.
- Nothing here has been compiled in Unity.
