import json, math, os, re, struct, sys

from PropBlueprint import report, PATHS, note, load, short, asset_name, vec, rot, dist, rpy_dist, mesh_slots, package_of, finish, Loader


SHIP = {
    "files": (("PorterParticleSupport.cs", "Editor"), ("PorterPropBuilder.cs", "Editor"), ("PorterFallbackBuild.cs", "Editor"),
              ("PorterParticleFallback.shader", "Shared")),
    "rename": (("Porter/ParticleFallback", "Porter/ParticleConvFallback"), ("PorterParticleFallback", "PorterParticleConvFallback"),
               ("PorterBlueprintSetup", "PorterParticleSupport"),
               ("PorterPropBuilder", "PorterParticleBuilder"), ("PorterPropWait", "PorterParticleWait"),
               ("PorterMiniJson", "PorterParticleMiniJson"),
               ("Tools/Porter Build Prop Blueprint Prefabs", "Tools/Porter Rebuild Particle Prefabs")),
}


HANDLED_MODULES = {"InitializeParticle", "ShapeLocation", "AddVelocity", "Drag", "ScaleColor", "ScaleSpriteSize", "ScaleMeshSize",
                   "CameraOffset", "DynamicMaterialParameters", "GravityForce", "AccelerationForce", "SpriteRotationRate",
                   "InitialMeshOrientation", "SubUVAnimation"}


class Read(dict):
    """A settings dictionary that remembers which of its keys the converter looked at."""

    def __init__(self, data):
        dict.__init__(self, data)
        self.seen = set()

    def get(self, key, default=None):
        self.seen.add(key)
        return dict.get(self, key, default)

    def __getitem__(self, key):
        self.seen.add(key)
        return dict.__getitem__(self, key)

    def __contains__(self, key):
        self.seen.add(key)
        return dict.__contains__(self, key)

    def unread(self):
        return [k for k in self.keys() if k not in self.seen]


UNREAD = []
DIAG_LINES = []


def brief(value, limit=90):
    def trim(v):
        if isinstance(v, float):
            return round(v, 4)
        if isinstance(v, dict):
            return {k: trim(x) for k, x in v.items()}
        if isinstance(v, (list, tuple)):
            if len(v) > 6:
                return [trim(v[0]), trim(v[len(v) // 2]), trim(v[-1]), "%d values" % len(v)]
            return [trim(x) for x in v]
        return v
    text = json.dumps(trim(value), separators=(",", ":"), default=str)
    return text if len(text) <= limit else text[:limit] + "..."


def diag(text):
    DIAG_LINES.append(text)
    print("DIAG " + text)


def diag_list(title, items, width=150):
    line = ""
    for item in items:
        if line and len(line) + len(item) > width:
            diag(title + ": " + line)
            line = ""
        line += ("; " if line else "") + item
    if line:
        diag(title + ": " + line)


def parameter_values(store, limit=120):
    """The numbers a compiled script runs with, as name=value: the module inputs typed into the emitter in Unreal."""
    import struct
    from niagara_core import niagara
    out = []
    for pname, (offset, tname) in sorted(store.offsets.items()):
        nf, ni = niagara.TYPES.get(tname, (0, 0))
        count = nf or ni
        if not count or count > 4 or offset + 4 * count > len(store.data) or pname.startswith("Engine."):
            continue
        values = struct.unpack_from("<%d%s" % (count, "f" if nf else "i"), store.data, offset)
        shown = [("%.4g" % v) if nf else str(v) for v in values]
        out.append(pname.replace("Constants.", "") + "=" + (shown[0] if count == 1 else "(" + ",".join(shown) + ")"))
    if len(out) > limit:
        out = out[:limit] + ["%d more not listed" % (len(out) - limit)]
    return out


COLOUR_PEAK_CAP = 16.0      # PorterPropBuilder.cs StreamColourPeakCap: a colour key whose largest channel is above this is scaled down, hue kept
CURVE_KEYS = 8              # NiagaraPorter.CURVE_POINTS: a Unity gradient holds at most 8 colour keys


def emitter_path(name, system, spec):
    """How an emitter was made, in the words the log uses, and its exactness tier."""
    if name in (getattr(system, "graph_emitters", None) or {}):
        return "gpu-modules", "GPU emitter played from its module settings (approximate: not Unreal's compute shader)"
    if name in set(getattr(system, "approximate", []) or []):
        return "stateless", "stateless emitter: its module settings worked out, Unreal's random draws not reproduced"
    if spec.get("placeholder"):
        return "gpu-placeholder", "GPU emitter, compute shader only: stand-in built from what the asset stores (motion, size and lifetime guessed)"
    zeros = dict(getattr(system, "gpu", []) or [])
    if name in zeros:
        asked = zeros[name]
        return "gpu-cpu-script", "GPU emitter run from its CPU spawn/update scripts (Unreal runs the compute shader)" + \
            ("; GPU-only calls that answered zero: " + ", ".join(asked[:6]) if asked else "; no GPU-only call was needed")
    return "scripted", "CPU emitter: its scripts replayed in the converter's VM, then fitted to Particle System modules"


def colour_peak(spec):
    """Largest colour channel the Unity colour keys will hold before the cap, and where it comes from (start colour x curve or stream)."""
    mods = spec.get("modules") or {}
    start = [1.0, 1.0, 1.0]
    c = mods.get("color")
    if isinstance(c, dict) and isinstance(c.get("min"), dict) and isinstance(c.get("max"), dict):
        lo, hi = c["min"], c["max"]
        start = [(float(lo.get(k, 1.0)) + float(hi.get(k, 1.0))) * 0.5 for k in ("R", "G", "B")]
    peak, where = 0.0, ""
    for rs in spec.get("renderers") or []:
        keys = ((rs.get("streams") or {}).get("color")) or None
        if keys:
            p = max(max(k["r"], k["g"], k["b"]) for k in keys)
            if p > peak:
                peak, where = p, "colour attribute " + str(rs.get("colorAttr"))
    if not where:
        vals = (mods.get("scaleColor") or {}).get("values") or []
        for v in vals:
            p = max(start[0] * float(v.get("R", 1.0)), start[1] * float(v.get("G", 1.0)), start[2] * float(v.get("B", 1.0)))
            if p > peak:
                peak, where = p, "start colour x colour curve"
    return peak, where


def loss_report(system, summaries, emitters):
    """Where each emitter's Unity version stops following Unreal, as report lines [(emitter, path tier, text)]. Reads the spec only."""
    by_name = {s["name"]: s for s in summaries}
    lines = []
    for spec in emitters:
        name = spec["name"]
        tier, how = emitter_path(name, system, spec)
        lines.append((name, tier, "path: " + how))
        em = by_name.get(name) or {}
        if tier in ("scripted", "gpu-cpu-script", "gpu-modules"):
            ranged = [k for k, r in sorted((em.get("initial") or {}).items())
                      if any(abs(a - b) > 1e-6 for a, b in zip(r["min"], r["max"]))]
            if ranged:
                lines.append((name, tier, "born values kept only as min/max ranges, Unity draws each independently, so links between one particle's values (e.g. position and velocity) are lost: " + ", ".join(ranged)))
            if em.get("colorCurve"):
                lines.append((name, tier, "colour over life is the average of all particles on %d keys (a Unity gradient holds at most %d)" % (len(em["colorCurve"]), CURVE_KEYS)))
            if em.get("sizeCurve") and not em.get("sizeSpread"):
                lines.append((name, tier, "size over life is the average of all particles (no per-particle size shape was separable)"))
            if em.get("motion"):
                lines.append((name, tier, "velocity and rotation over life are fitted (speed factor and a force common to all particles), not replayed per particle"))
        if tier == "stateless":
            lines.append((name, tier, "particles are drawn from the same ranges and curves as Unreal but not the same random numbers, so individual particles differ"))
        peak, where = colour_peak(spec)
        if peak > COLOUR_PEAK_CAP:
            lines.append((name, tier, "colour peak %.3g (%s) is above the cap of %g and is scaled down with its hue kept in Unity" % (peak, where, COLOUR_PEAK_CAP)))
    return lines


def diag_losses(system, summaries, emitters):
    lines = loss_report(system, summaries, emitters)
    diag("==== where Unity differs from Unreal, per emitter ====")
    tiers = {}
    for name, tier, text in lines:
        diag(name + ": " + text)
        tiers.setdefault(name, tier)
    counts = {}
    for t in tiers.values():
        counts[t] = counts.get(t, 0) + 1
    diag("emitters by path: " + (", ".join("%d %s" % (n, t) for t, n in sorted(counts.items())) or "none"))
    return lines


def diagnose(path, loader, system, summaries, skipped, emitters, seconds):
    """Everything behind the particle values, for the log. Reports only, changes nothing."""
    diag("==== particle diagnostics ====")
    diag("asset: " + path)
    diag("played %s s in the converter; emitters in the asset: %d" % (seconds, len(system.handles)))
    for h in system.handles:
        mode = "stateless" if "Stateless" in str(h.get("EmitterMode")) else "scripted"
        diag("emitter %s: %s%s" % (h.get("Name"), mode, "" if h.get("bIsEnabled", True) else ", disabled in the asset (left out)"))
    diag_list("game parameter used by the play", ["%s=%s" % (n, brief(v, 60)) for n, t, v in system.users()] or ["none"])
    diag_list("game functions that could not run and answered ZERO", sorted(system.unanswered) or ["none"])
    if system.meshless:
        diag("a script samples a static mesh the effect is placed on: none is available, so those particles start at the origin")
    diag_list("bones or sockets the scripts read that are missing", system.unresolved() or ["none"])
    for s in skipped:
        diag("could not run emitter " + s["emitter"] + ": " + str(s["why"]))
    for name, where in sorted(loader.fetched.items()):
        diag("file read: " + name + " <- " + where)
    for name in sorted(k for k, v in loader.cache.items() if v is None):
        diag("file NOT readable: " + name)

    by_name = {e.name: e for e in system.emitters}
    for em in summaries:
        n = em["name"]
        diag("---- " + n + " ----")
        diag("%s: spawned %d, most alive %d, lifetime %s to %s s, rate %s/s, loop %s s, bursts %s%s" % (
            n, em["totalBorn"], em["maxAlive"], em["lifetimeMin"], em["lifetimeMax"], em["rate"], em["loopPeriod"], brief(em["bursts"]),
            ", world space" if not em["local"] else ", local space"))
        diag(n + ": start size (" + em["sizeUnit"] + ") " + brief(em["startSize"]))
        for attr, rng in sorted((em.get("initial") or {}).items()):
            diag(n + ": born with " + attr + " " + brief(rng, 120))
        for label, key in (("size over age", "sizeCurve"), ("colour over age", "colorCurve"), ("motion fit", "motion")):
            if em.get(key):
                diag(n + ": " + label + " " + brief(em[key], 220))
        e = by_name.get(n)
        layout = getattr(e, "layout", None)
        if layout is not None:
            diag_list(n + ": particle attributes in the asset", sorted(getattr(layout, "vars", {})))
        for part, label in (("spawn", "spawn script input"), ("update", "update script input")):
            store = getattr(getattr(e, part, None), "store", None)
            if store is not None:
                diag_list(n + ": " + label, parameter_values(store))
        rec = getattr(system, "diag_recorders", {}).get(n)
        for at, snap in sorted((rec.snapshots if rec is not None else {}).items()):
            sprite = em["sizeUnit"] == "cm"
            box = "" if snap["box"] is None else ", spread %.2f x %.2f x %.2f m (x, up, y)" % (snap["box"][0] / 100, snap["box"][2] / 100, snap["box"][1] / 100)
            size = "" if snap["size"] is None else ", mean size " + " x ".join("%.3g" % (v / 100 if sprite else v) for v in snap["size"]) + (" m" if sprite else " (particle mesh scale, before each renderer's own mesh scale)")
            diag("COMPARE Unreal %s t=%ss: %d alive%s%s" % (n, at, snap["count"], box, size))

    for handle, version in getattr(system, "placeholders", []):
        try:
            from niagara_core import niagara
            script = system.export(version["UpdateScriptProps"]["Script"])
            usage = str(script["props"].get("Usage")).split("::")[-1]
            cooked = system.cooked.get((handle["Id"], usage, script["props"].get("UsageId") or niagara.NO_ID)) or {}
            store = niagara.Store(cooked.get("CookedExecutionParameterStore") or {})
            diag_list(handle["Name"] + ": GPU emitter, values still stored", parameter_values(store) or ["none"])
        except Exception as ex:
            diag(handle["Name"] + ": stored GPU values could not be read (" + type(ex).__name__ + ": " + str(ex) + ")")

    for line in UNREAD:
        diag(line)
    for em in emitters:
        for key, value in sorted(em.get("modules", {}).items()):
            diag(em["name"] + ": sent to Unity " + key + " = " + brief(value, 200))
        for r in em.get("renderers", []):
            diag(em["name"] + ": sent to Unity renderer " + brief({k: v for k, v in r.items() if k != "streams"}, 400))
    diag_losses(system, summaries, emitters)


HONOR_RENDERER_VISIBILITY = True    # False draws renderers that Unreal only shows to tagged views


def tagged_variants_drawn(items):
    """Indices of tagged renderers that are drawn anyway: when every enabled renderer of one kind carries a visibility tag
    they are alternative views of the same thing (one per camera), and hiding all of them leaves nothing, so the lowest tag is drawn."""
    groups = {}
    for i, (rtype, rp) in enumerate(items):
        if not rp.get("bIsEnabled", True):
            continue
        tag = rp.get("RendererVisibility")
        tag = int(tag) if isinstance(tag, (int, float)) and not isinstance(tag, bool) else 0
        g = groups.setdefault(str(rtype), {"untagged": 0, "tagged": []})
        if tag == 0:
            g["untagged"] += 1
        else:
            g["tagged"].append((tag, i))
    shown = set()
    if HONOR_RENDERER_VISIBILITY:
        for g in groups.values():
            if g["untagged"] == 0 and g["tagged"]:
                shown.add(min(g["tagged"])[1])
    return shown


def renderer_hidden(rp, show_tagged=False):
    """Why Unreal does not draw this renderer in an ordinary game view at the quality replayed, or None."""
    from niagara_core.niagara import QUALITY
    tag = rp.get("RendererVisibility")
    if HONOR_RENDERER_VISIBILITY and not show_tagged and isinstance(tag, (int, float)) and int(tag) != 0:
        return "its visibility tag is " + str(int(tag)) + " and Unreal shows it only to views with that tag (set HONOR_RENDERER_VISIBILITY to False in ParticleConverter.py to draw it anyway)"
    mask = (rp.get("Platforms") or {}).get("QualityLevelMask") if isinstance(rp.get("Platforms"), dict) else None
    if isinstance(mask, (int, float)) and not (int(mask) >> QUALITY) & 1:
        return "it is switched off at the quality level replayed (" + str(QUALITY) + ")"
    return None


GRADIENT_SAMPLES = 256


def gradient_overrides(system, emname, rp):
    """Material textures a renderer replaces with a Niagara colour curve, each sampled over 0..1 in linear colour."""
    found = []
    for bind in (rp.get("MaterialParameters") or {}).get("AttributeBindings") or []:
        param = str(bind.get("MaterialParameterName") or "")
        variable = bind.get("NiagaraVariable") or {}
        source = str(variable.get("Name") or "")
        if "ColorCurve" not in str(variable.get("TypeDef")):
            continue
        tail = "_" + source.replace(".", "_")
        curves = [e["props"] for e in getattr(system, "exports", None) or []
                  if e["type"] == "NiagaraDataInterfaceColorCurve" and str(e["name"]).endswith(tail)]
        lut = (curves[0].get("ShaderLUT") or []) if curves else []
        count = len(lut) // 4
        if count < 2 or len(lut) != count * 4 or any(c.get("ShaderLUT") != lut for c in curves):
            note("MISSING", emname + ": the material texture " + param + " comes from the colour curve " + source + " in Unreal, and its values could not be read")
            continue
        times = [_float(k.get("Time")) for name in ("RedCurve", "GreenCurve", "BlueCurve", "AlphaCurve")
                 for k in (curves[0].get(name) or {}).get("Keys") or []]
        first, last = (min(times), max(times)) if times else (0.0, 1.0)
        span = max(last - first, 1e-6)
        colors = []
        for i in range(GRADIENT_SAMPLES):
            x = min(max((i / float(GRADIENT_SAMPLES - 1) - first) / span, 0.0), 1.0) * (count - 1)
            a = min(int(x), count - 2)
            f = x - a
            colors.extend(round(float(lut[a * 4 + c] * (1.0 - f) + lut[a * 4 + 4 + c] * f), 5) for c in range(4))
        found.append({"param": param, "source": source, "colors": colors})
        note("INFERRED", emname + ": the material texture " + param + " is the colour curve " + source + " in Unreal, so it is baked into a gradient texture")
    return found


def renderer_spec(folder, emname, rtype_name, rp, show_tagged=False):
    import NiagaraPorter
    rp = Read(rp)
    rs = {"type": rtype_name.replace("Niagara", "").replace("RendererProperties", "")}
    rs["colorAttr"], rs["dpAttrs"] = NiagaraPorter.renderer_bindings(rp)
    rs["sortMode"] = str(rp.get("SortMode", "")).split("::")[-1]
    rs["castShadows"] = bool(rp.get("bCastShadows", False))
    hint = rp.get("SortOrderHint")
    rs["sortOrder"] = int(hint) if isinstance(hint, (int, float)) and not isinstance(hint, bool) else 0
    params = rp.get("MaterialParameters") or {}
    scalars = {}
    for entry in params.get("ScalarParameters") or []:
        pname, value = entry.get("MaterialParameterName"), entry.get("Value")
        if pname and pname != "None" and isinstance(value, (int, float)) and not isinstance(value, bool):
            scalars[str(pname)] = float(value)
    rs["materialScalars"] = scalars
    vectors = {}
    for kind in ("VectorParameters", "Vector4Parameters"):
        for entry in params.get(kind) or []:
            pname, value = entry.get("MaterialParameterName"), entry.get("Value")
            if pname and pname != "None" and isinstance(value, dict):
                xyzw = [value.get(a, value.get(b)) for a, b in (("R", "X"), ("G", "Y"), ("B", "Z"), ("A", "W"))]
                if all(isinstance(v, (int, float)) for v in xyzw):
                    vectors[str(pname)] = [float(v) for v in xyzw]
                    continue
            note("UNSUPPORTED", emname + ": renderer material vector override " + brief(entry, 120) + " could not be read")
    rs["materialVectors"] = vectors
    for kind in ("TextureParameters",):
        if params.get(kind):
            note("UNSUPPORTED", emname + ": renderer material " + kind + " " + brief(params[kind], 120) + " (only scalar and vector overrides are carried)")
    rs["hidden"] = renderer_hidden(rp, show_tagged)
    if show_tagged and not rs["hidden"]:
        note("INFERRED", emname + ": " + rs["type"] + " renderer has visibility tag " + str(int(rp.get("RendererVisibility") or 0)) + ", and so does every other renderer of its kind in this emitter, so they are views for different cameras; this lowest tag is drawn and the others are left out")
    if rs["hidden"]:
        note("APPLIED", emname + ": " + rs["type"] + " renderer left out, " + rs["hidden"])
    if rp.get("bEnableDistanceCulling"):
        note("UNSUPPORTED", emname + ": renderer camera distance culling (a Unity Particle System has no per-renderer distance cull)")
    if rs["type"] == "Sprite":
        rs.update({
            "material": asset_name(rp.get("Material")),
            "alignment": rp.get("Alignment", "ENiagaraSpriteAlignment::Unaligned").split("::")[-1],
            "facing": rp.get("FacingMode", "ENiagaraSpriteFacingMode::FaceCamera").split("::")[-1],
            "pivot": [rp.get("PivotInUVSpace", {}).get("X", 0.5), rp.get("PivotInUVSpace", {}).get("Y", 0.5)],
            "subImage": [rp.get("SubImageSize", {}).get("X", 1.0), rp.get("SubImageSize", {}).get("Y", 1.0)],
        })
    elif rs["type"] == "Mesh":
        listed = [m for m in (rp.get("Meshes") or []) if m and m.get("Mesh")]
        if not listed:
            rs["hidden"] = "its mesh list holds no mesh in the file"
            note("MISSING", emname + ": mesh renderer lists no mesh, left out (settings in the file: " + ", ".join(sorted(rp.keys())) + ")")
            return rs
        mesh = listed[0]
        mesh_name = asset_name(mesh.get("Mesh"))
        all_meshes = [asset_name(m.get("Mesh")) for m in listed]
        ov = rp.get("OverrideMaterials", [])
        mats = [asset_name(x.get("ExplicitMat")) for x in ov if x] if rp.get("bOverrideMaterials") is not False else []
        slots = []
        if not any(mats):
            slots = mesh_slots(folder, mesh_name)
            mats = [sl.get("material") for sl in slots]
            if any(mats):
                note("DEFAULT", emname + ": no override material, using the mesh's own materials (" + ", ".join(str(m) for m in mats) + ")")
            else:
                note("MISSING", emname + ": mesh renderer has no override material and the mesh data lists none, the particle will have no material")
        rs.update({
            "mesh": mesh_name,
            "meshes": all_meshes,
            "meshRotation": rot(mesh.get("Rotation")),
            "meshScale": vec(mesh.get("Scale"), (1, 1, 1)),
            "meshIndexAttr": NiagaraPorter.binding_name(rp, "MeshIndexBinding", "MeshIndex"),
            "materials": mats,
            "materialSlots": [sl.get("slot") for sl in slots],
            "facing": str(rp.get("FacingMode", "ENiagaraMeshFacingMode::Default")).split("::")[-1],
            "lockedAxis": vec(rp.get("LockedAxis"), (0.0, 0.0, 1.0)) if rp.get("bLockedAxisEnable") else None,
            "lockedAxisSpace": str(rp.get("LockedAxisSpace", "")).split("::")[-1],
            "pivotOffset": vec(rp.get("PivotOffset")),
            "meshPivot": vec(mesh.get("PivotOffset")),
        })
    elif rs["type"] == "Ribbon":
        rs["material"] = asset_name(rp.get("Material"))
        rs["facing"] = str(rp.get("FacingMode") or "").split("::")[-1]
    elif rs["type"] == "Decal":
        rs.update({
            "material": asset_name(rp.get("DecalMaterial") or rp.get("Material")),
            "alignment": "Unaligned",
            "facing": "FaceCamera",
            "pivot": [0.5, 0.5],
            "subImage": [1.0, 1.0],
        })
    elif rs["type"] == "Light":
        rs.update({
            "radiusScale": rp.get("RadiusScale", 1.0),
            "inverseSquared": rp.get("bUseInverseSquaredFalloff", False),
            "radiusAttr": NiagaraPorter.binding_name(rp, "RadiusBinding", "LightRadius"),
        })
    else:
        note("UNSUPPORTED", emname + ": renderer " + rs["type"] + " (a Unity Particle System has no equivalent)")
    skipped = [k + "=" + brief(dict.__getitem__(rp, k), 60) for k in rp.unread() if not k.endswith("Binding")]
    line = emname + ": " + rs["type"] + " renderer settings in Unreal that the converter does not read: " + ", ".join(skipped)
    if skipped and line not in UNREAD:
        UNREAD.append(line)
    return rs


def emitter_spec(folder, sysdata, handle):
    em_ref = handle.get("StatelessEmitter")
    emname = short(em_ref)
    emitters = [o for o in sysdata if o["Type"] == "NiagaraStatelessEmitter" and o["Name"] == emname]
    em = max(emitters, key=lambda o: len(o.get("Properties") or {}))
    ep = em.get("Properties") or {}
    ref_path = em_ref.get("ObjectPath")

    def outer_ok(o):
        outer = o.get("Outer") or {}
        if not outer.get("ObjectName", "").endswith(":" + emname + "'"):
            return False
        return not ref_path or not outer.get("ObjectPath") or outer["ObjectPath"] == ref_path

    mods = {}
    for o in sysdata:
        if o["Type"].startswith("NiagaraStatelessModule_") and outer_ok(o):
            mods[o["Type"].replace("NiagaraStatelessModule_", "")] = o.get("Properties", {})
    rends = [o for o in sysdata if "RendererProperties" in o["Type"] and outer_ok(o)]
    st = ep.get("EmitterState", {})
    spec = {
        "name": handle["Name"],
        "local": bool(ep.get("bLocalSpace", True)),
        "loop": {
            "duration": dist(st.get("LoopDuration")),
            "delay": dist(st.get("LoopDelay")),
            "delayEnabled": st.get("bLoopDelayEnabled", False),
            "delayFirstOnly": st.get("bDelayFirstLoopOnly", False),
            "behavior": st.get("LoopBehavior", "ENiagaraLoopBehavior::Infinite").split("::")[-1],
        },
        "spawn": [],
        "modules": {},
        "renderers": [],
    }
    if spec["loop"]["duration"] is None:
        note("DEFAULT", handle["Name"] + ": LoopDuration not exported, engine default 1.0 used")
    for s in ep.get("SpawnInfos", []):
        if not s.get("bEnabled", True):
            continue
        spec["spawn"].append({
            "type": s["Type"].split("::")[-1],
            "time": s.get("SpawnTime", 0.0),
            "amount": dist(s.get("Amount")),
            "rate": dist(s.get("Rate")),
        })
    init = mods.get("InitializeParticle", {})
    m = spec["modules"]
    m["lifetime"] = dist(init.get("LifetimeDistribution"))
    if m["lifetime"] is None:
        note("DEFAULT", handle["Name"] + ": lifetime not exported, engine default 1.0 used")
    m["color"] = dist(init.get("ColorDistribution"))
    if m["color"] is None:
        note("DEFAULT", handle["Name"] + ": initial color not exported, engine default white used")
    m["spriteSize"] = dist(init.get("SpriteSizeDistribution"))
    if m["spriteSize"] is None and any("Sprite" in r["Type"] for r in rends):
        note("DEFAULT", handle["Name"] + ": sprite size not exported, engine default 100x100 used")
    m["position"] = dist(init.get("InitialPositionDistribution"))
    m["rotation"] = dist(init.get("SpriteRotationDistribution"))
    m["meshScale"] = dist(init.get("MeshScaleDistribution"))
    if "ShapeLocation" in mods:
        s = mods["ShapeLocation"]
        m["shape"] = {
            "primitive": s.get("ShapePrimitive", "").split("::")[-1],
            "cylinderRadius": dist(s.get("CylinderRadius")),
            "cylinderHeight": dist(s.get("CylinderHeight")),
            "ringRadius": dist(s.get("RingRadius")),
            "heightMidpoint": dist(s.get("CylinderHeightMidpoint")),
            "boxSize": dist(s.get("BoxSize")),
            "planeSize": dist(s.get("PlaneSize")),
            "sphereRadius": dist(s.get("SphereRadius")),
            "discCoverage": dist(s.get("DiscCoverage")),
            "scale": dist(s.get("ShapeScale")),
            "offset": dist(s.get("TransformOffset")),
            "raw": [k for k in s.keys() if not k.endswith("Distribution")],
            "rawValues": {k: v for k, v in s.items() if isinstance(v, (str, int, float, bool)) or (isinstance(v, dict) and "Mode" in v)},
        }
    if "AddVelocity" in mods:
        av = mods["AddVelocity"]
        m["velocity"] = dist(av.get("LinearVelocityDistribution"))
        m["velocityType"] = str(av.get("VelocityType", "Linear")).split("::")[-1]
        m["velocityScale"] = dist(av.get("LinearVelocityScale"))
        m["cone"] = {
            "speed": dist(av.get("ConeVelocityDistribution")),
            "angle": av.get("ConeAngle", 45.0),
            "rotation": dist(av.get("ConeRotation")),
            "scale": dist(av.get("ConeVelocityScale")),
        }
        m["point"] = {
            "speed": dist(av.get("PointVelocityDistribution")),
            "origin": vec(av.get("PointOrigin")) if isinstance(av.get("PointOrigin"), dict) else None,
            "scale": dist(av.get("PointVelocityScale")),
        }
    if "Drag" in mods:
        m["drag"] = dist(mods["Drag"].get("DragDistribution"))
        if m["drag"] is None:
            note("DEFAULT", handle["Name"] + ": Drag module present without value, ignored")
    if "GravityForce" in mods:
        m["gravity"] = dist(mods["GravityForce"].get("GravityDistribution"),
                            {"min": {"X": 0.0, "Y": 0.0, "Z": -980.0}, "max": {"X": 0.0, "Y": 0.0, "Z": -980.0}})
    if "AccelerationForce" in mods:
        m["acceleration"] = dist(mods["AccelerationForce"].get("AccelerationDistribution"))
    if "SpriteRotationRate" in mods:
        m["rotationRate"] = dist(mods["SpriteRotationRate"].get("RotationRateDistribution"))
    if "InitialMeshOrientation" in mods:
        m["meshOrientation"] = rpy_dist(dist(mods["InitialMeshOrientation"].get("Rotation")))
    if "SubUVAnimation" in mods:
        sub = mods["SubUVAnimation"]
        m["subUV"] = {"frames": sub.get("NumFrames", 16), "mode": str(sub.get("AnimationMode", "")).split("::")[-1]}
    if "ScaleColor" in mods:
        m["scaleColor"] = dist(mods["ScaleColor"].get("ScaleDistribution"))
    if "ScaleSpriteSize" in mods:
        m["scaleSpriteSize"] = dist(mods["ScaleSpriteSize"].get("ScaleDistribution"))
    if "ScaleMeshSize" in mods:
        m["scaleMeshSize"] = dist(mods["ScaleMeshSize"].get("ScaleDistribution"))
    if "CameraOffset" in mods:
        m["cameraOffset"] = dist(mods["CameraOffset"].get("CameraOffsetDistribution"))
        note("UNSUPPORTED", handle["Name"] + ": camera offset " + str(m["cameraOffset"].get("values")) + " (shader-side in Unity, not applied)")
    if "DynamicMaterialParameters" in mods:
        dm = {}
        for k, v in mods["DynamicMaterialParameters"].items():
            ch = {}
            for c in "XYZW":
                dd = dist(v.get(c + "ChannelDistribution"))
                if dd:
                    ch[c] = dd
            if ch:
                dm[k] = ch
        m["dynamicParams"] = dm
        if any(("binding" in c or c.get("mode") in ("UniformCurve", "NonUniformCurve")) for p in dm.values() for c in p.values()):
            note("UNSUPPORTED", handle["Name"] + ": dynamic material parameters with curves/bindings (not applied; shader needs custom vertex streams)")
    # a module the asset stores with no settings at all is the engine's default and changes nothing (SolveVelocitiesAndForces with no drag or force)
    spec["unhandledModules"] = sorted(k for k in mods if k not in HANDLED_MODULES and mods[k])
    if spec["unhandledModules"]:
        spec["unhandledRaw"] = {k: mods[k] for k in spec["unhandledModules"]}
        described = [k + " (settings: " + ", ".join(sorted(mods[k].keys())) + ")" if mods[k] else k for k in spec["unhandledModules"]]
        note("UNSUPPORTED", handle["Name"] + ": Niagara modules not converted: " + ", ".join(described))
    drawn_tagged = tagged_variants_drawn([(r["Type"], r.get("Properties", {})) for r in rends])
    for ri, r in enumerate(rends):
        rs_spec = renderer_spec(folder, handle["Name"], r["Type"], r.get("Properties", {}), ri in drawn_tagged)
        if not rs_spec.get("hidden"):
            spec["renderers"].append(rs_spec)
    return spec


def system_spec(folder, sysname):
    data = load(folder, sysname)
    if data is None:
        note("MISSING", "niagara system " + sysname + ".json")
        return None
    sysobj = [o for o in data if o["Type"] == "NiagaraSystem"][0]
    out = {"name": sysname, "emitters": []}
    for h in sysobj["Properties"]["EmitterHandles"]:
        if not h.get("bIsEnabled", True):
            continue
        if h.get("EmitterMode", "").endswith("Stateless") and h.get("StatelessEmitter"):
            out["emitters"].append(emitter_spec(folder, data, h))
        else:
            note("UNSUPPORTED", sysname + ": enabled non-stateless emitter " + h["Name"])
    return out


def xyz(v):
    return {"X": v[0], "Y": v[1], "Z": v[2]}


def span3(rng):
    return {"min": xyz(rng["min"]), "max": xyz(rng["max"])}


def span1(rng, index=0):
    return {"min": rng["min"][index], "max": rng["max"][index]}


def resample(points, keys, count):
    pts = sorted(points, key=lambda p: p["t"])
    out = []
    for i in range(count):
        t = i / (count - 1) if count > 1 else 0.0
        if t <= pts[0]["t"]:
            out.append({k: pts[0][k] for k in keys})
            continue
        if t >= pts[-1]["t"]:
            out.append({k: pts[-1][k] for k in keys})
            continue
        for a, b in zip(pts, pts[1:]):
            if a["t"] <= t <= b["t"]:
                f = (t - a["t"]) / (b["t"] - a["t"]) if b["t"] > a["t"] else 0.0
                out.append({k: a[k] + (b[k] - a[k]) * f for k in keys})
                break
    return out


MEAN_FIT_PARTICLES = 20
MEAN_FIT_SKEW = 0.15


def fit_size_range(lo, hi, mean, particles):
    """Unity draws a start size evenly between two values. When Unreal's sizes bunch toward one end of their range,
    the far end is pulled in so that Unity's average matches Unreal's. (min, max, axes changed)"""
    lo, hi, changed = dict(lo), dict(hi), []
    if particles < MEAN_FIT_PARTICLES:
        return lo, hi, changed
    for k in ("x", "y", "z"):
        if k not in lo or k not in hi or k not in mean:
            continue
        mid = (lo[k] + hi[k]) / 2.0
        if abs(mean[k] - mid) <= MEAN_FIT_SKEW * max(abs(mean[k]), 1e-9):
            continue
        if mean[k] < mid:
            hi[k] = round(max(lo[k], 2.0 * mean[k] - lo[k]), 4)
        else:
            lo[k] = round(min(hi[k], 2.0 * mean[k] - hi[k]), 4)
        changed.append(k)
    return lo, hi, changed


def stream_spec(emname, em, rs):
    st = em.get("streams") or {}
    out = {"color": None, "dp": []}
    if em.get("noAge") and not st:
        note("MISSING", emname + ": its particles have no Age or Lifetime attribute, so colour and Dynamic Parameter curves over age cannot be read; the renderer keeps its material values")
    c = st.get(rs.get("colorAttr"))
    if c and c["width"] == 4:
        n = len(c["mean"])
        out["color"] = [{"t": i / float(n - 1), "r": m[0], "g": m[1], "b": m[2], "a": m[3]} for i, m in enumerate(c["mean"])]
        if all(abs(q["a"]) < 1e-6 for q in out["color"]):
            # Unreal draws these particles, so its material does not use the colour's alpha; a zero alpha sent to Unity would hide them
            for q in out["color"]:
                q["a"] = 1.0
            note("INFERRED", emname + ": the particle colour's alpha is 0 for its whole life in Unreal yet it is drawn, so its material ignores it; alpha 1 is sent to Unity so the particles are not hidden")
        spread = max(max(abs(hi[k] - lo[k]) for k in range(3)) for lo, hi in zip(c["min"], c["max"]))
        if spread > 0.02 * max(max(m[:3]) for m in c["mean"]):
            note("APPROX", emname + ": colour attribute " + rs["colorAttr"] + " differs between particles (up to " + str(round(spread, 3)) + " apart), the average over all particles is used")
    for attr in [rs.get("colorAttr")] + list(rs.get("dpAttrs") or []):
        if attr in (em.get("incompleteStreams") or []):
            note("MISSING", emname + ": " + str(attr) + " changes with the particle's age but no particle lived out its life in " + str(em.get("streamSeconds", "the replay")) + " seconds of play, so its curve is not carried")
    for i, attr in enumerate(rs.get("dpAttrs") or []):
        s = st.get(attr)
        if not s or s["width"] != 4:
            continue
        comps = []
        for k in range(4):
            lo = [p[k] for p in s["min"]]
            hi = [p[k] for p in s["max"]]
            mid = [p[k] for p in s["mean"]]
            spread = max(b - a for a, b in zip(lo, hi))
            drift = max(mid) - min(mid)
            if spread < 1e-3 and drift < 1e-3:
                comps.append({"mode": "const", "value": sum(mid) / len(mid)})
            elif spread <= 0.1 * drift or spread < 1e-3:
                comps.append({"mode": "curve", "values": mid})
                if spread > 0.02 * drift:
                    note("APPROX", emname + ": " + attr + " component " + "xyzw"[k] + " varies slightly between particles (up to " + str(round(spread, 4)) + "), the average curve is used")
            elif drift <= 0.1 * spread:
                comps.append({"mode": "range", "min": min(lo), "max": max(hi)})
            else:
                comps.append({"mode": "curves", "min": lo, "max": hi})
                note("APPROX", emname + ": " + attr + " component " + "xyzw"[k] + " is a random range that also changes with age, Unity picks between the lowest and highest curve")
        out["dp"].append({"index": i, "attr": attr, "comps": comps})
    return out


def _channel_samples(d, points):
    """One Dynamic Material Parameter channel of a stateless emitter as a stream component: a constant, a range
    a particle draws from, or the curve over normalised age sampled on `points` points. (component, uses binding)"""
    if not d:
        return {"mode": "const", "value": 0.0}, False
    if d.get("binding"):
        return {"mode": "const", "value": 0.0}, True
    mode = str(d.get("mode") or "")
    values = d.get("values")
    if values and ("Curve" in mode or "Gradient" in mode):
        vals = [float(v) if not isinstance(v, dict) else float(next(iter(v.values()))) for v in values]
        a, b = (d.get("timeRange") or [0.0, 1.0])
        a, b = (0.0 if a is None else float(a)), (1.0 if b is None else float(b))
        span = max(b - a, 1e-9)
        out = []
        for i in range(points):
            x = min(max((i / float(points - 1) - a) / span, 0.0), 1.0) * (len(vals) - 1)
            lo = min(int(x), len(vals) - 1)
            hi = min(lo + 1, len(vals) - 1)
            out.append(vals[lo] * (1 - (x - lo)) + vals[hi] * (x - lo))
        if max(out) - min(out) < 1e-6:
            return {"mode": "const", "value": out[0]}, False
        return {"mode": "curve", "values": out}, False
    lo = d.get("min", values[0] if values else 0.0)
    hi = d.get("max", values[-1] if values and "Range" in mode else lo)
    lo, hi = float(lo), float(hi)
    if "Constant" in mode or abs(hi - lo) < 1e-9:
        return {"mode": "const", "value": lo}, False
    return {"mode": "range", "min": min(lo, hi), "max": max(lo, hi)}, False


def stateless_dp_streams(name, spec, rs, points=16):
    """Dynamic Material Parameters of a stateless emitter straight from its module: its particles have no Age
    attribute to replay, but the module's curves are over normalised age already."""
    dm = spec["modules"].get("dynamicParams")
    if not dm:
        return None
    out, bound = [], False
    for key in sorted(dm):
        digits = "".join(ch for ch in key if ch.isdigit())
        index = int(digits) if digits else 0
        attrs = rs.get("dpAttrs") or []
        attr = attrs[index] if index < len(attrs) else key
        comps = []
        for c in "XYZW":
            comp, uses = _channel_samples(dm[key].get(c), points)
            comps.append(comp)
            bound = bound or uses
        out.append({"index": index, "attr": attr, "comps": comps})
    return out, bound


def light_stream_spec(emname, em, rs):
    st = em.get("streams") or {}
    out = {"color": None, "radius": None}
    c = st.get(rs.get("colorAttr"))
    if c and c["width"] == 4:
        n = len(c["mean"])
        out["color"] = [{"t": i / float(n - 1), "r": m[0], "g": m[1], "b": m[2], "a": m[3]} for i, m in enumerate(c["mean"])]
    r = st.get(rs.get("radiusAttr"))
    if r and r["width"] == 1:
        out["radius"] = [m[0] for m in r["mean"]]
    for attr in (rs.get("colorAttr"), rs.get("radiusAttr")):
        if attr in (em.get("incompleteStreams") or []):
            note("MISSING", emname + ": light attribute " + str(attr) + " changes with the particle's age but no particle lived out its life in " + str(em.get("streamSeconds", "the replay")) + " seconds of play, so it is not carried")
    if out["radius"] is None:
        note("DEFAULT", emname + ": light radius not read from the replay, Unity range uses 100 cm x RadiusScale")
    else:
        note("APPROX", emname + ": light radius and colour change over the particle's life in Unreal, the Unity light uses their average")
    return out


def replay_position(em):
    """Where the replay's particles were born, as the smallest and largest value of each axis in cm (None if nothing spawned)."""
    pos = (em.get("initial") or {}).get("Position")
    if not pos or not em.get("totalBorn"):
        return None
    return {"min": [float(v) for v in pos["min"]], "max": [float(v) for v in pos["max"]], "births": int(em["totalBorn"])}


def _blend(a, b, f):
    if isinstance(a, dict):
        return {k: (a[k] + (b[k] - a[k]) * f if isinstance(a[k], (int, float)) and not isinstance(a[k], bool) and k != "t" else a[k]) for k in a}
    if isinstance(a, (list, tuple)):
        return [x + (y - x) * f for x, y in zip(a, b)]
    return a + (b - a) * f


def hold(seq, frac):
    """A curve Unreal plays over a short lifetime, as the same curve over a longer one: it runs in the first `frac` of it, then holds its last value."""
    n = len(seq)
    if n < 2 or frac >= 0.999:
        return seq
    count = int(min(512, max(32, math.ceil(n / frac))))
    out = []
    for k in range(count):
        x = min((k / (count - 1)) / frac, 1.0) * (n - 1)
        a = min(int(x), n - 1)
        b = min(a + 1, n - 1)
        out.append(_blend(seq[a], seq[b], x - a))
    if isinstance(out[0], dict) and "t" in out[0]:
        for k, o in enumerate(out):
            o["t"] = k / (count - 1)
    return out


def hold_emitter(mods, renderers, frac):
    for key in ("scaleSpriteSize", "scaleMeshSize", "scaleColor"):
        if mods.get(key) and mods[key].get("values"):
            mods[key] = dict(mods[key], values=hold(mods[key]["values"], frac))
    for rs in renderers:
        st = rs.get("streams")
        if not st:
            continue
        if st.get("color"):
            st["color"] = hold(st["color"], frac)
        for dp in st.get("dp") or []:
            for comp in dp.get("comps") or []:
                if comp.get("mode") == "curve":
                    comp["values"] = hold(comp["values"], frac)
                elif comp.get("mode") == "curves":
                    comp["min"] = hold(comp["min"], frac)
                    comp["max"] = hold(comp["max"], frac)
        if st.get("radius"):
            st["radius"] = hold(st["radius"], frac)


def scripted_emitter_spec(loader, system, em, seconds):
    """An emitter the replay played (one that is not stateless) as the same emitter spec the Unity builder reads."""
    import NiagaraPorter
    name = em["name"]
    if em["totalBorn"] == 0:
        note("UNSUPPORTED", name + ": spawned nothing in the " + str(seconds) + " seconds played, left out")
        return None
    bursts, rate, period = em["bursts"], em["rate"], em["loopPeriod"]
    one_shot = bool(bursts) and not rate and not period
    last = max([b["time"] for b in bursts] or [0.0])
    duration = period if period else max(float(seconds), last + 0.1)
    spawn = [{"type": "Burst", "time": b["time"], "amount": {"min": b["count"], "max": b["count"]}} for b in bursts]
    if rate:
        spawn.append({"type": "Rate", "rate": {"min": rate, "max": rate}})
    life_min, life_max = em["lifetimeMin"], em["lifetimeMax"]
    if em["persistent"] or life_max <= 0:
        real_life = em["lifetimeMax"]
        loop_info = em.get("persistLoop")
        if loop_info:
            life_min = life_max = loop_info["seconds"]
            hold_frac = None
            duration = loop_info["seconds"]
            one_shot = False
            note("INFERRED", name + ": its particles never die in Unreal and its Dynamic Parameters repeat every " + str(loop_info["period"]) + " s after the first " + str(loop_info["settle"]) + " s, so Unity plays " + str(loop_info["periods"]) + " of those cycles (" + str(loop_info["seconds"]) + " s) and starts the particle again; the curves are read from the repeating part, so the first " + str(loop_info["settle"]) + " s of start-up is not reproduced")
        elif 0 < real_life < PERSIST_LIFE and em.get("persistSeconds"):
            life_min = life_max = PERSIST_LIFE
            hold_frac = min(1.0, em["persistSeconds"] / PERSIST_LIFE)
            note("APPROX", name + ": its particles never die in Unreal and their Dynamic Parameters keep changing without repeating; they are read over " + str(round(em["persistSeconds"], 1)) + " s of Unreal play and hold their last value after that in Unity")
        elif 0 < real_life < PERSIST_LIFE:
            life_min = life_max = PERSIST_LIFE
            hold_frac = real_life / PERSIST_LIFE
            note("INFERRED", name + ": its particles never die in Unreal, so they live " + str(int(PERSIST_LIFE)) + " s in Unity; the curves run over Unreal's " + str(round(real_life, 3)) + " s and then hold")
        else:
            life_min = life_max = PERSIST_LIFE
            hold_frac = None
            note("APPROX", name + ": its particles have no lifetime and were still alive when the replay ended, so they live " + str(int(PERSIST_LIFE)) + " s in Unity")
    else:
        hold_frac = None
    init = em.get("initial") or {}
    mods = {"lifetime": {"min": life_min, "max": life_max}}
    sprite = em["sizeUnit"] == "cm"
    start = em["startSize"]
    rng = em.get("startSizeRange")
    lo = (rng or {}).get("min") or start
    hi = (rng or {}).get("max") or start
    spread = em.get("sizeSpread")
    if spread:
        lo, hi, fitted = fit_size_range(lo, hi, start, spread["particles"])
        if fitted:
            em["sizeMeanFit"] = True
            note("APPROX", name + ": Unreal's starting sizes on axis " + "/".join(fitted) + " are not spread evenly, so the range is narrowed to keep the average size; the rarest sizes are not drawn")
    if sprite:
        mods["spriteSize"] = {"min": xyz([lo["x"], lo["y"], 0.0]), "max": xyz([hi["x"], hi["y"], 0.0])}
    else:
        mods["meshScale"] = {"min": xyz([lo["x"], lo["y"], lo["z"]]), "max": xyz([hi["x"], hi["y"], hi["z"]])}
    if spread:
        note("INFERRED", name + ": each of the " + str(spread["particles"]) + " particles starts at its own random size (" + ", ".join(
            k + " " + str(round(abs(lo[k]), 2)) + " to " + str(round(abs(hi[k]), 2)) for k in ("x", "y", "z") if abs(hi[k] - lo[k]) > 1e-3 * max(abs(hi[k]), 1e-9)) +
            "), the size shape over life is the same for all, so the range is kept and the shape is averaged on its own")
        if spread.get("mixedSign"):
            note("APPROX", name + ": the starting size is negative for some particles and positive for others on axis " + "/".join(spread["mixedSign"]) +
                 " in Unreal; Unity cannot mirror a single particle, so the sign of the larger group is used for all")
    curve = em["sizeCurve"]
    if curve and max(abs(p[a] - 1.0) for p in curve for a in ("x", "y", "z") if a in p) > 1e-3:
        values = [{"X": v["x"], "Y": v["y"], "Z": v["z"]} for v in resample(curve, ("x", "y", "z"), len(curve))]
        mods["scaleSpriteSize" if sprite else "scaleMeshSize"] = {"values": values}
    if em["colorCurve"]:
        mods["scaleColor"] = {"values": [{"R": v["r"], "G": v["g"], "B": v["b"], "A": v["a"]} for v in resample(em["colorCurve"], ("r", "g", "b", "a"), len(em["colorCurve"]))]}
    if hold_frac and em.get("persistSeconds") and not em.get("persistLoop") and 0 < em["lifetimeMax"] < em["persistSeconds"]:
        hold_emitter(mods, [], em["lifetimeMax"] / em["persistSeconds"])
    if "Velocity" in init:
        mods["velocity"] = span3(init["Velocity"])
        mods["velocityType"] = "Linear"
    if "Position" in init:
        mods["position"] = span3(init["Position"])
        fit = em.get("positionShape")
        if fit and fit.get("kind") in ("sphere", "shell", "disc", "ring", "rect", "line", "edges", "cone"):
            mods["positionShape"] = fit
            note("INFERRED", name + ": spawn positions form a " + {"sphere": "filled sphere", "shell": "sphere surface", "disc": "flat disc", "ring": "flat ring", "rect": "flat rectangle", "line": "straight line", "edges": "set of box edges", "cone": "filled cone"}[fit["kind"]] + " (" + str(fit["n"]) + " births), so Unity uses that shape instead of a box")
        if em["local"] is False:
            note("INFERRED", name + ": world-space emitter, simulated in Unity world space")
    if "SpriteRotation" in init and sprite:
        mods["rotation"] = span1(init["SpriteRotation"])
    if "MeshOrientation" in init and not sprite:
        mods["meshOrientation"] = span3(init["MeshOrientation"])
    motion = em.get("motion") or {}
    if motion.get("speed") or motion.get("added") or motion.get("spread"):
        mods["velocityFit"] = {"speed": motion.get("speed"), "added": motion.get("added"), "spread": motion.get("spread"), "life": motion.get("life") or life_max}
    if motion.get("rotation") and sprite:
        mods["rotationFit"] = {"delta": motion["rotation"], "life": motion.get("life") or life_max}
    spin = motion.get("meshSpin")
    if spin and not sprite:
        if "min" in spin or "delta" in spin or "axes" in spin:
            mods["meshSpin"] = spin
        if spin.get("offAxis"):
            note("MISSING", name + ": mesh particles tumble on more than one axis; each axis gets its range of average turn rates, so the tumble is close but not identical")
        if spin.get("uneven"):
            note("MISSING", name + ": mesh spin changes speed but no particle lived out its life in the replay, so it is not carried")
    if motion.get("width"):
        mods["ribbonWidth"] = motion["width"]
    if em.get("ribbonPaths"):
        mods["ribbonPaths"] = {"strands": em["ribbonPaths"], "period": seconds}
    if em.get("ribbonCount") == 0:
        note("MISSING", name + ": several ribbons are alive at once and Unity cannot tell them apart, so its ribbon may join particles of different ribbons")
    elif (em.get("ribbonCount") or 1) > 1:
        mods["ribbonCount"] = em["ribbonCount"]
    if em.get("radialBirth"):
        mods["radialBirth"] = em["radialBirth"]
        mods.pop("velocity", None)
        mods.pop("velocityFit", None)
        note("INFERRED", name + ": every particle starts moving straight out from one point, built as a Unity sphere shape so the direction matches its position")
    orbit = em.get("orbit")
    if orbit:
        mods["orbit"] = orbit
        for replaced in ("velocity", "velocityFit", "position", "positionShape", "radialBirth"):
            mods.pop(replaced, None)
        note("INFERRED", name + ": " + str(orbit["particles"]) + " particles circle the emitter (drawn at " + str(orbit["attribute"]) +
             "), built with Unity's Orbital velocity: radius " + "%.0f to %.0f cm, %.1f to %.1f degrees/s" % tuple(orbit["radius"] + orbit["rate"]) +
             "; they start on the orbit, without Unreal's brief burst outwards")
    if em.get("viewFade"):
        mods["viewFade"] = em["viewFade"]
        note("APPROX", name + ": Unreal grows it with viewing distance (hidden within " + "%.0f m, full from %.0f m" % tuple(v / 100 for v in em["viewFade"]) +
             "); Unity keeps it full size and fades its brightness over the same distances")
    emitter = next((e for e in system.emitters if e.name == name), None)
    renderers = []
    exports = list(NiagaraPorter.renderer_exports(system, emitter) if emitter is not None else [])
    drawn_tagged = tagged_variants_drawn(exports)
    for src_index, (rtype, props) in enumerate(exports):
        if props.get("bIsEnabled", True):
            rs = renderer_spec(loader, name, rtype, props, src_index in drawn_tagged)
            if rs.get("hidden"):
                continue
            rs["srcIndex"] = src_index
            rs["materialGradients"] = gradient_overrides(system, name, props)
            if rs["type"] == "Mesh" and len(rs.get("meshes") or []) > 1:
                # Unreal draws a mesh by the particle's mesh index; with no such attribute every particle is index 0
                have = getattr(getattr(emitter, "layout", None), "vars", None)
                if have is not None and rs.get("meshIndexAttr") not in have:
                    note("INFERRED", name + ": the renderer lists " + str(len(rs["meshes"])) + " meshes but the emitter has no " + str(rs.get("meshIndexAttr")) + " attribute, so every particle uses the first mesh (" + str(rs["mesh"]) + ") as in Unreal")
                    rs["meshes"] = [rs["mesh"]]
            if rs["type"] in ("Mesh", "Sprite", "Decal"):
                rs["streams"] = stream_spec(name, em, rs)
            elif rs["type"] == "Light":
                rs["streams"] = light_stream_spec(name, em, rs)
            renderers.append(rs)
    if not renderers:
        note("UNSUPPORTED", name + ": no enabled renderer")
        return None
    note("APPROX", name + ": scripted emitter, built from a replay of its scripts (spawn counts, lifetime, colour and size curves, and starting position, velocity and rotation as ranges)")
    if em.get("stretched"):
        note("INFERRED", name + ": its mesh stays flat until the game raises " + ", ".join(em["requires"]) + ", so the replay held it there; the game's animation of that value is not reproduced")
    elif em["requires"]:
        note("INFERRED", name + ": only emits when the game sets " + ", ".join(r if "=" in r else r + "=1" for r in em["requires"]) + ", the replay set it")
    start_delay = 0.0
    if rate and not period and not bursts:
        first = float(em.get("firstBirth") or 0.0)
        gap = first - 1.0 / rate
        if gap > 0.05:
            start_delay = round(gap, 3)
            note("INFERRED", name + ": first particle appears at " + str(round(first, 3)) + " s in Unreal, a start delay of " + str(start_delay) + " s is added so Unity's rate spawning lines up")
        elif gap < -0.02:
            # Unity's rate spawning makes its first particle one interval (1/rate) after it starts, but Unreal's came
            # earlier, so every later particle would be one short. Spawn that first particle as a burst when
            # Unreal did, then let the rate carry on from there (the rate already leaves the first particle out).
            start_delay = round(first, 3)
            spawn.append({"type": "Burst", "time": 0.0, "amount": {"min": 1, "max": 1}, "aligned": True})
            note("INFERRED", name + ": first particle appears at " + str(round(first, 3)) + " s in Unreal, before one spawn interval (" + str(round(1.0 / rate, 3)) + " s) has passed, so Unity spawns it as a burst and the rate carries on from there")
    return {
        "name": name,
        **({"holdFrac": hold_frac} if hold_frac else {}),
        "local": bool(em["local"]),
        "maxAlive": int(em["maxAlive"]),
        "loop": {"duration": {"min": duration, "max": duration}, "delay": ({"min": start_delay, "max": start_delay} if start_delay else None),
                 "delayEnabled": bool(start_delay), "delayFirstOnly": bool(start_delay),
                 "behavior": "Once" if one_shot else "Infinite"},
        "spawn": spawn,
        "modules": mods,
        "renderers": renderers,
        "unhandledModules": [],
    }


PERSIST_LIFE = 3600.0
PLACEHOLDER_LIFETIME = 5.0
PLACEHOLDER_SPRITE_CM = 100.0
PLACEHOLDER_DEFAULT_COUNT = 32
PLACEHOLDER_MAX_COUNT = 200
PLACEHOLDER_SPEED_XY_CM = 150.0
PLACEHOLDER_SPEED_Z_CM = (100.0, 300.0)


def _float(v, default=0.0):
    try:
        return float(v)
    except (TypeError, ValueError):
        return default


def _box(bounds):
    """An emitter's fixed bounds as (min, max) in cm, or None when the asset does not hold a usable box."""
    if not isinstance(bounds, dict) or bounds.get("IsValid") is False:
        return None
    lo, hi = bounds.get("Min"), bounds.get("Max")
    if not isinstance(lo, dict) or not isinstance(hi, dict):
        return None
    a = [_float(lo.get(k)) for k in "XYZ"]
    b = [_float(hi.get(k)) for k in "XYZ"]
    if all(abs(y - x) < 1e-6 for x, y in zip(a, b)):
        return None
    return [min(x, y) for x, y in zip(a, b)], [max(x, y) for x, y in zip(a, b)]


def _export_index(ref):
    path = (ref or "").rpartition(".")[2]
    return int(path) if path.isdigit() else None


def stored_curves(system, emitter_name):
    """The sampled curves an emitter's cooked update script still holds: [(width, samples)] in asset order, widths 4 (colour) and 1 (float)."""
    exports = getattr(system, "exports", None) or []
    pattern = re.compile("^" + re.escape(emitter_name) + r"_\d+$")
    found = []
    for e in exports:
        if e["type"] not in ("NiagaraDataInterfaceCurve", "NiagaraDataInterfaceColorCurve"):
            continue
        si = _export_index(e.get("outer"))
        if si is None or si >= len(exports) or exports[si]["name"] != "UpdateScript":
            continue
        ei = _export_index(exports[si].get("outer"))
        if ei is None or ei >= len(exports) or not pattern.match(exports[ei]["name"]):
            continue
        lut = e["props"].get("ShaderLUT") or []
        width = 4 if e["type"] == "NiagaraDataInterfaceColorCurve" else 1
        count = int(_float(e["props"].get("LUTNumSamplesMinusOne"))) + 1
        if len(lut) != count * width or count < 2 or not all(isinstance(v, (int, float)) for v in lut):
            continue
        found.append((width, [[float(v) for v in lut[i * width:(i + 1) * width]] for i in range(count)]))
    return found


def _resample_samples(samples, count=16):
    n = len(samples)
    out = []
    for k in range(count):
        x = k / (count - 1) * (n - 1)
        a = min(int(x), n - 1)
        b = min(a + 1, n - 1)
        out.append([u + (v - u) * (x - a) for u, v in zip(samples[a], samples[b])])
    return out


def placeholder_curves(system, name, sprite):
    """Colour, alpha and size over a particle's life for a GPU emitter placeholder, from the curves its cook still stores. Which attribute a
    float curve drives is not stored, so it is inferred and reported."""
    curves = stored_curves(system, name)
    colours = [c for w, c in curves if w == 4]
    floats = [c for w, c in curves if w == 1]
    if not colours and not floats:
        return {}, None
    mods = {}
    notes = []
    colour = _resample_samples(colours[0]) if colours else None
    alpha_free = colour is not None and max(c[3] for c in colour) < 0.01
    alpha = size = None
    if floats:
        if colour is None or alpha_free:
            alpha = _resample_samples(floats[0])
            notes.append("first float curve as alpha")
            if len(floats) > 1:
                size = _resample_samples(floats[1])
                notes.append("second float curve as size")
        else:
            size = _resample_samples(floats[0])
            notes.append("float curve as size")
        if len(floats) > 2:
            notes.append(str(len(floats) - 2) + " further float curves not used")
    if colour is not None:
        notes.insert(0, "colour curve as colour over life")
    values = []
    for k in range(16):
        c = colour[k] if colour is not None else [1.0, 1.0, 1.0, 1.0]
        a = alpha[k][0] if alpha is not None else c[3]
        values.append({"R": c[0], "G": c[1], "B": c[2], "A": a})
    if colour is not None or alpha is not None:
        mods["scaleColor"] = {"values": values}
    if size is not None:
        mods["scaleSpriteSize" if sprite else "scaleMeshSize"] = {"values": [{"X": v[0], "Y": v[0], "Z": v[0]} for v in size]}
    return mods, "; ".join(notes) + " (the curves are stored over 0 to 1 of the particle's life, which Unreal does not say outright)"


def uncooked_inputs(system, handle, version):
    """Module inputs an uncooked emitter still stores, as {(module, input): [floats]}. Empty for a cooked system."""
    if any(key[0] == handle.get("Id") for key in getattr(system, "cooked", {})):
        return {}
    found = {}
    for stage in ("SpawnScriptProps", "UpdateScriptProps", "EmitterUpdateScriptProps"):
        try:
            props = system.export(version[stage]["Script"])["props"]
            store = props.get("RapidIterationParameters") or {}
            data = bytes(store.get("ParameterData") or [])
            for p in store.get("SortedParameterOffsets") or []:
                m = re.search(r"\.(InitializeParticle|SpawnRate|ShapeLocation|SphereLocation)\d*\.([^.]+)$", str(p.get("Name")))
                kind = str((p.get("TypeDef") or {}).get("ClassStructOrEnum"))
                width = 4 if "LinearColor" in kind else 3 if "Vector3" in kind or "NiagaraPosition" in kind else 2 if "Vector2" in kind else 1 if "Float" in kind else 0
                at = p.get("Offset")
                if m and width and at is not None and at + 4 * width <= len(data):
                    found[(m.group(1), m.group(2))] = list(struct.unpack_from("<%df" % width, data, at))
        except Exception:
            continue
    return found


def stored_range(found, name):
    """(min, max) of an InitializeParticle input. When both the fixed and the random forms are stored, the random pair is taken:
    which one the module uses is a switch the cook drops, and a stored Min/Max pair is a value somebody set."""
    fixed = found.get(("InitializeParticle", name))
    low, high = found.get(("InitializeParticle", name + " Min")), found.get(("InitializeParticle", name + " Max"))
    if fixed is not None and low is None and high is None:
        return fixed, fixed
    if low is not None and high is not None:
        return low, high
    return None


def gpu_placeholder_spec(loader, system, handle, version):
    """A GPU emitter whose cook kept only the compiled GPU shader, built from what the asset still stores: its renderers
    (material or mesh), whether it simulates in local space, its fixed bounds as the area particles spread over, and its
    particle allocation as the particle count. Lifetime and size are guesses, so it is reported as a placeholder."""
    import NiagaraPorter
    from types import SimpleNamespace
    name = handle["Name"]
    renderers = []
    for src_index, (rtype, props) in enumerate(NiagaraPorter.renderer_exports(system, SimpleNamespace(version=version))):
        if not props.get("bIsEnabled", True):
            continue
        try:
            rs = renderer_spec(loader, name, rtype, props)
        except Exception as ex:
            note("MISSING", name + ": a " + rtype + " of this GPU emitter could not be read (" + type(ex).__name__ + ": " + str(ex) + ")")
            continue
        if rs.get("hidden"):
            continue
        if rs["type"] not in ("Sprite", "Mesh", "Decal"):
            note("UNSUPPORTED", name + ": " + rs["type"] + " renderer of a GPU emitter is not drawn in its placeholder")
            continue
        rs["srcIndex"] = src_index
        renderers.append(rs)
    if not renderers:
        return None
    life = PLACEHOLDER_LIFETIME
    mode = str(version.get("AllocationMode") or "").split("::")[-1]
    stored = int(_float(version.get("PreAllocationCount")))
    count = min(stored if stored > 0 else PLACEHOLDER_DEFAULT_COUNT, PLACEHOLDER_MAX_COUNT)
    mods = {"lifetime": {"min": life, "max": life}}
    sprite = renderers[0]["type"] != "Mesh"
    if sprite:
        s = PLACEHOLDER_SPRITE_CM
        mods["spriteSize"] = {"min": xyz([s, s, 0.0]), "max": xyz([s, s, 0.0])}
        if any(r.get("alignment") == "VelocityAligned" for r in renderers):
            h = PLACEHOLDER_SPEED_XY_CM
            mods["velocity"] = {"min": xyz([-h, -h, PLACEHOLDER_SPEED_Z_CM[0]]), "max": xyz([h, h, PLACEHOLDER_SPEED_Z_CM[1]])}
            mods["velocityType"] = "Linear"
    else:
        mods["meshScale"] = {"min": xyz([1.0, 1.0, 1.0]), "max": xyz([1.0, 1.0, 1.0])}
    found = uncooked_inputs(system, handle, version)
    read = []
    life_low = life_high = life
    got = stored_range(found, "Lifetime")
    if got and 0.0 < got[0][0] <= got[1][0] <= 600.0:
        life_low, life_high = got[0][0], got[1][0]
        life = (life_low + life_high) / 2.0
        mods["lifetime"] = {"min": life_low, "max": life_high}
        read.append("lifetime %g to %g s" % (round(life_low, 3), round(life_high, 3)))
    size_known = False
    if sprite:
        got = stored_range(found, "Uniform Sprite Size")
        if got:
            got = ([got[0][0]] * 2, [got[1][0]] * 2)
        else:
            got = stored_range(found, "Sprite Size")
        if got and len(got[0]) >= 2 and max(got[1][:2]) > 0.0:
            mods["spriteSize"] = {"min": xyz([got[0][0], got[0][1], 0.0]), "max": xyz([got[1][0], got[1][1], 0.0])}
            size_known = True
            read.append("sprite size %g to %g cm" % (round(got[0][0], 2), round(got[1][0], 2)))
    colour_known = False
    got = stored_range(found, "Color")
    if not got:
        low, high = found.get(("InitializeParticle", "Color Minimum")), found.get(("InitializeParticle", "Color Maximum"))
        got = (low, high) if low and high else None
    else:
        low, high = found.get(("InitializeParticle", "Color Minimum")), found.get(("InitializeParticle", "Color Maximum"))
        if low and high:
            got = (low, high)
    if got:
        mods["color"] = {"min": dict(zip("RGBA", got[0])), "max": dict(zip("RGBA", got[1]))}
        colour_known = True
        read.append("colour %s to %s" % tuple([round(v, 2) for v in c] for c in got))
    scale_known = False
    if any(r["type"] == "Mesh" for r in renderers):
        got = stored_range(found, "Mesh Uniform Scale") or stored_range(found, "Uniform Mesh Scale")
        if got:
            got = ([got[0][0]] * 3, [got[1][0]] * 3)
        else:
            got = stored_range(found, "Mesh Scale")
        if got and len(got[0]) == 3 and max(got[1]) > 0.0:
            mods["meshScale"] = {"min": xyz(got[0]), "max": xyz(got[1])}
            scale_known = True
            read.append("mesh scale %s to %s" % tuple([round(v, 2) for v in c] for c in got))
    rate = count / life
    stored_rate = found.get(("SpawnRate", "SpawnRate"))
    if stored_rate and stored_rate[0] > 0.0:
        rate = stored_rate[0]
        count = min(max(int(rate * life_high) + 1, 1), PLACEHOLDER_MAX_COUNT)
        read.append("spawn rate %g per second" % round(rate, 2))
    if read:
        note("INFERRED", name + ": read from the uncooked asset: " + ", ".join(read))
    curve_mods, curve_note = placeholder_curves(system, name, sprite)
    mods.update(curve_mods)
    if curve_note:
        note("INFERRED", name + ": GPU emitter placeholder uses the curves its cook still stores: " + curve_note)
    fixed = bool(version.get("bFixedBounds")) or "Fixed" in str(version.get("CalculateBoundsMode"))
    box = _box(version.get("FixedBounds")) if fixed else None
    if box is not None:
        mods["position"] = {"min": xyz(box[0]), "max": xyz(box[1])}
    # the fixed bounds are what Unreal culls by, often far bigger than where particles start: a stored spawn radius is closer
    radius = found.get(("ShapeLocation", "Sphere Radius")) or found.get(("SphereLocation", "Sphere Radius"))
    if radius and radius[0] > 0.0:
        r = radius[0]
        mods["position"] = {"min": xyz([-r, -r, -r]), "max": xyz([r, r, r])}
        box = ([-r, -r, -r], [r, r, r])
        fixed_note = "spread over its stored spawn radius "
    else:
        fixed_note = "spread over its fixed bounds "
    kept = ["renderers: " + ", ".join(r["type"] for r in renderers),
            ("particle count " + str(count) + (" from the stored allocation" if stored > 0 else " (not stored, default)")),
            (fixed_note + str([round(x) for x in box[0]]) + " to " + str([round(x) for x in box[1]]) + " cm") if box is not None else "no usable bounds, spawns at its origin",
            "local space" if bool(version.get("bLocalSpace", False)) else "world space"]
    note("INFERRED", name + ": GPU emitter placeholder, its simulation lives only in the GPU shader so its real spawn and motion could not be read. Built from what the asset stores (" + "; ".join(kept) +
         "). " + ("Anything not listed as read from the asset is guessed: " if read else "Guessed: ") + "lifetime " + str(round(life, 2)) + " s, " + (("sprite size from the asset" if size_known else "sprite size " + str(int(PLACEHOLDER_SPRITE_CM)) + " cm") if sprite else "mesh scale 1") + (", upward spread velocity so the velocity-aligned sprite has a direction" if "velocity" in mods else "") + ", spawn rate " + str(round(rate, 1)) + " per second" + (" (allocation mode " + mode + ")" if mode else "") + ". " + ("The stand-in is switched on in the prefab, so check it against Unreal" if (size_known or colour_known or scale_known) else "Nothing about its look could be read, so the stand-in starts switched off"))
    return {
        "name": name,
        "local": bool(version.get("bLocalSpace", False)),
        "maxAlive": count,
        "placeholder": True,
        # nothing of its own could be read (no colour, size or mesh scale): a pure guess starts switched off
        "startOff": not (size_known or colour_known or scale_known),
        "loop": {"duration": {"min": life, "max": life}, "delay": None, "delayEnabled": False, "delayFirstOnly": False,
                 "behavior": "Infinite"},
        "spawn": [{"type": "Rate", "time": 0.0, "amount": None, "rate": {"min": rate, "max": rate}}],
        "modules": mods,
        "renderers": renderers,
        "unhandledModules": [],
    }


def run_system(source, path, out, name, scripts=None, seconds=6.0):
    """A Niagara system as a prefab spec: stateless emitters from their module settings, the rest from a replay."""
    import NiagaraPorter
    UNREAD.clear()
    DIAG_LINES.clear()
    pkg = package_of(path)
    sysname = pkg.rpartition("/")[2]
    PATHS.setdefault(sysname, path if "." in path.rpartition("/")[2] else path + "." + sysname)
    loader = Loader(source=source, home=pkg.rpartition("/")[0])
    try:
        system, summaries, skipped, emitters = play_system(loader, source, path, sysname, seconds)
    except RuntimeError as ex:
        sys.exit(str(ex))
    finish_system(source, path, out, name, scripts, seconds, loader, sysname, system, summaries, skipped, emitters)


def play_system(loader, source, path, sysname, seconds=6.0):
    """Every emitter of a system as an emitter spec. Raises RuntimeError when the app cannot give the system."""
    import NiagaraPorter
    stateless = {}
    try:
        sysspec = system_spec(loader, sysname)
        for e in (sysspec or {}).get("emitters", []):
            stateless[e["name"]] = e
    except Exception as ex:
        note("MISSING", "stateless emitter settings could not be read (" + type(ex).__name__ + ": " + str(ex) + "), every emitter is built from the replay")
    dump = NiagaraPorter.fetch_dump(source.bridge, path)
    system, summaries, skipped = NiagaraPorter.replay(NiagaraPorter.to_exports(dump), sysname, path, seconds)
    for field in sorted(getattr(system, "stand_in_fields", set())):
        note("APPROX", field + ": this curl noise field is not in the export, so a generated curl noise stands in for it; the motion is similar in kind, not the same")
    emitters = []
    for em in summaries:
        if em["name"] in stateless:
            spec = stateless.pop(em["name"])
            spec["maxAlive"] = int(em["maxAlive"])
            # Dynamic Parameters of a stateless emitter come from the replay, like a scripted one's (colour stays with its modules)
            for rs in spec["renderers"]:
                if rs["type"] in ("Mesh", "Sprite", "Decal"):
                    built = stateless_dp_streams(em["name"], spec, rs)
                    if built:
                        rs["streams"] = {"color": None, "dp": built[0]}
                        if built[1]:
                            note("UNSUPPORTED", em["name"] + ": a Dynamic Material Parameter of this stateless emitter is bound to a system value, held at 0")
                        else:
                            report[:] = [r for r in report if not r.startswith("UNSUPPORTED: " + em["name"] + ": dynamic material parameters with curves/bindings")]
                        note("INFERRED", em["name"] + ": Dynamic Material Parameters of this stateless emitter are sampled from its module's curves over the particle's life (" + ", ".join(str(d["attr"]) for d in built[0]) + ")")
                        continue
                    rs["streams"] = stream_spec(em["name"], em, rs)
                    rs["streams"]["color"] = None
            replayed = replay_position(em)
            if replayed is not None:
                spec["replayPosition"] = replayed
            emitters.append(spec)
            continue
        spec = scripted_emitter_spec(loader, system, em, seconds)
        if spec is not None:
            emitters.append(spec)
    emitters += list(stateless.values())
    placed = set()
    for handle, version in getattr(system, "placeholders", []):
        try:
            spec = gpu_placeholder_spec(loader, system, handle, version)
        except Exception as ex:
            note("MISSING", handle["Name"] + ": the GPU placeholder could not be built (" + type(ex).__name__ + ": " + str(ex) + ")")
            continue
        if spec is not None:
            emitters.append(spec)
            placed.add(handle["Name"])
    for s in skipped:
        if s["emitter"] in placed:
            continue
        note("UNSUPPORTED", s["emitter"] + ": not converted (" + str(s["why"]) + ")")
    for gname, (missing, unread) in getattr(system, "graph_emitters", {}).items():
        note("APPROX", gname + ": a GPU emitter played from its module settings, not Unreal's compute shader" +
             (("; modules not played: " + ", ".join(missing)) if missing else "") +
             (("; wired inputs not understood, default used: " + ", ".join(unread)) if unread else ""))
    for gname, zeros in getattr(system, "gpu", []):
        note("INFERRED", gname + ": a GPU emitter, built from its CPU scripts (Unreal runs it on the GPU)" +
             ((", these GPU-only calls answered zero: " + ", ".join(zeros[:6])) if zeros else ""))
    report[:] = [r for r in report if "enabled non-stateless emitter" not in r]
    return system, summaries, skipped, emitters


def finish_system(source, path, out, name, scripts, seconds, loader, sysname, system, summaries, skipped, emitters):
    bp_name = name or sysname
    node = {"name": "Particles", "parent": 0, "kind": "particles", "loc": [0, 0, 0], "rot": [0, 0, 0], "scale": [1, 1, 1],
            "system": {"name": sysname, "emitters": emitters}, "inferred": False, "playOnAwake": True}
    root = {"name": bp_name, "parent": -1, "kind": "empty", "loc": [0, 0, 0], "rot": [0, 0, 0], "scale": [1, 1, 1]}
    spec = {"blueprint": bp_name, "nodes": [root, node], "report": sorted(set(report))}
    try:
        diagnose(path, loader, system, summaries, skipped, emitters, seconds)
    except Exception as ex:
        print("DIAG diagnostics stopped early (" + type(ex).__name__ + ": " + str(ex) + "); the conversion itself is not affected")
    finish(spec, out, bp_name, scripts, SHIP)
    write_report(path, out, bp_name, system, loader, summaries, skipped, emitters, seconds, spec["report"])


def write_report(path, out, bp_name, system, loader, summaries, skipped, emitters, seconds, notes):
    """The per-particle report next to the prefab: what is wrong, what did not convert, and Unreal against Unity. Never stops the conversion."""
    try:
        import ParticleReport
        try:
            losses = loss_report(system, summaries, emitters)
        except Exception:
            losses = []
        facts = {
            "game functions that could not run and answered zero": sorted(getattr(system, "unanswered", []) or []),
            "bones or sockets the scripts read that are missing": list(system.unresolved() or []) if hasattr(system, "unresolved") else [],
            "files that could not be read": sorted(k for k, v in loader.cache.items() if v is None),
            "settings of the asset the converter never looked at": [l for l in UNREAD],
            "scripts sample a mesh the effect is placed on": "none is available, those particles start at the origin" if getattr(system, "meshless", False) else "",
        }
        rep = ParticleReport.build(path, seconds, summaries, emitters, skipped, notes, losses, facts, lambda sp: colour_peak(sp)[0])
        target = ParticleReport.write(os.path.join(out, bp_name), bp_name, rep, DIAG_LINES)
        print("REPORT: %s: %s (%s). Report saved to %s" % (bp_name, rep["verdict"], ", ".join("%d %s" % (n, v) for v, n in rep["counts"].items() if n) or "no emitters", target))
    except Exception as ex:
        print("REPORT: the particle report could not be written (" + type(ex).__name__ + ": " + str(ex) + "); the conversion itself is not affected")
