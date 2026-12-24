using System; using System.Collections.Generic; using System.Globalization; using System.IO; using System.Linq; using System.Text;
using UnityEditor; using UnityEngine;
using PS = UnityEngine.ParticleSystem;

// Fix button: tries setting changes on a copy of the prefab, measures each, keeps only what gets closer to Unreal.
public class PorterParticleFix
{
    class T { public string name; public float t; public int alive; public float[] spread, size; public bool[] flat; }
    static readonly string[] Knobs = { "emission count", "lifetime", "start size", "speed", "shape scale", "gravity", "size X", "size Y", "size Z", "shape X", "shape Y", "shape Z", "velocity X", "velocity Y", "velocity Z" };
    static readonly float[] Steps = { 0.5f, 0.67f, 0.8f, 0.9f, 0.95f, 1.05f, 1.1f, 1.25f, 1.5f, 2f };

    static string Norm(string s) { return new string(s.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray()); }
    static float[] Nums(string s) { return s.Length == 0 ? null : s.Split(',').Select(v => float.Parse(v, CultureInfo.InvariantCulture)).ToArray(); }

    public static void Run()
    {
        var fixedLog = new StringBuilder(); var left = new StringBuilder(); var skipped = new StringBuilder();
        try
        {
            AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
            var lines = File.ReadAllLines("PorterFixTargets.txt");
            string path = lines[0];
            var sets = lines.Skip(1).Where(l => l.StartsWith("SET|")).Select(l => l.Split('|')).ToList();
            var targets = lines.Skip(1).Where(l => !l.StartsWith("SET|")).Select(l => l.Split('|')).Select(p => new T { name = Norm(p[0]), t = float.Parse(p[1], CultureInfo.InvariantCulture), alive = int.Parse(p[2]), spread = Nums(p[3]), size = Nums(p[4]) }).ToList();
            // An axis Unreal measured as 0 at every moment (a spline mesh the game stretches with a parameter the converter
            // cannot drive) keeps the converter's stand-in: fitting it to 0 would shrink the mesh away
            foreach (var group in targets.GroupBy(x => x.name))
            {
                var flat = new bool[3];
                for (int a = 0; a < 3; a++)
                    flat[a] = group.Any(x => x.size != null && a < x.size.Length) && group.All(x => x.size == null || a >= x.size.Length || Mathf.Abs(x.size[a]) < 0.0001f);
                foreach (var x in group) x.flat = flat;
                for (int a = 0; a < 3; a++)
                    if (flat[a]) skipped.AppendLine(group.First().name + ": size " + "XYZ"[a] + " is 0 in Unreal's replay, so it was left as the converter built it");
            }
            var go = (GameObject)PrefabUtility.InstantiatePrefab(AssetDatabase.LoadAssetAtPath<GameObject>(path));
            bool changed = false;
            AssetDatabase.DeleteAsset(path.Substring(0, path.Length - ".prefab".Length) + "_Fixed.prefab");
            foreach (var ps in go.GetComponentsInChildren<PS>(true))
            {
                var want = targets.Where(x => x.name == Norm(ps.name)).ToList();
                if (want.Count == 0 && ps.name.Contains("_Renderer")) continue; // a copy of another system, changed along with it
                // Values the report already knows are set directly, on the system and its renderer copies
                var family = go.GetComponentsInChildren<PS>(true).Where(c => c == ps || c.name.StartsWith(ps.name + "_Renderer")).ToList();
                foreach (var set in sets.Where(x => Norm(x[1]) == Norm(ps.name)))
                    foreach (var member in family)
                        if (Set(member, set[2], set[3])) { changed = true; if (member == ps) fixedLog.AppendLine(ps.name + ": " + set[2] + " set to " + set[3] + ", as in Unreal"); }
                if (want.Count == 0) { skipped.AppendLine(ps.name + ": no Unreal measurement for it"); continue; }
                if (RandomSize(ps))
                {
                    foreach (var w in want) w.size = null;
                    skipped.AppendLine(ps.name + ": sizes left as converted, because each particle has its own random size and the few alive at one moment cannot show what the size should be");
                }
                bool autoSeed = ps.useAutoRandomSeed; uint seed = ps.randomSeed; ps.useAutoRandomSeed = false;
                var best = Errors(ps, want);
                // Things no multiplier can change, because there is nothing there to multiply
                foreach (string made in Missing(ps, want, ref best))
                {
                    changed = true; fixedLog.AppendLine(ps.name + ": " + made);
                    foreach (var copy in family.Where(c => c != ps)) CopyMade(ps, copy);
                }
                var snap = new Snap(ps);
                var k = Knobs.Select(_ => 1f).ToArray();
                // coarse steps first, then smaller ones around what was found
                float fine = 1f;
                for (int pass = 0; pass < 7; pass++)
                {
                    bool moved = false;
                    for (int i = 0; i < k.Length; i++)
                    {
                        float keep = k[i], pick = keep;
                        // skip a setting that changes nothing on this system
                        k[i] = keep * 1.5f; snap.Apply(ps, k);
                        bool dead = Errors(ps, want).SequenceEqual(best);
                        k[i] = keep; snap.Apply(ps, k);
                        if (dead) continue;
                        foreach (float step in Steps)
                        {
                            k[i] = keep * Mathf.Pow(step, fine); snap.Apply(ps, k);
                            var e = Errors(ps, want);
                            // never trade a value that already matched for a better total
                            bool broke = e.Where((v, n) => best[n] <= 0.25f && v > 0.25f).Any();
                            if (!broke && e.Sum() < best.Sum() * 0.95f) { best = e; pick = k[i]; }
                        }
                        k[i] = pick; snap.Apply(ps, k);
                        if (pick != keep) moved = true;
                    }
                    if (!moved) { if (fine < 0.3f) break; fine *= 0.4f; }
                }
                foreach (var copy in family.Where(c => c != ps)) new Snap(copy).Apply(copy, k);
                // A size that is right at one moment and wrong at another needs a different curve, not a different number
                if (SizeCurve(ps, want, ref best))
                {
                    changed = true; fixedLog.AppendLine(ps.name + ": size over lifetime reshaped to follow Unreal");
                    foreach (var copy in family.Where(c => c != ps)) CopySize(ps, copy);
                }
                ps.randomSeed = seed; ps.useAutoRandomSeed = autoSeed;
                for (int i = 0; i < k.Length; i++)
                    if (k[i] != 1f) { changed = true; fixedLog.AppendLine(ps.name + ": " + Knobs[i] + " x" + k[i].ToString("0.###")); }
                int bad = best.Count(v => v > 0.25f);
                if (bad > 0) left.AppendLine(ps.name + ": " + bad + " of " + best.Count + " measurements still differ by more than 25% (" + Worst(want, best) + ")");
            }
            if (changed)
            {
                string output = path.Substring(0, path.Length - ".prefab".Length) + "_Fixed.prefab";
                PrefabUtility.SaveAsPrefabAsset(go, output);
                AssetDatabase.SaveAssets();
            }
            UnityEngine.Object.DestroyImmediate(go);
        }
        catch (Exception ex) { left.AppendLine("The fix stopped: " + ex.Message); }
        File.WriteAllText("PorterParticleFix.txt", "FIXED (in the _Fixed prefab; original unchanged)\n" + (fixedLog.Length > 0 ? fixedLog.ToString() : "nothing\n") + "\nSTILL DIFFERENT\n" + left + "\nSKIPPED\n" + skipped);
    }

    static bool RandomSize(PS ps)
    {
        var m = ps.main;
        return m.startSize3D ? Varies(m.startSizeX) || Varies(m.startSizeY) || Varies(m.startSizeZ) : Varies(m.startSize);
    }

    static bool Varies(PS.MinMaxCurve c)
    {
        return c.mode == ParticleSystemCurveMode.TwoConstants && Mathf.Abs(c.constantMax - c.constantMin) > 0.05f * Mathf.Abs(c.constantMax);
    }

    static bool Set(PS p, string what, string value)
    {
        var m = p.main;
        if (what == "simulation space")
        {
            var space = value == "local" ? ParticleSystemSimulationSpace.Local : ParticleSystemSimulationSpace.World;
            if (m.simulationSpace == space) return false;
            m.simulationSpace = space; return true;
        }
        if (what == "loop length")
        {
            float d = float.Parse(value, CultureInfo.InvariantCulture);
            if (!m.loop || d <= 0.01f || Mathf.Abs(m.duration - d) <= 0.1f * d) return false;
            p.Stop(false, ParticleSystemStopBehavior.StopEmittingAndClear);
            m.duration = d; return true;
        }
        return false;
    }

    // Kept only when the measurements get better
    static List<string> Missing(PS ps, List<T> want, ref List<float> best)
    {
        var made = new List<string>();
        var w = want.OrderByDescending(x => x.alive).First();
        var em = ps.emission; var shape = ps.shape; var main = ps.main;
        if (w.alive > 0 && em.rateOverTime.constantMax <= 0f && em.burstCount == 0)
        {
            bool was = em.enabled; int max = main.maxParticles;
            em.enabled = true; main.maxParticles = Mathf.Max(max, w.alive);
            em.SetBursts(new[] { new PS.Burst(0f, (short)Mathf.Min(w.alive, 32000)) });
            var e = Errors(ps, want);
            if (e.Sum() < best.Sum() * 0.95f) { best = e; made.Add("added a burst of " + w.alive + " particles (it emitted nothing)"); }
            else { em.SetBursts(new PS.Burst[0]); em.enabled = was; main.maxParticles = max; }
        }
        if (w.spread != null && !shape.enabled && main.startSpeed.constantMax == 0f && w.spread.Max() > 0.2f)
        {
            var type = shape.shapeType; var scale = shape.scale; var turn = shape.rotation; var move = shape.position;
            shape.enabled = true; shape.shapeType = ParticleSystemShapeType.Box; shape.rotation = Vector3.zero; shape.position = Vector3.zero;
            shape.scale = new Vector3(Mathf.Max(w.spread[0], 0.001f), Mathf.Max(w.spread[1], 0.001f), Mathf.Max(w.spread[2], 0.001f));
            var e = Errors(ps, want);
            if (e.Sum() < best.Sum() * 0.95f) { best = e; made.Add("added a box spawn area (every particle started at one point)"); }
            else { shape.enabled = false; shape.shapeType = type; shape.scale = scale; shape.rotation = turn; shape.position = move; }
        }
        return made;
    }

    static void CopyMade(PS from, PS to)
    {
        var a = from.emission; var b = to.emission;
        var bursts = new PS.Burst[a.burstCount]; a.GetBursts(bursts); b.enabled = a.enabled; b.SetBursts(bursts);
        var m = to.main; m.maxParticles = from.main.maxParticles;
        var s = from.shape; var t = to.shape;
        t.enabled = s.enabled; t.shapeType = s.shapeType; t.scale = s.scale; t.rotation = s.rotation; t.position = s.position;
    }

    // The average age (0 to 1) of the particles alive at a moment
    static float Age(PS ps, float time)
    {
        var buf = new PS.Particle[Mathf.Max(1, ps.main.maxParticles)];
        ps.Stop(false, ParticleSystemStopBehavior.StopEmittingAndClear);
        ps.randomSeed = 1;
        ps.Simulate(time, false, true);
        int n = ps.GetParticles(buf);
        float sum = 0f;
        for (int i = 0; i < n; i++) sum += 1f - buf[i].remainingLifetime / Mathf.Max(buf[i].startLifetime, 0.0001f);
        return n > 0 ? sum / n : -1f;
    }

    static bool SizeCurve(PS ps, List<T> want, ref List<float> best)
    {
        var points = new List<Vector4>(); // age, then the factor wanted on each axis
        var buf = new PS.Particle[Mathf.Max(1, ps.main.maxParticles)];
        foreach (var w in want)
        {
            if (w.size == null || w.size.Length == 0) continue;
            float age = Age(ps, w.t);
            if (age < 0f) continue;
            int n = ps.GetParticles(buf);
            Vector3 got = Vector3.zero;
            for (int i = 0; i < n; i++) got += buf[i].GetCurrentSize3D(ps);
            got /= n;
            var f = new Vector4(age, 1f, 1f, 1f);
            for (int a = 0; a < 3; a++)
                if (a < w.size.Length && !w.flat[a] && got[a] > 0.0001f) f[a + 1] = Mathf.Clamp(w.size[a] / got[a], 0.2f, 5f);
            points.Add(f);
        }
        ps.Stop(false, ParticleSystemStopBehavior.StopEmittingAndClear);
        points = points.OrderBy(p => p.x).ToList();
        if (points.Count < 2 || points[points.Count - 1].x - points[0].x < 0.1f) return false;

        var sol = ps.sizeOverLifetime;
        bool was = sol.enabled, separate = was && sol.separateAxes;
        var old = new[] { sol.x, sol.y, sol.z };
        var one = sol.size;
        sol.enabled = true;
        if (separate) { sol.x = Shaped(old[0], points, 1, 1); sol.y = Shaped(old[1], points, 2, 2); sol.z = Shaped(old[2], points, 3, 3); }
        else sol.size = Shaped(was ? one : new PS.MinMaxCurve(1f), points, 1, ps.main.startSize3D ? 3 : 1);
        var e = Errors(ps, want);
        bool broke = false;
        for (int i = 0; i < e.Count; i++) if (best[i] <= 0.25f && e[i] > 0.25f) broke = true;
        if (!broke && e.Sum() < best.Sum() * 0.95f) { best = e; return true; }
        if (separate) { sol.x = old[0]; sol.y = old[1]; sol.z = old[2]; } else sol.size = one;
        sol.enabled = was;
        return false;
    }

    // The old curve times the factor at each age, for the factor columns first..last
    static PS.MinMaxCurve Shaped(PS.MinMaxCurve old, List<Vector4> points, int first, int last)
    {
        var keys = new Keyframe[17];
        float peak = 0.0001f;
        for (int i = 0; i < keys.Length; i++)
        {
            float age = i / 16f;
            int hi = points.FindIndex(p => p.x >= age);
            Vector4 at = hi < 0 ? points[points.Count - 1] : hi == 0 ? points[0] : Vector4.Lerp(points[hi - 1], points[hi], Mathf.InverseLerp(points[hi - 1].x, points[hi].x, age));
            float factor = 0f;
            for (int c = first; c <= last; c++) factor += at[c];
            float value = old.Evaluate(age, 0.5f) * factor / (last - first + 1);
            keys[i] = new Keyframe(age, value);
            peak = Mathf.Max(peak, value);
        }
        for (int i = 0; i < keys.Length; i++) keys[i].value /= peak;
        return new PS.MinMaxCurve(peak, new AnimationCurve(keys));
    }

    static void CopySize(PS from, PS to)
    {
        var a = from.sizeOverLifetime; var b = to.sizeOverLifetime;
        b.enabled = a.enabled; b.separateAxes = a.separateAxes;
        if (a.separateAxes) { b.x = a.x; b.y = a.y; b.z = a.z; } else b.size = a.size;
    }

    // Names the measurements that are furthest off, in the order Errors adds them
    static string Worst(List<T> want, List<float> errors)
    {
        var names = new List<string>();
        foreach (var w in want)
        {
            string at = " at " + w.t.ToString("0.##", CultureInfo.InvariantCulture) + " s";
            names.Add("particle count" + at);
            for (int a = 0; a < 3; a++)
            {
                if (w.spread != null) names.Add("spread " + "XYZ"[a] + at);
                if (w.size != null && a < w.size.Length) names.Add("size " + "XYZ"[a] + at);
            }
        }
        return string.Join(", ", errors.Select((v, i) => new KeyValuePair<float, string>(v, names[i])).Where(x => x.Key > 0.25f).OrderByDescending(x => x.Key).Take(3).Select(x => x.Value).ToArray());
    }

    static List<float> Errors(PS ps, List<T> want)
    {
        var errors = new List<float>();
        var buf = new PS.Particle[Mathf.Max(1, ps.main.maxParticles)];
        const int Seeds = 8;
        foreach (var w in want)
        {
            float alive = 0f; Vector3 spread = Vector3.zero, mean = Vector3.zero; int filled = 0;
            for (uint seed = 1; seed <= Seeds; seed++)
            {
                ps.Stop(false, ParticleSystemStopBehavior.StopEmittingAndClear);
                ps.randomSeed = seed;
                ps.Simulate(w.t, false, true);
                int n = ps.GetParticles(buf);
                alive += n;
                if (n == 0) continue;
                Vector3 lo = buf[0].position, hi = lo, size = Vector3.zero;
                for (int i = 0; i < n; i++) { lo = Vector3.Min(lo, buf[i].position); hi = Vector3.Max(hi, buf[i].position); size += buf[i].GetCurrentSize3D(ps); }
                spread += hi - lo; mean += size / n; filled++;
            }
            if (filled > 0) { spread /= filled; mean /= filled; }
            errors.Add(Mathf.Abs(alive / Seeds - w.alive) / Mathf.Max(w.alive, 2f));
            for (int a = 0; a < 3; a++)
            {
                if (w.spread != null) errors.Add(Mathf.Abs(spread[a] - w.spread[a]) / Mathf.Max(w.spread[a], 0.2f));
                if (w.size != null && a < w.size.Length) errors.Add(w.flat[a] ? 0f : Mathf.Abs(mean[a] - w.size[a]) / Mathf.Max(w.size[a], 0.02f));
            }
        }
        ps.Stop(false, ParticleSystemStopBehavior.StopEmittingAndClear);
        return errors;
    }

    static PS.MinMaxCurve X(PS.MinMaxCurve c, float f) { c.constant *= f; if (c.mode == ParticleSystemCurveMode.TwoConstants) c.constantMin *= f; if (c.mode == ParticleSystemCurveMode.Curve || c.mode == ParticleSystemCurveMode.TwoCurves) c.curveMultiplier *= f; return c; }

    class Snap
    {
        int max; bool threeD; PS.MinMaxCurve rate, life, size, sx, sy, sz, speed, vx, vy, vz, grav; Vector3 shape; PS.Burst[] bursts;
        public Snap(PS p)
        {
            var m = p.main; var em = p.emission; var v = p.velocityOverLifetime;
            max = m.maxParticles; threeD = m.startSize3D; rate = em.rateOverTime; life = m.startLifetime; size = m.startSize; sx = m.startSizeX; sy = m.startSizeY; sz = m.startSizeZ; speed = m.startSpeed;
            vx = v.x; vy = v.y; vz = v.z; grav = m.gravityModifier; shape = p.shape.scale; bursts = new PS.Burst[em.burstCount]; em.GetBursts(bursts);
        }
        public void Apply(PS p, float[] k)
        {
            var m = p.main; var em = p.emission; var v = p.velocityOverLifetime; var s = p.shape;
            m.maxParticles = Mathf.CeilToInt(max * Mathf.Max(1f, k[0] * Mathf.Max(1f, k[1])));
            em.rateOverTime = X(rate, k[0]);
            em.SetBursts(bursts.Select(b => { b.count = X(b.count, k[0]); return b; }).ToArray());
            m.startLifetime = X(life, k[1]);
            // one size becomes three only when an axis has to differ from the others
            bool split = threeD || k[6] != 1f || k[7] != 1f || k[8] != 1f;
            m.startSize3D = split;
            if (split) { m.startSizeX = X(threeD ? sx : size, k[2] * k[6]); m.startSizeY = X(threeD ? sy : size, k[2] * k[7]); m.startSizeZ = X(threeD ? sz : size, k[2] * k[8]); } else m.startSize = X(size, k[2]);
            m.startSpeed = X(speed, k[3]);
            if (v.enabled) { v.x = X(vx, k[3] * k[12]); v.y = X(vy, k[3] * k[13]); v.z = X(vz, k[3] * k[14]); }
            s.scale = Vector3.Scale(shape, new Vector3(k[9], k[10], k[11])) * k[4];
            m.gravityModifier = X(grav, k[5]);
        }
    }
}
