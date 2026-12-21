using System; using System.Collections.Generic; using System.Globalization; using System.IO; using System.Linq; using System.Text;
using UnityEditor; using UnityEngine;
using PS = UnityEngine.ParticleSystem;

// Fix button: tries setting changes on a copy of the prefab, measures each, keeps only what gets closer to Unreal.
public class PorterParticleFix
{
    class T { public string name; public float t; public int alive; public float[] spread, size; }
    static readonly string[] Knobs = { "emission count", "lifetime", "start size", "speed", "shape scale", "gravity" };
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
            var targets = lines.Skip(1).Select(l => l.Split('|')).Select(p => new T { name = Norm(p[0]), t = float.Parse(p[1], CultureInfo.InvariantCulture), alive = int.Parse(p[2]), spread = Nums(p[3]), size = Nums(p[4]) }).ToList();
            var go = (GameObject)PrefabUtility.InstantiatePrefab(AssetDatabase.LoadAssetAtPath<GameObject>(path));
            bool changed = false;
            AssetDatabase.DeleteAsset(path.Substring(0, path.Length - ".prefab".Length) + "_Fixed.prefab");
            foreach (var ps in go.GetComponentsInChildren<PS>(true))
            {
                var want = targets.Where(x => x.name == Norm(ps.name)).ToList();
                if (want.Count == 0 && ps.name.Contains("_Renderer")) continue; // a copy of another system, changed along with it
                if (want.Count == 0) { skipped.AppendLine(ps.name + ": no Unreal measurement for it"); continue; }
                bool autoSeed = ps.useAutoRandomSeed; uint seed = ps.randomSeed; ps.useAutoRandomSeed = false;
                var snap = new Snap(ps);
                var k = Knobs.Select(_ => 1f).ToArray();
                var best = Errors(ps, want);
                for (int pass = 0; pass < 4; pass++)
                {
                    bool moved = false;
                    for (int i = 0; i < k.Length; i++)
                    {
                        float keep = k[i], pick = keep;
                        foreach (float step in Steps)
                        {
                            k[i] = keep * step; snap.Apply(ps, k);
                            var e = Errors(ps, want);
                            // never trade a value that already matched for a better total
                            bool broke = e.Where((v, n) => best[n] <= 0.25f && v > 0.25f).Any();
                            if (!broke && e.Sum() < best.Sum() * 0.95f) { best = e; pick = k[i]; }
                        }
                        k[i] = pick; snap.Apply(ps, k);
                        if (pick != keep) moved = true;
                    }
                    if (!moved) break;
                }
                ps.randomSeed = seed; ps.useAutoRandomSeed = autoSeed;
                foreach (var copy in go.GetComponentsInChildren<PS>(true).Where(c => c.name.StartsWith(ps.name + "_Renderer")))
                    new Snap(copy).Apply(copy, k);
                for (int i = 0; i < k.Length; i++)
                    if (k[i] != 1f) { changed = true; fixedLog.AppendLine(ps.name + ": " + Knobs[i] + " x" + k[i].ToString("0.###")); }
                int bad = best.Count(v => v > 0.25f);
                if (bad > 0) left.AppendLine(ps.name + ": " + bad + " of " + best.Count + " measurements still differ by more than 25%");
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
                if (w.size != null && a < w.size.Length) errors.Add(Mathf.Abs(mean[a] - w.size[a]) / Mathf.Max(w.size[a], 0.02f));
            }
        }
        ps.Stop(false, ParticleSystemStopBehavior.StopEmittingAndClear);
        return errors;
    }

    static PS.MinMaxCurve X(PS.MinMaxCurve c, float f) { c.constant *= f; if (c.mode == ParticleSystemCurveMode.TwoConstants) c.constantMin *= f; if (c.mode == ParticleSystemCurveMode.Curve || c.mode == ParticleSystemCurveMode.TwoCurves) c.curveMultiplier *= f; return c; }

    class Snap
    {
        int max; PS.MinMaxCurve rate, life, size, sx, sy, sz, speed, vx, vy, vz, grav; Vector3 shape; PS.Burst[] bursts;
        public Snap(PS p)
        {
            var m = p.main; var em = p.emission; var v = p.velocityOverLifetime;
            max = m.maxParticles; rate = em.rateOverTime; life = m.startLifetime; size = m.startSize; sx = m.startSizeX; sy = m.startSizeY; sz = m.startSizeZ; speed = m.startSpeed;
            vx = v.x; vy = v.y; vz = v.z; grav = m.gravityModifier; shape = p.shape.scale; bursts = new PS.Burst[em.burstCount]; em.GetBursts(bursts);
        }
        public void Apply(PS p, float[] k)
        {
            var m = p.main; var em = p.emission; var v = p.velocityOverLifetime; var s = p.shape;
            m.maxParticles = Mathf.CeilToInt(max * Mathf.Max(1f, k[0] * Mathf.Max(1f, k[1])));
            em.rateOverTime = X(rate, k[0]);
            em.SetBursts(bursts.Select(b => { b.count = X(b.count, k[0]); return b; }).ToArray());
            m.startLifetime = X(life, k[1]);
            if (m.startSize3D) { m.startSizeX = X(sx, k[2]); m.startSizeY = X(sy, k[2]); m.startSizeZ = X(sz, k[2]); } else m.startSize = X(size, k[2]);
            m.startSpeed = X(speed, k[3]);
            if (v.enabled) { v.x = X(vx, k[3]); v.y = X(vy, k[3]); v.z = X(vz, k[3]); }
            s.scale = shape * k[4];
            m.gravityModifier = X(grav, k[5]);
        }
    }
}
