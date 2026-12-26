import argparse
import json
import math
import os
import re
import shutil
import sys
import urllib.error
import urllib.parse
import urllib.request

import numpy as np

from niagara_core import niagara

APP_NAME = "NiagaraPorter"
DEFAULT_BRIDGE = "http://localhost:24320"
DT = 1.0 / 60.0
CURVE_POINTS = 8            # a Unity gradient holds at most 8 colour keys
BURST_WINDOW = 0.1          # births in the first 0.1 s count as a burst at time 0
INITIAL_ATTRIBUTES = ("Position", "Velocity", "SpriteRotation", "MeshOrientation")
STREAM_POINTS = 16
STREAM_MIN_PARTICLES = 8    # complete particles wanted behind a colour or Dynamic Parameter curve
STREAM_MAX_SECONDS = 30.0   # the longest replay made only to read those curves
PERSIST_WINDOW_SECONDS = 40.0
PERSIST_LOOP_MIN_SECONDS = 8.0
PERSIST_RATE_MIN = 20.0
PERSIST_RATE_MAX = 60.0
PERSIST_MOVE = 1e-3
PERSIST_PERIOD_TOLERANCE = 0.01
PERSIST_FLAT_POINTS = 16
MOTION_FIT = True           # also follow each particle's velocity, rotation and ribbon width over its age, for the Particle System fit
BINDINGS = (("ColorBinding", "Color"), ("DynamicMaterialBinding", "DynamicMaterialParameter"),
            ("DynamicMaterial1Binding", "DynamicMaterialParameter1"), ("DynamicMaterial2Binding", "DynamicMaterialParameter2"),
            ("DynamicMaterial3Binding", "DynamicMaterialParameter3"))


def renderer_bindings(props):
    """The particle attributes a renderer reads: (colour attribute, [dynamic parameter 0..3 attributes])."""
    names = []
    for key, default in BINDINGS:
        b = props.get(key)
        names.append((b.get("RootName") if isinstance(b, dict) else None) or default)
    return names[0], names[1:]


def binding_name(props, key, default):
    b = props.get(key)
    return (b.get("RootName") if isinstance(b, dict) else None) or default


def tracked_names(system, emitter):
    found = []

    def add(n):
        if n not in found:
            found.append(n)

    for rtype, props in renderer_exports(system, emitter):
        if "Light" in rtype:
            add(renderer_bindings(props)[0])
            add(binding_name(props, "RadiusBinding", "LightRadius"))
            continue
        if "Mesh" not in rtype and "Sprite" not in rtype and "Decal" not in rtype and not (MOTION_FIT and "Ribbon" in rtype):
            continue
        color, dps = renderer_bindings(props)
        for n in [color] + dps:
            add(n)
        if MOTION_FIT:
            if "Mesh" in rtype:
                add(binding_name(props, "MeshOrientationBinding", "MeshOrientation"))
            add(binding_name(props, "VelocityBinding", "Velocity"))
            if "Sprite" in rtype:
                add(binding_name(props, "SpriteRotationBinding", "SpriteRotation"))
            if "Ribbon" in rtype:
                add(binding_name(props, "RibbonWidthBinding", "RibbonWidth"))
    return found


# ---------------------------------------------------------------- getting the asset

def http_get(bridge, route, path):
    url = "%s/%s?%s" % (bridge.rstrip("/"), route, urllib.parse.urlencode({"path": path}))
    try:
        with urllib.request.urlopen(url, timeout=300) as r:
            return r.read()
    except urllib.error.HTTPError as e:
        why = ""
        try:
            why = str(json.loads(e.read().decode("utf-8")).get("error") or "")
        except Exception:
            pass
        raise RuntimeError("HTTP Error %s%s" % (e.code, (": " + why) if why else ""))
    except urllib.error.URLError as e:
        raise RuntimeError("urlopen error: %s" % (e.reason,))


def fetch_dump(bridge, path):
    """The package's exports as the helper's asset route writes them (FModel's Save Properties)."""
    info = json.loads(http_get(bridge, "asset", path).decode("utf-8"))
    file = info["file"]
    raw = open(file, "rb").read() if os.path.exists(file) else http_get(bridge, "file", file)
    return json.loads(raw.decode("utf-8-sig"))


def to_exports(dump):
    """The dump's exports in the form the playback code reads: name, type, outer, props."""
    package = None
    for e in dump:
        outer = e.get("Outer")
        if outer and outer.get("ObjectPath"):
            package = outer["ObjectPath"].rpartition(".")[0]
            break
    out = []
    for e in dump:
        outer = (e.get("Outer") or {}).get("ObjectPath")
        out.append({"name": e["Name"], "type": e["Type"],
                    "outer": package if e["Type"] == "NiagaraSystem" else outer,
                    "props": e.get("Properties") or {}})
    add_graph(dump, out)
    return out


def add_graph(dump, out):
    """An uncooked asset's graph nodes: give each its path and pins, with every link naming the node and pin it goes to."""
    paths, names = [], {}
    for e in dump:
        owner = str((e.get("Outer") or {}).get("ObjectName", ""))
        inside = owner.split(":", 1)[1].rstrip("'") if ":" in owner else ""
        paths.append((inside + "." if inside else "") + e["Name"])
    for e, path in zip(dump, paths):
        for pin in e.get("Pins") or []:
            if pin:
                names[pin.get("PinId")] = (path, str(pin.get("PinName")))
    for e, path, entry in zip(dump, paths, out):
        if not e.get("Pins"):
            continue
        entry["path"] = path
        entry["pins"] = [{
            "name": str(pin.get("PinName")),
            # the enum comes as its name or its number (0 is input)
            "dir": "Input" if str(pin.get("Direction")).endswith("Input") or pin.get("Direction") == 0 else "Output",
            "value": pin.get("DefaultValue") or "",
            "links": [{"node": names[l["PinId"]][0], "pin": names[l["PinId"]][1]}
                      for l in pin.get("LinkedTo") or [] if l and l.get("PinId") in names],
        } for pin in e["Pins"] if pin]


# ---------------------------------------------------------------- playing it

class Recorder:
    """What one emitter did over a play: when particles were born, what they were born with, and how
    colour and size run over a particle's age."""

    def __init__(self, track=()):
        self.track = list(track)
        self.held = {}
        self.tracked = {}       # attribute: {particle: [(normalised age, components)]}
        self.position_attr = "Position"     # what the renderer draws the particle at (its PositionBinding)
        self.paths = {}         # particle id: [(normalised age, drawn position, age in seconds, Position)]
        self.ribbon = {}        # ribbon particle: its birth time and every sample it had, for the tendril meshes
        self.births = []        # (time, count)
        self.total = 0
        self.max_alive = 0
        self.lifetimes = []
        self.persistent = False
        self.ages = []          # per tick: normalised age of every live particle
        self.colors = []        # and its colour (4, n)
        self.sizes = []         # and its size (3, n): sprite size (x, y, 1) or mesh scale
        self.first_seen = {}    # particle id: when it was first seen alive
        self.psize = {}         # particle id: [(normalised age, size (3,))], when the emitter gives its particles ids
        self.sprite = False
        self.mesh_only = False  # drawn only by mesh renderers: its size is Scale even when a SpriteSize attribute exists
        self.initial = {}       # per attribute: what each particle was born with, (components, born) per birth tick
        self.layout = None      # the emitter's data layout
        self.snapshots = {}     # second: what was alive then, for the diagnostics
        self.window = None      # seconds of the replay that count as spawning time; what comes after is only the tail
        self.last_size = None   # mean size of the live particles at the latest tick, for emitters whose particles have no Age or Lifetime

    def tick(self, e, t0):
        count = int(e.data.count)
        if self.layout is None:
            self.layout = e.layout
        self.max_alive = max(self.max_alive, count)
        born = int(getattr(e, "born", 0))
        rows = {}
        for name in ("Age", "Lifetime", "Color", "SpriteSize", "Scale") + INITIAL_ATTRIBUTES:
            a = e.attribute(name)
            rows[name] = None if a is None else np.array(a[:, :count], np.float64)
        if born > 0:
            self.births.append((t0, born))
            self.total += born
            for name in INITIAL_ATTRIBUTES:
                if rows[name] is not None and count >= born:
                    self.initial.setdefault(name, []).append(rows[name][:, count - born:count])
            if rows["Lifetime"] is not None:
                self.lifetimes.extend(rows["Lifetime"][0, count - born:count].tolist())
        for at in DIAG_TIMES:
            if abs(t0 + DT - at) < DT / 2:
                self.snapshots[at] = snapshot(e, count, self.mesh_only, self.position_attr)
        if count:
            seen = rows["SpriteSize"]
            if seen is None or (self.mesh_only and rows["Scale"] is not None):
                seen = rows["Scale"]
            if seen is not None and seen.shape[0] >= 1:
                mean = seen[:3, :count].mean(axis=1)
                self.last_size = np.concatenate([mean, np.ones(3 - len(mean))])
        if count and rows["SpriteSize"] is not None and not self.mesh_only:
            self.sprite = True
        age, life = rows["Age"], rows["Lifetime"]
        if count and (age is None or life is None):
            for name in self.track:
                a = e.attribute(name)
                if a is not None and a.shape[0] and not stream_is_motion(name):
                    self.held[name] = np.array(a[:, :count], np.float64)
        if age is None or life is None or not count:
            return
        age, life = age[0], life[0]
        self.record_paths(e, count, age, life)
        self.tick_ribbon(e, count, t0, age, life, rows["Color"])
        if np.any((life > 0) & (age > life * 1.01 + 2 * DT)):
            self.persistent = True
        ok = life > 0
        if not ok.any():
            return
        # an age that loops or restarts never passes its lifetime, so also time each particle from when it appeared
        pid = e.attribute("ID")
        if pid is None:
            pid = e.attribute("UniqueID")
        if pid is not None and pid.shape[0] > 0 and not self.persistent:
            second = pid.shape[0] > 1
            for j in np.nonzero(ok)[0]:
                key = (int(pid[0, j]), int(pid[1, j]) if second else 0)
                if t0 - self.first_seen.setdefault(key, t0) > life[j] * 1.01 + 3 * DT:
                    self.persistent = True
        size = rows["SpriteSize"]
        if size is not None and self.mesh_only and rows["Scale"] is not None:
            size = None
        if size is not None:
            self.sprite = True
            size = np.vstack([size[:2], np.ones((1, count))])
        else:
            size = rows["Scale"]
        norm = age / np.where(ok, life, 1.0)
        if size is not None:
            ids = e.attribute("ID")
            if ids is None:
                ids = e.attribute("UniqueID")
            if ids is not None and ids.shape[0] > 0:
                second = ids.shape[0] > 1
                for j in np.nonzero(ok)[0]:
                    key = (int(ids[0, j]), int(ids[1, j]) if second else 0)
                    self.psize.setdefault(key, []).append((float(norm[j]), np.array(size[:3, j], np.float64)))
        if self.track:
            ids = e.attribute("ID")
            if ids is None:
                ids = e.attribute("UniqueID")
            for name in self.track:
                a = e.attribute(name)
                if a is None or ids is None or a.shape[0] == 0:
                    continue
                a = np.array(a[:, :count], np.float64)
                book = self.tracked.setdefault(name, {})
                second = ids.shape[0] > 1
                for j in np.nonzero(ok)[0]:
                    key = (int(ids[0, j]), int(ids[1, j]) if second else 0)
                    book.setdefault(key, []).append((float(norm[j]), a[:, j], float(age[j])))
        self.ages.append(norm[ok])
        self.colors.append(None if rows["Color"] is None else rows["Color"][:, ok])
        self.sizes.append(None if size is None else size[:, ok])


    def record_paths(self, e, count, age, life):
        drawn, base = e.attribute(self.position_attr), e.attribute("Position")
        ids = e.attribute("ID")
        if ids is None:
            ids = e.attribute("UniqueID")
        if drawn is None or base is None or ids is None or ids.shape[0] == 0 or drawn.shape[0] < 3 or base.shape[0] < 3:
            return
        second = ids.shape[0] > 1
        drawn, base = np.array(drawn[:3, :count], np.float64), np.array(base[:3, :count], np.float64)
        for j in np.nonzero(life > 0)[0]:
            key = (int(ids[0, j]), int(ids[1, j]) if second else 0)
            self.paths.setdefault(key, []).append((float(age[j] / life[j]), drawn[:, j], float(age[j]), base[:, j]))

    def tick_ribbon(self, e, count, t0, age, life, color):
        width, position = e.attribute("RibbonWidth"), e.attribute("Position")
        ids = e.attribute("UniqueID")
        if ids is None:
            ids = e.attribute("ID")
        if width is None or position is None or ids is None:
            return
        order = e.attribute("RibbonLinkOrder")
        ribbon = e.attribute("RibbonID")
        extra = [e.attribute("DynamicMaterialParameter"), e.attribute("DynamicMaterialParameter1")]
        for j in range(count):
            if life[j] <= 0:
                continue
            key = int(ids[0, j])
            p = self.ribbon.setdefault(key, {"born": float(t0 - age[j]), "life": float(life[j]),
                                             "order": float(order[0, j]) if order is not None else float(key), "samples": [],
                                             "ribbon": tuple(ribbon[:, j].tolist()) if ribbon is not None else ()})
            values = [np.array(position[:3, j], np.float64), np.array(width[:1, j], np.float64),
                      np.array(color[:4, j], np.float64) if color is not None else np.ones(4)]
            values += [np.array(a[:4, j], np.float64) if a is not None else np.ones(4) for a in extra]
            p["samples"].append((float(age[j] / life[j]), np.concatenate(values)))


RIBBON_AGES = 64


def ribbon_paths(r, seconds):
    """Every ribbon that was born inside the play: its points in link order, each sampled on the same ages.
    One row per age: x, y, z, width, colour rgba, dynamic parameter 0 and 1. None when it cannot be told apart."""
    strands, latest = [], {}        # latest: each ribbon ID's newest strand
    for p in sorted(r.ribbon.values(), key=lambda x: (x["born"], x["order"])):
        if p["born"] >= seconds - DT:
            continue
        strand = latest.get(p["ribbon"])
        if strand is None or p["born"] - strand["born"] > 0.05:
            strand = latest[p["ribbon"]] = {"born": p["born"], "life": p["life"], "points": []}
            strands.append(strand)
        strand["points"].append(p)
    if not strands or len(strands) > 32:
        return None
    grid = np.linspace(0.0, 1.0, RIBBON_AGES)
    for s in strands:
        if len(s["points"]) < 2:
            return None
        rows = []
        for p in sorted(s["points"], key=lambda x: x["order"]):
            ages = np.array([a for a, _ in p["samples"]])
            if ages.max() < 0.9:
                return None
            vals = np.array([v for _, v in p["samples"]])
            at = np.argsort(ages)
            cols = np.stack([np.interp(grid, ages[at], vals[at, c]) for c in range(vals.shape[1])], axis=1)
            rows.append([[r4(v) for v in row] for row in cols])
        s["born"], s["life"], s["points"] = r4(max(0.0, s["born"])), r4(s["life"]), rows
    return strands


def ribbon_count(r):
    """How many ribbons Unity's Trails module needs. 1 when only one is ever alive; N when N ribbon IDs take
    turns in birth order (Unity deals particles out to its ribbons in turn); 0 when they cannot be separated that way."""
    points = sorted(r.ribbon.values(), key=lambda x: (x["born"], x["order"]))
    at_once = max((len({q["ribbon"] for q in points if q["born"] <= p["born"] < q["born"] + q["life"]}) for p in points), default=1)
    if at_once <= 1:
        return 1
    ids = [p["ribbon"] for p in points]
    if len(set(ids)) == at_once and all(ids[i] == ids[i % at_once] for i in range(len(ids))):
        return at_once
    return 0


DIAG_TIMES = (0.1, 0.5, 1.0, 2.0, 4.0)


def snapshot(e, count, mesh_only=False, position="Position"):
    """Live particles at one moment: how many, the box they fill (cm) and their mean size."""
    out = {"count": count, "box": None, "size": None}
    if not count:
        return out
    pos = e.attribute(position)      # where the renderer draws them
    if pos is None:
        pos = e.attribute("Position")
    if pos is not None and pos.shape[0] >= 3:
        p = np.array(pos[:3, :count], np.float64)
        out["box"] = [float(v) for v in (p.max(axis=1) - p.min(axis=1))]
    size = None if mesh_only else e.attribute("SpriteSize")
    if size is None:
        size = e.attribute("Scale")
    if size is not None:
        out["size"] = [float(v) for v in np.array(size[:, :count], np.float64).mean(axis=1)]
    return out


def mesh_only(system, emitter):
    """True when the emitter's enabled renderers are all mesh renderers."""
    try:
        kinds = [t for t, props in renderer_exports(system, emitter) if props.get("bIsEnabled", True)]
    except Exception:
        return False
    return bool(kinds) and all("Mesh" in t for t in kinds)


def position_binding(system, emitter):
    for rtype, props in renderer_exports(system, emitter):
        if ("Mesh" in rtype or "Sprite" in rtype) and props.get("bIsEnabled", True):
            return binding_name(props, "PositionBinding", "Position")
    return "Position"


def play(exports, user, seconds, seed=1, lod_distance=0.0):
    system = niagara.System(exports, seed=seed, user=user)
    system.lod_distance = float(lod_distance)
    recorders = {}
    for i in range(int(round(seconds / DT))):
        system.tick(DT)
        for e in system.emitters:
            if e.name not in recorders:
                recorders[e.name] = Recorder(tracked_names(system, e))
                recorders[e.name].mesh_only = mesh_only(system, e)
                recorders[e.name].position_attr = position_binding(system, e)
            recorders[e.name].tick(e, i * DT)
        if system.done:
            break
    for e in system.emitters:
        recorders.setdefault(e.name, Recorder())
    return system, recorders


def gate_values(params):
    out = {}
    for p in params:
        name, equals, value = p.partition("=")
        # "name=3" is an int parameter, "name=8.0" a float one
        out[name] = ([float(value)] if "." in value else int(value)) if equals else [1.0]
    return out


def find_gates(exports, system, recorders, seconds):
    """Emitters that spawned nothing may wait on user parameters (the game sets them). Try the
    system's float parameters at 1, then its bool ones too, then drop parameters one at a time while
    the same emitters still wake. Returns (parameters, emitters that woke) or None."""
    quiet = [e.name for e in system.emitters if recorders[e.name].total == 0]
    if not quiet:
        return None
    users = system.users()
    floats = [n for n, t, v in users if t == "NiagaraFloat"]
    both = [n for n, t, v in users if t in ("NiagaraFloat", "NiagaraBool")]
    for pool in (floats, both):
        if not pool:
            continue
        _, rec = play(exports, {n: [1.0] for n in pool}, seconds)
        woke = [n for n in quiet if rec.get(n) and rec[n].total > 0]
        if not woke:
            continue
        keep = list(pool)
        for n in (list(pool) if len(pool) <= 20 else []):
            trial = [k for k in keep if k != n]
            if not trial:
                continue
            _, rec = play(exports, {k: [1.0] for k in trial}, seconds)
            if all(rec.get(w) and rec[w].total > 0 for w in woke):
                keep = trial
        return keep, woke
    best = None
    for n, t, v in users:
        if t != "NiagaraInt32":
            continue
        for value in range(9):
            if value == v:
                continue
            _, rec = play(exports, {n: value}, max(seconds, 6.0))
            woke = [q for q in quiet if rec.get(q) and rec[q].total > 0]
            if woke and (best is None or len(woke) > len(best[1])):
                best = (["%s=%d" % (n, value)], woke)
    return best


def size_peaks(exports, user, seconds):
    """{mesh-only emitter: the largest Scale its particles reach on each axis} over a play."""
    system = niagara.System(exports, seed=1, user=user)
    peaks = {}
    for _ in range(int(round(seconds / DT))):
        system.tick(DT)
        for e in system.emitters:
            count = int(e.data.count)
            scale = e.attribute("Scale") if count and mesh_only(system, e) else None
            if scale is not None:
                now = np.abs(np.array(scale[:3, :count], np.float64)).max(axis=1)
                peaks[e.name] = np.maximum(peaks.get(e.name, 0.0), now)
        if system.done:
            break
    return system, peaks


def curve_end(exports):
    """The last key time of the system's longest curve: how far a game timeline that drives it runs."""
    ends = [key.get("Time", 0.0) for e in exports if str(e.get("type")).startswith("NiagaraDataInterface")
            for curve in e["props"].values() if isinstance(curve, dict) for key in curve.get("Keys") or []]
    return float(max(ends, default=1.0))


def find_stretch(exports, seconds):
    """Mesh emitters that spawn but stay flat on an axis may wait on a user float the game raises (a tendril's
    grow amount). Try each float that is 0, alone, running the asset's own scripts: first at the end of the asset's
    longest curve (a timeline, fully played), then at 1. Returns {emitter: ["name=value"]} for those that gain a
    size on every flat axis."""
    system, base = size_peaks(exports, {}, seconds)
    flat = {n: p < 1e-4 for n, p in base.items() if (p < 1e-4).any() and not (p < 1e-4).all()}
    found = {}
    if not flat:
        return found
    for name, tname, value in system.users():
        if tname != "NiagaraFloat" or value:
            continue
        for at in sorted({1.0, max(1.0, curve_end(exports))}, reverse=True):
            _, peaks = size_peaks(exports, {name: [at]}, seconds)
            for emitter, axes in flat.items():
                if emitter not in found and emitter in peaks and (peaks[emitter][axes] >= 1e-4).all():
                    found[emitter] = ["%s=%.2f" % (name, at)]
    return found


# ---------------------------------------------------------------- what it says

def r4(x):
    return round(float(x), 4)


def split_births(births):
    """(bursts, loop period, rate). A burst that comes round again and again (at least three times,
    evenly, at least 0.25 s apart) is one burst of a loop of that period. What is left: births on
    the first tick are a burst at time 0; the later ones, at least three of them, are a steady rate
    (events after the first, over the time from the first to the last); fewer are bursts of their
    own."""
    multi = [(t, n) for t, n in births if n >= 2]
    period, repeated = 0.0, set()
    if len(multi) >= 3:
        gaps = np.diff([t for t, n in multi])
        mean = float(gaps.mean())
        if mean >= 0.25 and float(gaps.std()) <= 0.05 * mean + DT:
            period = mean
            repeated = {t for t, n in multi}
    rest = [(t, n) for t, n in births if t not in repeated]
    bursts = []
    if period:
        counts = [n for t, n in multi]
        bursts.append({"time": 0.0, "count": int(np.median(counts))})
    start = sum(n for t, n in rest if t < DT / 2)
    if start:
        bursts.append({"time": 0.0, "count": int(start)})
    late = [(t, n) for t, n in rest if t >= DT / 2]
    rate = 0.0
    if len(late) >= 3:
        span = late[-1][0] - late[0][0]
        rate = sum(n for t, n in late[1:]) / span if span > 0 else 0.0
    else:
        bursts += [{"time": r4(t), "count": int(n)} for t, n in late]
    return bursts, r4(period), r4(rate)


def at_age(values, ages, c):
    """The value of each row at age c, from the samples near it. The first and last key have samples on one side
    only, so their plain mean is the value half a step inside the life; a line through them is read at the end."""
    if 0.0 < c < 1.0:
        return values.mean(axis=1)
    off = ages - ages.mean()
    spread = float((off * off).sum())
    if spread < 1e-12:
        return values.mean(axis=1)
    slope = (values * off).sum(axis=1) / spread
    end = values.mean(axis=1) + slope * (c - ages.mean())
    return np.clip(end, values.min(axis=1), values.max(axis=1))


def curves(r):
    """Colour and size over normalised age, as CURVE_POINTS points: each the mean over the
    particle-ticks near that age. Size comes back as a fraction of its largest."""
    if not r.ages:
        return [], [], None
    age = np.concatenate(r.ages)
    keep = age <= 1.0 + 1e-9
    age = age[keep]
    if not len(age):
        return [], [], None
    centers = np.linspace(0.0, 1.0, CURVE_POINTS)
    half = 0.5 / (CURVE_POINTS - 1)
    color_rows = [c for c in r.colors if c is not None]
    size_rows = [s for s in r.sizes if s is not None]
    color = np.hstack(color_rows)[:, keep] if color_rows else None
    size = np.hstack(size_rows)[:, keep] if size_rows else None
    color_out, size_pts = [], []
    for c in centers:
        near = np.abs(age - c) <= half + 1e-9
        if not near.any():
            continue
        if color is not None:
            m = at_age(color[:, near], age[near], c)
            color_out.append({"t": r4(c), "r": r4(m[0]), "g": r4(m[1]), "b": r4(m[2]), "a": r4(m[3])})
        if size is not None:
            size_pts.append((c, at_age(size[:, near], age[near], c)))
    size_out, start = [], None
    if size_pts:
        stack = np.array([s for _, s in size_pts])
        top = stack[np.argmax(np.abs(stack), axis=0), np.arange(stack.shape[1])]
        start = {"x": r4(top[0]), "y": r4(top[1]), "z": r4(top[2])}
        drive = top[0] if abs(top[0]) > 1e-9 else 1.0
        axis = [t if abs(t) > 1e-9 else 1.0 for t in top]
        size_out = [{"t": r4(c), "s": r4(s[0] / drive), "x": r4(s[0] / axis[0]), "y": r4(s[1] / axis[1]), "z": r4(s[2] / axis[2])} for c, s in size_pts]
    return color_out, size_out, start


def size_spread(r):
    """Particles of one emitter often share one size shape over their life and differ only in the size they start
    with (a random range per axis). Averaging them blurs both: opposite signs cancel and the range is lost. Each
    particle's samples are divided by its own largest value per axis; the mean of those ratios is the shape, and
    the spread of the largest values is the starting range. None when there is nothing to separate."""
    parts = []
    for samples in r.psize.values():
        samples = sorted(samples, key=lambda x: x[0])
        if len(samples) >= 3:
            parts.append(np.array([v for _, v in samples]).reshape(len(samples), -1)[:, :3])
            parts[-1] = (np.array([t for t, _ in samples]), parts[-1])
    if len(parts) < 2:
        return None
    bases = []
    for ages, arr in parts:
        bases.append(arr[np.argmax(np.abs(arr), axis=0), np.arange(arr.shape[1])])
    bases = np.array(bases)
    mags = np.abs(bases)
    top, bottom = mags.max(axis=0), mags.min(axis=0)
    spread = (top - bottom) > 0.03 * np.maximum(top, 1e-9)
    mixed = [bool(((bases[:, k] < 0).any() and (bases[:, k] > 0).any())) for k in range(bases.shape[1])]
    if not spread.any() and not any(mixed):
        return None
    centers = np.linspace(0.0, 1.0, CURVE_POINTS)
    half = 0.5 / (CURVE_POINTS - 1)
    ratio_ages, ratios = [], []
    for (ages, arr), base in zip(parts, bases):
        safe = np.where(np.abs(base) > 1e-9, base, 1.0)
        ratio_ages.append(ages)
        ratios.append(arr / safe)
    ages = np.concatenate(ratio_ages)
    rat = np.vstack(ratios)
    keep = ages <= 1.0 + 1e-9
    ages, rat = ages[keep], rat[keep]
    pts = []
    for c in centers:
        near = np.abs(ages - c) <= half + 1e-9
        if near.any():
            pts.append((c, at_age(rat[near].T, ages[near], c)))
    if not pts:
        return None
    stack = np.array([m for _, m in pts])
    peak = stack[np.argmax(np.abs(stack), axis=0), np.arange(stack.shape[1])]
    peak = np.where(np.abs(peak) > 1e-9, peak, 1.0)
    def settle(v):
        # a curve that ends a hair below zero (an overshoot of the Unreal curve) is zero, not a sign change
        return 0.0 if -0.1 < v < 0.0 else v
    shape = [{"t": r4(c), "s": settle(r4(m[0] / peak[0])), "x": settle(r4(m[0] / peak[0])), "y": settle(r4(m[1] / peak[1])), "z": settle(r4(m[2] / peak[2]))} for c, m in pts]
    scaled = bases * peak
    lo, hi, mean, signs = [], [], [], []
    for k in range(scaled.shape[1]):
        col = scaled[:, k]
        sign = -1.0 if (col < 0).sum() * 2 > len(col) else 1.0
        m = np.abs(col)
        lo.append(r4(m.min())); hi.append(r4(m.max())); mean.append(r4(m.mean())); signs.append(sign)
    def signed(vals, pick):
        return {"x": r4(pick(0, vals)), "y": r4(pick(1, vals)), "z": r4(pick(2, vals))}
    rng = {"min": signed(None, lambda k, _: signs[k] * (lo[k] if signs[k] > 0 else hi[k])),
           "max": signed(None, lambda k, _: signs[k] * (hi[k] if signs[k] > 0 else lo[k]))}
    start = signed(None, lambda k, _: signs[k] * mean[k])
    return {"sizeCurve": shape, "startSize": start, "startSizeRange": rng, "particles": len(parts),
            "mixedSign": [k for k, m in zip("xyz", mixed) if m]}


def stream_curves(r):
    """Each tracked attribute over normalised age on STREAM_POINTS points: the smallest, largest and mean value of
    every component across the particles, each particle's own samples interpolated onto the points."""
    out = {}
    r.incomplete = []
    grid = np.linspace(0.0, 1.0, STREAM_POINTS)
    for name, book in r.tracked.items():
        rows = []
        partial = []
        for samples in book.values():
            if len(samples) < 2:
                continue
            samples = sorted(samples, key=lambda x: x[0])
            ages = np.array([x[0] for x in samples])
            vals = np.array([x[1] for x in samples])
            if samples[-1][0] < 0.9:
                partial.append(vals)
                continue
            rows.append(np.stack([np.interp(grid, ages, vals[:, c]) for c in range(vals.shape[1])], axis=1))
        if not rows and partial:
            if all(float(np.max(np.abs(v - v[0]))) < 1e-9 for v in partial):
                rows = [np.tile(v[0], (STREAM_POINTS, 1)) for v in partial]
            else:
                r.incomplete.append(name)
        if not rows:
            continue
        cube = np.stack(rows)
        out[name] = {"width": int(cube.shape[2]), "particles": int(cube.shape[0]),
                     "min": cube.min(axis=0).tolist(), "max": cube.max(axis=0).tolist(), "mean": cube.mean(axis=0).tolist()}
    if not r.ages:
        for name, vals in r.held.items():
            cube = np.repeat(vals.T[:, None, :], STREAM_POINTS, axis=1)
            out[name] = {"width": int(cube.shape[2]), "particles": int(cube.shape[0]),
                         "min": cube.min(axis=0).tolist(), "max": cube.max(axis=0).tolist(), "mean": cube.mean(axis=0).tolist()}
    return out


MOTION_MIN_PARTICLES = 4
MOTION_VELOCITY = ("Velocity",)


def grid_samples(book, grid, width):
    """(particles, STREAM_POINTS, width) of each particle that lived out its life, its samples put on the age grid."""
    rows = []
    for samples in book.values():
        if len(samples) < 2:
            continue
        samples = sorted(samples, key=lambda x: x[0])
        if samples[-1][0] < 0.9:
            continue
        ages = np.array([x[0] for x in samples])
        vals = np.array([np.atleast_1d(x[1])[:width] for x in samples])
        rows.append(np.stack([np.interp(grid, ages, vals[:, c]) for c in range(vals.shape[1])], axis=1))
    return np.stack(rows) if rows else None


SPREAD_MIN_PARTICLES = 8
SPREAD_MIN_SPEED = 1.0
SPREAD_MIN_SHARE = 0.05


def velocity_spread(cube, grid, factor, v0, added, life):
    if cube.shape[0] < SPREAD_MIN_PARTICLES:
        return None
    residual = cube - factor[None, :, None] * v0[:, None, :] - added[None, :, :]
    envelope = math.sqrt(3.0) * residual.std(axis=0)
    top = float(np.abs(cube).max())
    if float(envelope.max()) <= SPREAD_MIN_SPEED or float(envelope.max()) <= SPREAD_MIN_SHARE * top:
        return None
    integrate = getattr(np, "trapezoid", None) or np.trapz
    real = life * integrate(residual, grid, axis=1)
    modelled = life * integrate(envelope, grid, axis=0) / math.sqrt(3.0)
    scale = np.clip(real.std(axis=0) / np.maximum(modelled, 1e-9), 0.0, 1.5)
    return envelope * scale[None, :]


def mesh_spin(book, life):
    """How mesh particles turn about Unreal's up axis while alive, in degrees. A steady turn is given as the
    smallest and largest rate of any particle (deg/s), so Unity keeps turning for as long as the particle
    lives; an uneven one as the mean angle over normalised age. offAxis: they also turn about another axis,
    which is not carried. None when nothing turns."""
    grid = np.linspace(0.0, 1.0, STREAM_POINTS)
    rates, curves_, off_axis, steady, turned = [], [], False, True, 0.0
    axes = []  # each particle's mean turn rate about Unreal x, y, z (deg/s)
    for samples in book.values():
        samples = sorted(samples, key=lambda x: x[2])
        if len(samples) < 3 or len(samples[0][1]) < 4:
            continue
        q = np.array([s[1][:4] for s in samples], np.float64)
        q /= np.maximum(np.linalg.norm(q, axis=1), 1e-12)[:, None]
        t = np.array([s[2] for s in samples])
        x1, y1, z1, w1 = q[1:].T
        x0, y0, z0, w0 = q[:-1].T
        # the turn from one tick to the next: q1 * conjugate(q0)
        dx = -w1 * x0 + x1 * w0 - y1 * z0 + z1 * y0
        dy = -w1 * y0 + x1 * z0 + y1 * w0 - z1 * x0
        dz = -w1 * z0 - x1 * y0 + y1 * x0 + z1 * w0
        dw = w1 * w0 + x1 * x0 + y1 * y0 + z1 * z0
        sign = np.where(dw < 0, -1.0, 1.0)
        dx, dy, dz, dw = dx * sign, dy * sign, dz * sign, dw * sign
        v = np.stack([dx, dy, dz], axis=1)
        n = np.linalg.norm(v, axis=1)
        step = v * (np.degrees(2.0 * np.arctan2(n, dw)) / np.maximum(n, 1e-12))[:, None]
        if t[-1] > t[0]:
            axes.append(step.sum(axis=0) / (t[-1] - t[0]))
        if float(np.degrees(2.0 * np.hypot(dx, dy)).sum()) > 2.0:
            off_axis = True
            continue
        yaw = np.concatenate([[0.0], np.cumsum(np.degrees(2.0 * np.arctan2(dz, dw)))])
        span = t[-1] - t[0]
        if span <= 0:
            continue
        rate, base = np.polyfit(t, yaw, 1)
        if float(np.abs(yaw - (rate * t + base)).max()) > 2.0:
            steady = False
        rates.append(rate)
        turned = max(turned, float(np.abs(yaw).max()))
        ages = np.array([s[0] for s in samples])
        order = np.argsort(ages)
        if ages.max() >= 0.9:
            curves_.append(np.interp(grid, ages[order], yaw[order]))
    if off_axis and axes:
        a = np.array(axes)
        return {"offAxis": True, "axes": {"min": [r4(x) for x in a.min(axis=0)], "max": [r4(x) for x in a.max(axis=0)]}}
    out = {}
    if turned > 0.5:
        if steady:
            out.update({"min": r4(min(rates)), "max": r4(max(rates))})
        elif curves_:
            out.update({"delta": [r4(v) for v in np.mean(curves_, axis=0)], "life": r4(life)})
        else:
            out["uneven"] = True
    return out or None


def motion_fit(r):
    """How the particles moved and turned over their age, from what the replay recorded, as things a Unity Particle System has
    modules for. Each particle's velocity is v(a) = k(a) * v0 + A(a): k the speed factor (drag slows it), A a velocity added to every
    particle alike (gravity and other forces), both found by least squares across the particles at each point of the age grid.
    Velocity in cm/s, rotation in degrees, ribbon width in cm; any part that does not change is left out."""
    if not r.tracked:
        return None
    grid = np.linspace(0.0, 1.0, STREAM_POINTS)
    life = float(np.mean(r.lifetimes)) if r.lifetimes else 0.0
    out = {"life": r4(life)}
    for name in MOTION_VELOCITY:
        book = next((b for n, b in r.tracked.items() if n == name or n.endswith("Velocity")), None)
        if book is None:
            continue
        cube = grid_samples(book, grid, 3)
        if cube is None or cube.shape[0] < MOTION_MIN_PARTICLES or cube.shape[2] < 3:
            continue
        v0 = cube[:, 0, :]
        m0 = v0.mean(axis=0)
        d0 = v0 - m0
        denom = float((d0 * d0).sum())
        factor, added = [], []
        for k in range(STREAM_POINTS):
            vk = cube[:, k, :]
            mk = vk.mean(axis=0)
            f = float((d0 * (vk - mk)).sum() / denom) if denom > 1e-6 else 1.0
            f = max(-1.0, min(4.0, f))
            factor.append(f)
            added.append(mk - f * m0)
        added = np.array(added)
        if denom > 1e-6 and max(abs(f - 1.0) for f in factor) > 0.03:
            out["speed"] = [r4(f) for f in factor]
        if float(np.abs(added).max()) > 1.0:
            out["added"] = [[r4(c) for c in a] for a in added]
        spread = velocity_spread(cube, grid, np.array(factor), v0, added, life)
        if spread is not None:
            out["spread"] = [[r4(c) for c in a] for a in spread]
        break
    for n, book in r.tracked.items():
        if "Rotation" in n:
            cube = grid_samples(book, grid, 1)
            if cube is not None and cube.shape[0] >= MOTION_MIN_PARTICLES:
                delta = (cube[:, :, 0] - cube[:, :1, 0]).mean(axis=0)
                if float(np.abs(delta).max()) > 0.5:
                    out["rotation"] = [r4(d) for d in delta]
            break
    for n, book in r.tracked.items():
        if n.endswith("MeshOrientation"):
            spin = mesh_spin(book, life)
            if spin:
                out["meshSpin"] = spin
            break
    for n, book in r.tracked.items():
        if "Width" in n:
            cube = grid_samples(book, grid, 1)
            if cube is not None and cube.shape[0] >= 1:
                out["width"] = [r4(w) for w in cube[:, :, 0].mean(axis=0)]
            break
    return out if len(out) > 1 else None


def strip(path):
    return re.sub(r"\.\d+$", "", path) if isinstance(path, str) else None


def object_path(ref):
    return strip((ref or {}).get("ObjectPath")) if isinstance(ref, dict) else None


def renderers(system, emitter):
    """Each renderer an emitter draws with: its kind and the materials and meshes it names."""
    version = getattr(emitter, "version", None)
    if version is None:
        version = (getattr(emitter, "export", None) or {}).get("props") or {}
    found = []
    for ref in version.get("RendererProperties") or []:
        export = system.export(ref)
        if export is None:
            continue
        props = export["props"]
        kind = export["type"].replace("Niagara", "").replace("RendererProperties", "")
        info = {"kind": kind, "enabled": bool(props.get("bIsEnabled", True)), "material": "", "mesh": "", "materials": [],
                "facing": str(props.get("FacingMode") or "").split("::")[-1], "note": ""}
        if kind in ("Sprite", "Ribbon"):
            info["material"] = object_path(props.get("Material")) or ""
        elif kind == "Mesh":
            meshes = [object_path(m.get("Mesh")) for m in props.get("Meshes") or []]
            info["mesh"] = next((m for m in meshes if m), "")
            if props.get("bOverrideMaterials"):
                info["materials"] = [p for p in (object_path(o.get("ExplicitMat")) for o in props.get("OverrideMaterials") or []) if p]
            info["material"] = info["materials"][0] if info["materials"] else ""
            if not info["material"]:
                info["note"] = "uses the mesh's own materials"
        elif kind == "Light":
            info["note"] = "light renderer: not converted"
        else:
            info["note"] = "%s renderer: not converted" % kind
        found.append(info)
    return found


def renderer_exports(system, emitter):
    """The properties of each renderer an emitter draws with: [(type name, properties)]."""
    version = getattr(emitter, "version", None)
    if version is None:
        version = (getattr(emitter, "export", None) or {}).get("props") or {}
    found = []
    for ref in version.get("RendererProperties") or []:
        export = system.export(ref)
        if export is not None:
            found.append((export["type"], export["props"]))
    return found


def euler_from_quaternion(q):
    """Quaternions (x, y, z, w; shape (4, n)) as Unreal rotators: (roll, pitch, yaw) in degrees, shape (3, n)."""
    x, y, z, w = (np.asarray(q[i], np.float64) for i in range(4))
    norm = np.sqrt(x * x + y * y + z * z + w * w)
    norm = np.where(norm > 0, norm, 1.0)
    x, y, z, w = x / norm, y / norm, z / norm, w / norm
    m20 = 2 * (x * z - w * y)
    m10 = 2 * (x * y + w * z)
    m00 = 1 - 2 * (y * y + z * z)
    m21 = 2 * (y * z + w * x)
    m22 = 1 - 2 * (x * x + y * y)
    pitch = np.arcsin(np.clip(m20, -1.0, 1.0))
    yaw = np.arctan2(m10, m00)
    roll = np.arctan2(-m21, m22)
    return np.degrees(np.stack([roll, pitch, yaw]))


def initial_ranges(r):
    """What each particle was born with, as the smallest and largest value of every component: position and
    velocity in cm and cm/s, sprite rotation in degrees, mesh orientation as roll, pitch and yaw in degrees."""
    out = {}
    for name, parts in r.initial.items():
        rows = np.hstack(parts)
        if not rows.shape[1]:
            continue
        if name == "MeshOrientation":
            if rows.shape[0] < 4:
                continue
            rows = euler_from_quaternion(rows)
        out[name] = {"min": [r4(v) for v in rows.min(axis=1)], "max": [r4(v) for v in rows.max(axis=1)]}
    return out


MIN_SHAPE_POINTS = 20


def fit_line_or_cone(pts, center, ext):
    """Points on one straight line (in any direction), or filling a round cone from its tip. None otherwise."""
    u, s, vt = np.linalg.svd(pts - pts.mean(axis=0), full_matrices=False)
    base = {"center": [r4(v) for v in center], "extent": [r4(v) for v in ext], "n": int(len(pts))}
    if s[0] > 0 and s[1] < 0.02 * s[0]:
        along = (pts - center) @ vt[0]
        mid = center + vt[0] * (along.max() + along.min()) / 2.0
        return dict(base, kind="line", center=[r4(v) for v in mid], dir=[r4(v) for v in vt[0]], half=r4((along.max() - along.min()) / 2.0))
    for axis in range(3):
        i, j = [k for k in range(3) if k != axis]
        if min(ext[i], ext[j]) < 1.0 or ext[axis] < 1.0 or min(ext[i], ext[j]) < 0.8 * max(ext[i], ext[j]):
            continue
        radius = float(max(ext[i], ext[j]))
        rho = np.hypot(pts[:, i] - center[i], pts[:, j] - center[j]) / radius
        for sign in (1.0, -1.0):
            h = sign * (pts[:, axis] - center[axis]) / (2.0 * ext[axis]) + 0.5      # 0 at the narrow end of the box, 1 at the wide end
            low, top = h < 1.0 / 3.0, h > 0.85
            if not low.any() or not top.any() or rho[low].max() > 0.75 or rho[top].max() < 0.75:
                continue
            # few points are born near a cone's tip, so the tip can lie a little past the lowest one
            for past in np.arange(0.0, 0.36, 0.05):
                if (rho <= (h + past) / (1.0 + past) + 0.08).mean() >= 0.98:
                    apex = center.copy()
                    apex[axis] = center[axis] - sign * ext[axis] * (1.0 + 2.0 * past)
                    direction = [0.0, 0.0, 0.0]
                    direction[axis] = sign
                    return dict(base, kind="cone", center=[r4(v) for v in apex], dir=direction, half=r4(ext[axis] * (1.0 + past)), radius=r4(radius))
    return None


def fit_position_shape(r):
    """Which spawn shape the born positions came from. The positions of every birth are scaled by the box that holds them
    (per axis, so a squashed shape still reads as round), then the distance from the centre says what the cloud is: nearly
    all inside distance 1 is round (a ball, or a shell when the inner points are missing), a good share outside it is a
    box. A cloud flat in one axis is judged the same way in the other two (disc, ring or rectangle). Returns None when
    there are too few births or nothing clearly better than a box."""
    parts = r.initial.get("Position")
    if not parts:
        return None
    pts = np.hstack(parts)
    if pts.shape[0] < 3 or pts.shape[1] < MIN_SHAPE_POINTS:
        return None
    pts = pts[:3].T
    lo, hi = pts.min(axis=0), pts.max(axis=0)
    center, ext = (lo + hi) / 2.0, (hi - lo) / 2.0
    big = float(ext.max())
    if big < 1.0:
        return {"kind": "point", "center": [r4(v) for v in center], "extent": [0.0, 0.0, 0.0], "n": int(len(pts))}
    other = fit_line_or_cone(pts, center, ext)
    if other:
        return other
    live = ext > 0.02 * big
    q = np.zeros_like(pts)
    q[:, live] = (pts[:, live] - center[live]) / ext[live]
    dist = np.linalg.norm(q, axis=1)
    dims = int(live.sum())
    # points past this distance in the scaled box: almost none for a round shape, many for a box (corners). Fewer
    # samples make the box estimate looser, so the limits are set from simulated shapes (see the tests in the docs).
    reach = 1.2 if dims == 3 else 1.1
    outside = float((dist > reach).mean())
    inner = float(np.percentile(dist, 5))
    median = float(np.median(dist))
    out = {"center": [r4(v) for v in center], "extent": [r4(v) for v in ext], "n": int(len(pts)), "inner": r4(min(max(inner, 0.0), 1.0))}
    # on the edges of a box (or the outline of a rectangle): every point is at the limit on all free axes but one
    at_limit = (np.abs(q[:, live]) > 0.97).sum(axis=1)
    if dims >= 2 and float((at_limit >= dims - 1).mean()) >= 0.95 and float((at_limit == dims - 1).mean()) >= 0.5:
        inside = np.abs(q[:, live]).min(axis=1)
        if float(np.percentile(inside, 75)) < 0.95:      # they run along the edges, not only the corners
            return dict(out, kind="edges")
    if dims == 3:
        if outside <= 0.08:
            out["kind"] = "shell" if inner > 0.8 else "sphere"
        else:
            return None
    elif dims == 2:
        out["thin"] = "xyz"[int(np.argmin(ext))]
        if outside <= 0.05:
            out["kind"] = "ring" if inner > 0.8 else "disc"
        elif outside >= 0.12 or float((np.abs(q[:, live]) > 0.8).all(axis=1).mean()) >= 0.02:
            out["kind"] = "rect"       # points sit in the corners, which a disc or ring never reaches
        else:
            return None
    else:
        return None
    out["median"] = r4(median)
    return out


def radial_birth(r, name=""):
    """Set when every particle was born moving straight away from one point (the emitter's origin or any other): that point
    and the radius and speed ranges (cm)."""
    pos, vel = r.initial.get("Position"), r.initial.get("Velocity")
    if not pos or not vel:
        return None
    p, v = np.concatenate(pos, axis=1)[:3].T, np.concatenate(vel, axis=1)[:3].T
    if len(p) != len(v) or len(p) < 4:
        return None
    speed = np.linalg.norm(v, axis=1)
    if speed.min() <= 1e-4:
        return None

    def outward(origin):
        rel = p - origin
        radius = np.linalg.norm(rel, axis=1)
        if radius.min() < 1.0:
            return radius, -1.0
        return radius, float(((rel * v).sum(axis=1) / (radius * speed)).min())

    center = np.zeros(3)
    radius, fit = outward(center)
    if fit < 0.98 and len(p) >= 6:
        unit = v / speed[:, None]
        across = np.eye(3)[None, :, :] - unit[:, :, None] * unit[:, None, :]
        fitted = np.linalg.lstsq(across.sum(axis=0), np.einsum("nij,nj->i", across, p), rcond=None)[0]
        fitted_radius, fitted_fit = outward(fitted)
        print("DIAG %s: outward fit %.3f from the emitter origin, %.3f from (%.0f, %.0f, %.0f) cm, over %d births"
              % (name, fit, fitted_fit, fitted[0], fitted[1], fitted[2], len(p)))
        if np.linalg.norm(fitted) <= np.linalg.norm(p, axis=1).max():
            center, radius, fit = fitted, fitted_radius, fitted_fit
    if fit < 0.98:
        return None
    return {"center": [r4(c) for c in center], "radius": [r4(radius.min()), r4(radius.max())], "speed": [r4(speed.min()), r4(speed.max())]}


ORBIT_MIN_TURN = 10.0       # degrees a particle must circle over its life to count as orbiting
ORBIT_SETTLED = 0.3         # normalised age from which radius, height and turn rate are read


def orbit_fit(r):
    """Particles circling the emitter's up axis at a steady rate, for Unity's Orbital velocity: the ranges of radius (cm), of
    height above the particle's Position (cm) and of turn rate (degrees/s, Unreal's sense), and how the height of the
    centre moves over life. None unless nearly every particle that lived long enough does this."""
    grid = np.linspace(0.0, 1.0, STREAM_POINTS)
    radius, height, rate, turn, rise = [], [], [], [], []
    tried = 0
    for samples in r.paths.values():
        ages = np.array([s[0] for s in samples])
        late = ages > ORBIT_SETTLED
        if ages.max() < 0.6 or late.sum() < 8:
            continue
        tried += 1
        drawn, base = np.array([s[1] for s in samples]), np.array([s[3] for s in samples])
        seconds = np.array([s[2] for s in samples])
        separate = r.position_attr != "Position"
        x, y = drawn[:, 0], drawn[:, 1]
        rad = np.hypot(x, y)[late]
        angle = np.unwrap(np.arctan2(y, x))[late]
        if rad.mean() < 5.0 or rad.std() > 0.05 * rad.mean():
            continue
        line = np.polyfit(seconds[late], angle, 1)
        if np.degrees(np.abs(angle - np.polyval(line, seconds[late])).max()) > 3.0:
            continue
        life = float(np.median(seconds[late] / ages[late]))
        if abs(np.degrees(line[0])) * life < ORBIT_MIN_TURN:
            continue
        z = base[:, 2] if separate else drawn[:, 2]
        radius.append(float(rad.mean()))
        first = float(z[np.argmin(ages)])    # where it was born; Unity's shape takes this, the velocity only what changes
        height.append(first + (float(np.median((drawn[:, 2] - z)[late])) if separate else 0.0))
        rate.append(float(np.degrees(line[0])))
        rise.append(np.interp(grid, ages, z - first))
    if len(rate) < MOTION_MIN_PARTICLES or len(rate) < 0.9 * tried:
        return None
    rise = np.array(rise)
    return {"particles": len(rate), "radius": [r4(min(radius)), r4(max(radius))], "height": [r4(min(height)), r4(max(height))],
            "rate": [r4(min(rate)), r4(max(rate))], "riseMin": [r4(v) for v in rise.min(axis=0)],
            "riseMax": [r4(v) for v in rise.max(axis=0)], "attribute": r.position_attr}


VIEW_DISTANCES = (500, 1000, 1500, 2000, 2500, 3000, 4000, 5000, 7500, 10000, 15000)     # cm


def size_peak(r):
    return max((float(np.abs(s).max()) for s in r.sizes if s is not None and s.size), default=None)


def find_view_fade(exports, recorders, gated, seconds):
    """Emitters whose particles have no size up close because their scripts grow them with viewing distance
    (Engine.Owner.LODDistance). {emitter: (hidden up to cm, full from cm)}; their recorder is replaced by one from far away."""
    hidden = [n for n, r in recorders.items() if r.total and size_peak(r) == 0.0]
    fades = {}
    if not hidden:
        return fades
    peaks = {n: [] for n in hidden}
    for distance in VIEW_DISTANCES:
        for n in hidden:
            _, probe = play(exports, gate_values(gated.get(n, [])), min(seconds, 4.0), lod_distance=distance)
            peaks[n].append(size_peak(probe[n]) or 0.0 if n in probe else 0.0)
    for n in hidden:
        top = max(peaks[n])
        if top <= 0.0:
            continue
        first = next(i for i, v in enumerate(peaks[n]) if v > 0.0)
        full = next(i for i, v in enumerate(peaks[n]) if v >= 0.99 * top)
        near = float(VIEW_DISTANCES[first - 1]) if first else 0.0
        far = float(VIEW_DISTANCES[full])
        _, again = play(exports, gate_values(gated.get(n, [])), seconds, lod_distance=far)
        again[n].window = seconds
        recorders[n] = again[n]
        fades[n] = (near, far)
        print("%s has no size up close: it grows in between %.0f and %.0f m away" % (n, near / 100, far / 100))
    return fades


def summarize(system, e, r, required, approximate):
    bursts, period, rate = split_births(r.births)
    color, size, start = curves(r)
    life = np.array(r.lifetimes) if r.lifetimes else None
    out = {
        "name": e.name,
        "local": bool(e.local),
        "approximate": e.name in approximate,
        "requires": required,
        "persistent": bool(r.persistent),
        "bursts": bursts,
        "loopPeriod": period,
        "rate": rate,
        "firstBirth": r4(min(t for t, n in r.births)) if r.births else 0.0,
        "totalBorn": int(r.total),
        "maxAlive": int(r.max_alive),
        "lifetimeMin": r4(life.min()) if life is not None else 0.0,
        "lifetimeMax": r4(life.max()) if life is not None else 0.0,
        "colorCurve": color,
        "sizeCurve": size,
        "startSize": start or ({"x": r4(r.last_size[0]), "y": r4(r.last_size[1]), "z": r4(r.last_size[2])} if r.last_size is not None else {"x": 1.0, "y": 1.0, "z": 1.0}),
        "startSizeRange": None,
        "sizeSpread": None,
        "sizeUnit": "cm" if r.sprite else "scale",
        "initial": initial_ranges(r),
        "positionShape": fit_position_shape(r),
        "streams": stream_curves(r),
        "motion": motion_fit(r) if MOTION_FIT else None,
        "radialBirth": radial_birth(r, e.name) if e.local else None,
        "ribbonPaths": ribbon_paths(r, r.window) if r.ribbon and r.window else None,
        "ribbonCount": ribbon_count(r) if r.ribbon else None,
        "incompleteStreams": list(getattr(r, "incomplete", [])),
        "noAge": bool(r.total and not r.ages),
        "renderers": renderers(system, e),
    }
    spread = size_spread(r) if r.psize else None
    if spread:
        out["sizeCurve"] = spread["sizeCurve"]
        out["startSize"] = spread["startSize"]
        out["startSizeRange"] = spread["startSizeRange"]
        out["sizeSpread"] = {"particles": spread["particles"], "mixedSign": spread["mixedSign"]}
    return out


# ---------------------------------------------------------------- the Unity script


# ---------------------------------------------------------------- the run

def replay(exports, name, source, seconds):
    """A GPU shader that fails part way must not lose the whole system: play it again without GPU shaders."""
    from niagara_core import niagara
    try:
        return _replay(exports, name, source, seconds)
    except Exception as ex:
        if not niagara.USE_GPU:
            raise
        print("DIAG GPU shader replay failed (%s: %s); playing again without it" % (type(ex).__name__, ex))
        niagara.USE_GPU = False
        try:
            return _replay(exports, name, source, seconds)
        finally:
            niagara.USE_GPU = True


def _replay(exports, name, source, seconds):
    asset = next((e for e in exports if e["type"] == "NiagaraSystem"), None)
    if asset is None:
        kinds = sorted({e["type"] for e in exports})
        sys.exit("%s is not a Niagara system (it holds: %s)" % (source, ", ".join(kinds[:8])))
    total = seconds
    print("playing %s for %.0f seconds" % (name, seconds))
    system, recorders = play(exports, {}, total)
    for r in recorders.values():
        r.window = seconds
    skipped = [{"emitter": n, "why": why} for n, why in system.skipped]
    gates = find_gates(exports, system, recorders, min(seconds, 3.0))
    gated = {}
    if gates:
        params, woke = gates
        print("emitters that needed user parameters: %s need %s" % (", ".join(woke), ", ".join(params)))
        gsys, grec = play(exports, gate_values(params), total)
        for r in grec.values():
            r.window = seconds
        for n in woke:
            recorders[n] = grec[n]
            gated[n] = params
    stretched = {}      # emitter: the play it is read from
    plays = {}
    for n, params in find_stretch(exports, min(seconds, 3.0)).items():
        if n in gated:
            continue
        print("%s is flat until the game raises %s: read there" % (n, ", ".join(params)))
        key = tuple(params)
        if key not in plays:
            plays[key] = play(exports, gate_values(key), total)
        psys, prec = plays[key]
        if n in prec and prec[n].total > 0:
            prec[n].window = seconds
            recorders[n] = prec[n]
            gated[n] = params
            stretched[n] = psys
    fades = find_view_fade(exports, recorders, gated, seconds)
    system.diag_recorders = recorders
    approximate = set(system.approximate)
    emitters = []
    for e in system.emitters:
        played = stretched.get(e.name) or (gsys if e.name in gated else None)
        source_emitter = next((x for x in played.emitters if x.name == e.name), e) if played else e
        emitters.append(summarize(system, source_emitter, recorders[e.name], gated.get(e.name, []), approximate))
    for em in emitters:
        em["streamSeconds"] = r4(seconds)
        em["stretched"] = em["name"] in stretched
    extend_streams(exports, emitters, recorders, gated, seconds)
    extend_persistent(exports, emitters, recorders, gated, seconds)
    for em in emitters:
        em["orbit"] = orbit_fit(recorders[em["name"]]) if MOTION_FIT else None
        if em["orbit"]:     # a longer play gives many more particles to take the ranges from
            name = em["name"]
            _, longer = play(exports, gate_values(gated.get(name, [])), max(seconds, 14.0))
            em["orbit"] = (orbit_fit(longer[name]) if name in longer else None) or em["orbit"]
        em["viewFade"] = list(fades[em["name"]]) if em["name"] in fades else None
    return system, emitters, skipped


def stream_is_motion(name):
    return name.endswith("Velocity") or name.endswith("SpriteRotation") or name.endswith("RibbonWidth") or name.endswith("MeshOrientation")


def seconds_series(r, window):
    grid = np.arange(0.0, window, DT)
    out = {}
    for name, book in r.tracked.items():
        if stream_is_motion(name):
            continue
        rows = []
        for samples in book.values():
            if len(samples) < 2:
                continue
            samples = sorted(samples, key=lambda x: x[2])
            ages = np.array([x[2] for x in samples])
            if ages[-1] < window:
                continue
            vals = np.array([np.atleast_1d(x[1]) for x in samples], np.float64)
            rows.append(np.stack([np.interp(grid, ages, vals[:, c]) for c in range(vals.shape[1])], axis=1))
        if rows:
            out[name] = np.stack(rows)
    return grid, out


def lag_error(sig, lag):
    n = sig.shape[0]
    m = n - int(math.ceil(lag)) - 1
    if m < 4:
        return float("inf")
    base = np.arange(n, dtype=np.float64)
    shifted = np.arange(m, dtype=np.float64) + lag
    worst = 0.0
    for c in range(sig.shape[1]):
        worst = max(worst, float(np.abs(np.interp(shifted, base, sig[:, c]) - sig[:m, c]).max()))
    return worst


def find_period(sig):
    n = sig.shape[0]
    span = float(np.ptp(sig, axis=0).max())
    tol = max(PERSIST_MOVE, PERSIST_PERIOD_TOLERANCE * span)
    tail = sig[n // 2:]
    if float(np.ptp(tail, axis=0).max()) <= tol:
        return None
    limit = tail.shape[0] // 3
    errors = [(lag_error(tail, float(lag)), lag) for lag in range(2, limit)]
    lag = next((float(l) for e, l in errors if e <= tol), None)
    if lag is None:
        for _, near in sorted(errors)[:5]:
            for f in np.arange(near - 1.0, near + 1.0001, 0.05):
                if f >= 2.0 and lag_error(tail, float(f)) <= tol:
                    lag = float(f) if lag is None else min(lag, float(f))
        if lag is None:
            return None
    m = n - int(math.ceil(lag)) - 1
    base = np.arange(n, dtype=np.float64)
    drift = np.zeros(m)
    for c in range(sig.shape[1]):
        drift = np.maximum(drift, np.abs(np.interp(np.arange(m, dtype=np.float64) + lag, base, sig[:, c]) - sig[:m, c]))
    bad = np.nonzero(drift > tol)[0]
    settle = int(bad[-1]) + 1 if len(bad) else 0
    return {"lag": lag, "settle": settle, "tolerance": tol}


def curve_rate(sig):
    span = float(np.ptp(sig, axis=0).max())
    tol = max(PERSIST_MOVE, PERSIST_PERIOD_TOLERANCE * span)
    n = sig.shape[0]
    base = np.arange(n, dtype=np.float64) * DT
    rate = PERSIST_RATE_MIN
    while rate < PERSIST_RATE_MAX:
        at = np.linspace(0.0, base[-1], int(round(base[-1] * rate)) + 1)
        worst = 0.0
        for c in range(sig.shape[1]):
            keys = np.interp(at, base, sig[:, c])
            worst = max(worst, float(np.abs(np.interp(base, at, keys) - sig[:, c]).max()))
        if worst <= tol:
            return rate
        rate += 5.0
    return PERSIST_RATE_MAX


def sample_streams(series, start, length, points):
    out = {}
    for name, cube in series.items():
        n = cube.shape[1]
        base = np.arange(n, dtype=np.float64)
        at = start + np.linspace(0.0, length, points)
        rows = np.stack([np.stack([np.interp(at, base, cube[p, :, c]) for c in range(cube.shape[2])], axis=1)
                         for p in range(cube.shape[0])])
        entry = {"width": int(rows.shape[2]), "particles": int(rows.shape[0]),
                 "min": rows.min(axis=0).tolist(), "max": rows.max(axis=0).tolist(), "mean": rows.mean(axis=0).tolist()}
        if float(np.ptp(rows.mean(axis=0), axis=0).max()) <= PERSIST_MOVE and float(np.ptp(rows, axis=1).max()) <= PERSIST_MOVE:
            flat = rows.mean(axis=0).mean(axis=0)
            entry = {"width": entry["width"], "particles": entry["particles"], "min": [flat.tolist()] * PERSIST_FLAT_POINTS,
                     "max": [flat.tolist()] * PERSIST_FLAT_POINTS, "mean": [flat.tolist()] * PERSIST_FLAT_POINTS}
        out[name] = entry
    return out


def modules_flat(em):
    for p in em.get("colorCurve") or []:
        if any(abs(p[k] - em["colorCurve"][0][k]) > 0.01 * max(1e-6, abs(em["colorCurve"][0][k]), 0.1) for k in ("r", "g", "b", "a")):
            return False
    for p in em.get("sizeCurve") or []:
        if any(abs(p[k] - 1.0) > 0.01 for k in ("x", "y", "z") if k in p):
            return False
    return True


def single_opening_burst(em):
    bursts = em.get("bursts") or []
    return len(bursts) == 1 and bursts[0]["time"] < BURST_WINDOW and not em.get("rate") and not em.get("loopPeriod")


def extend_persistent(exports, emitters, recorders, gated, seconds):
    need = []
    for em in emitters:
        r = recorders.get(em["name"])
        if em["persistent"] and r is not None and r.tracked and persistent_moving(r):
            need.append(em)
    if not need:
        return
    window = PERSIST_WINDOW_SECONDS
    print("playing %s again for %.0f seconds to read their moving curves over age" % (", ".join(em["name"] for em in need), window))
    grouped = {}
    for em in need:
        key = tuple(gated.get(em["name"], []))
        if key not in grouped:
            _, grouped[key] = play(exports, gate_values(key), window)
        rec = grouped[key].get(em["name"])
        if rec is None:
            continue
        grid, series = seconds_series(rec, window - 0.1)
        if not series:
            continue
        stacked = np.concatenate([c.mean(axis=0) for c in series.values()], axis=1)
        found = find_period(stacked)
        usable = len(grid) * DT
        if found and found["settle"] * DT <= 2.0 * found["lag"] * DT and modules_flat(em) and single_opening_burst(em):
            lag = found["lag"]
            start = math.ceil(found["settle"] / lag) * lag
            cycles = max(1, int(math.ceil(PERSIST_LOOP_MIN_SECONDS / (lag * DT))))
            while cycles > 1 and start + cycles * lag + 1 >= len(grid):
                cycles -= 1
            length = cycles * lag * DT
            if start + cycles * lag + 1 < len(grid):
                first = int(round(start))
                one = stacked[first:first + int(round(cycles * lag)) + 1]
                rate = curve_rate(one)
                points = int(round(length * rate)) + 1
                em["streams"] = dict(em["streams"], **sample_streams(series, start, cycles * lag, points))
                for name in series:
                    em["streams"][name]["rate"] = r4(rate)
                em["persistLoop"] = {"period": r4(found["lag"] * DT), "periods": cycles, "seconds": r4(length),
                                     "settle": r4(found["settle"] * DT)}
                em["streamSeconds"] = r4(length)
                em["incompleteStreams"] = []
                continue
        if found is None and float(np.ptp(stacked[len(grid) // 2:], axis=0).max()) <= PERSIST_MOVE:
            continue
        rate = curve_rate(stacked)
        points = int(round((len(grid) - 1) * DT * rate)) + 1
        em["streams"] = dict(em["streams"], **sample_streams(series, 0.0, len(grid) - 1, points))
        for name in series:
            em["streams"][name]["rate"] = r4(rate)
        em["persistSeconds"] = r4((len(grid) - 1) * DT)
        em["streamSeconds"] = r4((len(grid) - 1) * DT)
        em["incompleteStreams"] = []


def persistent_moving(r):
    for name, book in r.tracked.items():
        if stream_is_motion(name):
            continue
        for samples in book.values():
            if len(samples) < 8:
                continue
            vals = np.array([x[1] for x in samples], np.float64)
            if float(np.max(vals.max(axis=0) - vals.min(axis=0))) > PERSIST_MOVE:
                return True
    return False


def extend_streams(exports, emitters, recorders, gated, seconds):
    """Colour and Dynamic Parameter curves need particles that lived out their whole life. Where too few did in the
    replay, play the system again for longer, only to read those curves."""
    need = []
    for em in emitters:
        r = recorders.get(em["name"])
        if r is None or not r.tracked or em["persistent"] or em["lifetimeMax"] <= 0:
            continue
        counts = [s["particles"] for s in em["streams"].values()]
        if em["incompleteStreams"] or not counts or min(counts) < STREAM_MIN_PARTICLES:
            need.append(em)
    if not need:
        return
    longest = max(em["lifetimeMax"] for em in need)
    longer = min(STREAM_MAX_SECONDS, longest + 2.0)
    if any(em["incompleteStreams"] for em in need):
        longer = min(STREAM_MAX_SECONDS, max(longer, seconds + longest + 1.0))
    if longer <= seconds + 0.25:
        return
    print("playing %s again for %.0f seconds to read curves over age" % (", ".join(em["name"] for em in need), longer))
    grouped = {}
    for em in need:
        key = tuple(gated.get(em["name"], []))
        if key not in grouped:
            _, grouped[key] = play(exports, gate_values(key), longer)
        rec = grouped[key].get(em["name"])
        if rec is None:
            continue
        em["streams"] = stream_curves(rec)
        if MOTION_FIT:
            em["motion"] = motion_fit(rec)
        if rec.ribbon:
            em["ribbonPaths"] = ribbon_paths(rec, seconds) or em.get("ribbonPaths")
            em["ribbonCount"] = ribbon_count(rec)
        em["incompleteStreams"] = list(getattr(rec, "incomplete", []))
        em["streamSeconds"] = r4(longer)
