import json, os, re

TOLERANCE = 0.10        # a value within 10% of Unreal's counts as matching
CLOSE_ABS = 0.02        # and so does a difference this small in absolute terms

VERDICT_ORDER = ["NOT CONVERTED", "INACCURATE", "APPROXIMATE", "MATCHES"]

HOW_TO_READ = [
    "MATCHES        the plan given to Unity equals every value measured in Unreal and nothing was approximated (the built prefab is not read back)",
    "APPROXIMATE    converted, but part of it was fitted, inferred or averaged instead of copied",
    "INACCURATE     a measured value in Unity differs from what Unreal produced, or a setting was dropped",
    "NOT CONVERTED  the emitter is missing from the Unity prefab",
]


def num(v):
    return float(v) if isinstance(v, (int, float)) and not isinstance(v, bool) else None


def span(d):
    """(min, max) of a {min,max} setting, or None when it is bound to a value, a curve or a table."""
    if not isinstance(d, dict):
        return None
    lo, hi = num(d.get("min")), num(d.get("max"))
    if lo is None or hi is None:
        return None
    return (min(lo, hi), max(lo, hi))


def close(a, b):
    return abs(a - b) <= CLOSE_ABS or abs(a - b) <= TOLERANCE * max(abs(a), abs(b))


def fmt(v):
    if v is None:
        return "-"
    if isinstance(v, tuple):
        return fmt(v[0]) if abs(v[0] - v[1]) < 1e-9 else fmt(v[0]) + " to " + fmt(v[1])
    if isinstance(v, float):
        return ("%.4g" % v)
    return str(v)


def row(what, unreal, unity, status, why=""):
    return {"what": what, "unreal": fmt(unreal), "unity": fmt(unity), "status": status, "why": why}


def compare_range(what, unreal, unity, unit=""):
    if unreal is None or unity is None:
        return row(what, unreal, unity, "unchecked", "one side is not a plain range (bound, curve or not stored)")
    ok = close(unreal[0], unity[0]) and close(unreal[1], unity[1])
    return row(what, (unreal[0], unreal[1]), (unity[0], unity[1]), "ok" if ok else "differs", "" if ok else "Unity's range does not cover the same values" + (" (" + unit + ")" if unit else ""))


def unity_spawn(spec):
    rate, burst = 0.0, 0.0
    for s in spec.get("spawn") or []:
        r = span(s.get("rate"))
        a = span(s.get("amount"))
        if r:
            rate += (r[0] + r[1]) / 2
        if s.get("aligned"):
            continue
        if a and str(s.get("type")) == "Burst":
            burst += (a[0] + a[1]) / 2
        elif a and not r:
            burst += (a[0] + a[1]) / 2
    return rate, burst


def unity_size(spec):
    m = spec.get("modules") or {}
    for key in ("spriteSize", "meshScale"):
        d = m.get(key)
        if isinstance(d, dict) and isinstance(d.get("min"), dict) and isinstance(d.get("max"), dict):
            lo, hi = d["min"].get("X"), d["max"].get("X")
            if num(lo) is not None and num(hi) is not None:
                return (min(lo, hi), max(lo, hi))
    return None


def compare_emitter(summary, spec, peak_of):
    """Rows comparing what Unreal's replay produced with what the Unity emitter spec says."""
    rows = []
    if spec is None:
        return rows
    m = spec.get("modules") or {}

    life_u = (num(summary.get("lifetimeMin")), num(summary.get("lifetimeMax")))
    life_unity = span(m.get("lifetime"))
    if summary.get("persistent"):
        rows.append(row("particle lifetime (s)", "never dies", life_unity, "approx", "Unreal particles never die, Unity gets a finite lifetime"))
    elif None not in life_u:
        rows.append(compare_range("particle lifetime (s)", life_u, life_unity))

    rate_u = num(summary.get("rate")) or 0.0
    burst_u = sum(float(b.get("count", 0)) for b in (summary.get("bursts") or []))
    rate_y, burst_y = unity_spawn(spec)
    if rate_u or rate_y:
        ok = close(rate_u, rate_y)
        rows.append(row("spawn rate (per s)", rate_u, rate_y, "ok" if ok else "differs", "" if ok else "Unity spawns at a different rate"))
    if burst_u or burst_y:
        ok = close(burst_u, burst_y)
        rows.append(row("burst particles per loop", burst_u, burst_y, "ok" if ok else "differs", "" if ok else "Unity bursts a different number"))

    alive_u = num(summary.get("maxAlive"))
    alive_y = num(spec.get("maxAlive"))
    if alive_u and alive_y:
        ok = close(alive_u, alive_y)
        rows.append(row("most particles alive", alive_u, alive_y, "ok" if ok else "differs", "" if ok else "Unity's particle cap differs from the peak Unreal reached"))

    start = summary.get("startSize") or {}
    rng = summary.get("startSizeRange") or {}
    if start:
        lo = (rng.get("min") or start).get("x")
        hi = (rng.get("max") or start).get("x")
        if num(lo) is not None and num(hi) is not None:
            size_row = compare_range("start size, width (%s)" % summary.get("sizeUnit", ""), (min(lo, hi), max(lo, hi)), unity_size(spec))
            if summary.get("sizeMeanFit") and size_row["status"] == "differs":
                size_row["status"], size_row["why"] = "approx", "the range is narrowed so the average size matches Unreal"
            rows.append(size_row)

    period = num(summary.get("loopPeriod")) or 0.0
    dur = span((spec.get("loop") or {}).get("duration"))
    if period and dur:
        ok = close(period, dur[0])
        rows.append(row("loop length (s)", period, dur, "ok" if ok else "differs", "" if ok else "Unity loops at a different interval"))

    local_u = bool(summary.get("local"))
    local_y = bool(spec.get("local"))
    rows.append(row("simulation space", "local" if local_u else "world", "local" if local_y else "world", "ok" if local_u == local_y else "differs", "" if local_u == local_y else "particles follow the emitter in one engine and stay in the world in the other"))

    colour = summary.get("colorCurve") or []
    if colour:
        peak_u = max(max(p.get("r", 0), p.get("g", 0), p.get("b", 0)) for p in colour)
        # the Unreal curve is the particle's "Color": a renderer bound to another attribute (a light, a flare) is not its match
        same = [r_ for r_ in spec.get("renderers") or [] if r_.get("colorAttr") in (None, "Color")]
        peak_y = peak_of(dict(spec, renderers=same))
        ok = close(peak_u, peak_y) if peak_y else False
        rows.append(row("brightest colour channel", peak_u, peak_y, "ok" if ok else "differs", "" if ok else "Unity colour peak is capped or averaged"))

    rows.extend(motion_rows(summary, spec))

    unreal_r = len([r_ for r_ in (summary.get("renderers") or []) if r_.get("enabled", True)])
    unity_r = len(spec.get("renderers") or [])
    if unreal_r:
        ok = unreal_r == unity_r
        rows.append(row("renderers drawn", unreal_r, unity_r, "ok" if ok else "differs", "" if ok else "a renderer was hidden, unsupported or left out"))
    return rows


def vec3(v):
    """(x, y, z) from a list [x, y, z] or a dict with X, Y, Z (either case)."""
    if isinstance(v, (list, tuple)) and len(v) >= 3:
        t = [num(c) for c in v[:3]]
    elif isinstance(v, dict):
        t = [num(v.get(k, v.get(k.lower()))) for k in "XYZ"]
    else:
        return None
    return None if None in t else tuple(t)


def speed_span(rng):
    """(slowest, fastest) speed in a {min, max} box of starting velocities, from the box's corners."""
    if not isinstance(rng, dict):
        return None
    lo, hi = vec3(rng.get("min")), vec3(rng.get("max"))
    if lo is None or hi is None:
        return None
    speeds = []
    for x in (lo[0], hi[0]):
        for y in (lo[1], hi[1]):
            for z in (lo[2], hi[2]):
                speeds.append((x * x + y * y + z * z) ** 0.5)
    inside = all(min(a, b) <= 0 <= max(a, b) for a, b in zip(lo, hi))
    return (0.0 if inside else min(speeds), max(speeds))


def mid_velocity(rng):
    lo, hi = vec3((rng or {}).get("min")), vec3((rng or {}).get("max"))
    if lo is None or hi is None:
        return (0.0, 0.0, 0.0)
    return tuple((a + b) / 2 for a, b in zip(lo, hi))


def travel(fit, start, default_life):
    """How far the average particle moves over its life (cm): velocity at each point of the age grid is the speed
    factor times the starting velocity plus the velocity added to every particle."""
    if not isinstance(fit, dict):
        return None
    speed, added = fit.get("speed"), fit.get("added")
    n = len(speed or added or [])
    if n < 2:
        return None
    life = num(fit.get("life")) or default_life or 0.0
    if life <= 0:
        return None
    total = [0.0, 0.0, 0.0]
    for k in range(n - 1):
        v = []
        for a in (k, k + 1):
            f = speed[a] if speed else 1.0
            ad = (vec3(added[a]) if added else None) or (0.0, 0.0, 0.0)
            v.append([f * start[i] + ad[i] for i in range(3)])
        for i in range(3):
            total[i] += (v[0][i] + v[1][i]) / 2 * life / (n - 1)
    return (total[0] ** 2 + total[1] ** 2 + total[2] ** 2) ** 0.5


def motion_rows(summary, spec):
    """Rows for how the particles start moving, how far they travel and how much they turn."""
    rows = []
    m = spec.get("modules") or {}
    init = summary.get("initial") or {}
    motion = summary.get("motion") or {}

    ur = speed_span(init.get("Velocity"))
    yr = speed_span(m.get("velocity"))
    if ur and (ur[1] > 1.0 or (yr and yr[1] > 1.0)):
        if yr is None:
            rows.append(row("starting speed (cm/s)", ur, None, "differs", "Unreal gives particles a starting velocity, Unity has none"))
        else:
            rows.append(compare_range("starting speed (cm/s)", ur, yr))

    life = num(summary.get("lifetimeMax")) or 0.0
    has_move = bool(motion.get("speed") or motion.get("added"))
    if has_move:
        start = mid_velocity(init.get("Velocity"))
        d_u = travel({"speed": motion.get("speed"), "added": motion.get("added"), "life": motion.get("life")}, start, life)
        d_y = travel(m.get("velocityFit"), mid_velocity(m.get("velocity")), life)
        if d_u is not None and d_y is None:
            rows.append(row("distance travelled over life (cm)", d_u, None, "differs", "Unreal measured motion over the particle's life (drag, gravity or forces), Unity got none of it"))
        elif d_u is not None:
            ok = close(d_u, d_y)
            rows.append(row("distance travelled over life (cm)", d_u, d_y, "ok" if ok else "differs", "" if ok else "Unity's fitted motion carries the particle a different distance"))
    if motion.get("spread") and has_move:
        fitted = bool((m.get("velocityFit") or {}).get("spread"))
        rows.append(row("per-particle motion spread", "measured", "fitted" if fitted else None, "approx" if fitted else "differs",
                        "Unity applies one fitted spread to all particles, not each particle's own path" if fitted else "Unreal particles spread apart as they move, Unity's do not"))

    is_mesh = any(str(r_.get("kind")) == "Mesh" for r_ in (summary.get("renderers") or []))
    ru = init.get("SpriteRotation")
    if ru and not is_mesh:
        lo, hi = num((ru.get("min") or [None])[0]), num((ru.get("max") or [None])[0])
        if lo is not None and hi is not None and (abs(lo) > 0.5 or abs(hi) > 0.5):
            yu = span(m.get("rotation"))
            if yu is None and "rotation" not in m:
                rows.append(row("starting rotation (deg)", (min(lo, hi), max(lo, hi)), None, "differs", "Unreal turns particles when they are born, Unity starts them unrotated"))
            else:
                rows.append(compare_range("starting rotation (deg)", (min(lo, hi), max(lo, hi)), yu))
    turn_u = motion.get("rotation")
    if turn_u:
        end_u = turn_u[-1]
        d = (m.get("rotationFit") or {}).get("delta") or []
        if not d:
            rows.append(row("turn over life (deg)", end_u, None, "differs", "Unreal spins or turns the particles over their life, Unity does not"))
        else:
            ok = close(end_u, d[-1])
            rows.append(row("turn over life (deg)", end_u, d[-1], "ok" if ok else "differs", "" if ok else "Unity turns the particle by a different angle"))
    spin = motion.get("meshSpin")
    if spin:
        carried = bool(m.get("meshSpin"))
        why = ""
        if not carried:
            why = "Unreal mesh particles spin, Unity's do not"
        elif spin.get("offAxis"):
            why = "tumbles on several axes; Unity uses each axis's average turn rate, so it is close but not identical"
        rows.append(row("mesh spin", "spins", "spins" if carried else None, ("approx" if why else "ok") if carried else "differs", why))
    return rows


def sort_notes(notes, names):
    """Report notes grouped by the emitter whose name starts them; the rest are system-wide."""
    per = {n: [] for n in names}
    general = []
    for line in notes:
        kind, _, text = line.partition(": ")
        owner = next((n for n in sorted(names, key=len, reverse=True) if text.startswith(n + ":")), None)
        (per[owner] if owner else general).append((kind, text[len(owner) + 2:] if owner else text))
    return per, general


def judge(kind_texts, compare_rows, converted):
    if not converted:
        return "NOT CONVERTED"
    kinds = {k for k, _ in kind_texts}
    if any(r["status"] == "differs" for r in compare_rows) or kinds & {"UNSUPPORTED", "MISSING"}:
        return "INACCURATE"
    if kinds & {"APPROX", "INFERRED", "DEFAULT"} or any(r["status"] == "approx" for r in compare_rows):
        return "APPROXIMATE"
    return "MATCHES"


def build(path, seconds, summaries, specs, skipped, notes, loss_lines, system_facts, peak_of):
    by_spec = {s["name"]: s for s in specs}
    names = [s["name"] for s in summaries] + [k["emitter"] for k in skipped] + [s["name"] for s in specs]
    names = sorted(set(names))
    per, general = sort_notes(notes, names)
    losses = {}
    for name, tier, text in loss_lines or []:
        losses.setdefault(name, []).append(text)
    summary_by = {s["name"]: s for s in summaries}
    skipped_by = {k["emitter"]: k["why"] for k in skipped}
    emitters = []
    for name in names:
        spec = by_spec.get(name)
        rows = compare_emitter(summary_by.get(name) or {}, spec, peak_of) if name in summary_by else []
        issues = [{"kind": k, "text": t} for k, t in per.get(name, [])]
        for t in losses.get(name, []):
            if not t.startswith("path: "):
                issues.append({"kind": "LOSS", "text": t})
        if name in skipped_by and spec is None:
            issues.append({"kind": "UNSUPPORTED", "text": "not converted: " + str(skipped_by[name])})
        if spec and spec.get("unhandledModules"):
            issues.append({"kind": "UNSUPPORTED", "text": "Niagara modules with no Unity equivalent: " + ", ".join(spec["unhandledModules"])})
        path_line = next((t[6:] for t in losses.get(name, []) if t.startswith("path: ")), "")
        verdict = judge([(i["kind"], i["text"]) for i in issues if i["kind"] != "LOSS"] + ([("APPROX", "")] if any(i["kind"] == "LOSS" for i in issues) else []), rows, spec is not None)
        emitters.append({"name": name, "verdict": verdict, "path": path_line, "compare": rows, "issues": issues})
    overall = min((e["verdict"] for e in emitters), key=VERDICT_ORDER.index) if emitters else "NOT CONVERTED"
    counts = {v: sum(1 for e in emitters if e["verdict"] == v) for v in VERDICT_ORDER}
    return {"asset": path, "secondsPlayed": seconds, "verdict": overall, "counts": counts, "emitters": emitters,
            "general": [{"kind": k, "text": t} for k, t in general], "system": system_facts}


def to_text(rep):
    out = ["PARTICLE CONVERSION REPORT", "=" * 26, "asset: " + rep["asset"],
           "Unreal played for %s s in the converter, then compared with the plan the converter wrote for Unity (not the built prefab)" % rep["secondsPlayed"],
           "overall: " + rep["verdict"] + "   (" + ", ".join("%d %s" % (n, v) for v, n in rep["counts"].items() if n) + ")", "", "How to read the verdicts:"]
    out += ["  " + h for h in HOW_TO_READ]
    for e in rep["emitters"]:
        out += ["", "-" * 70, "%s: %s" % (e["name"], e["verdict"])]
        if e["path"]:
            out.append("  built from: " + e["path"])
        if e["compare"]:
            out.append("  Unreal vs Unity:")
            w = max(len(r["what"]) for r in e["compare"])
            for r in e["compare"]:
                mark = {"ok": "ok     ", "differs": "DIFFERS", "approx": "approx ", "unchecked": "?      "}[r["status"]]
                out.append("    %s  %s  Unreal %-18s Unity %-18s %s" % (mark, r["what"].ljust(w), r["unreal"], r["unity"], r["why"]))
        if e["issues"]:
            out.append("  what is wrong or approximate:")
            for i in e["issues"]:
                out.append("    [%s] %s" % (i["kind"], i["text"]))
        elif e["verdict"] == "MATCHES":
            out.append("  nothing found")
    sysf = rep["system"]
    if sysf:
        out += ["", "-" * 70, "system-wide:"]
        for k, v in sysf.items():
            if v:
                out.append("  %s: %s" % (k, ", ".join(v) if isinstance(v, list) else v))
    for i in rep["general"]:
        out.append("  [%s] %s" % (i["kind"], i["text"]))
    return "\n".join(out) + "\n"


def write(folder, bp_name, rep, diag_lines):
    os.makedirs(folder, exist_ok=True)
    base = os.path.join(folder, bp_name)
    with open(base + ".particlereport.txt", "w", encoding="utf-8") as fh:
        fh.write(to_text(rep))
    with open(base + ".particlereport.json", "w", encoding="utf-8") as fh:
        json.dump(rep, fh, indent=1)
    with open(base + ".particlediag.txt", "w", encoding="utf-8") as fh:
        fh.write("\n".join(diag_lines) + "\n")
    return base + ".particlereport.txt"
