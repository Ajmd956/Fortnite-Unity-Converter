using UnityEngine;

/// <summary>
/// Plays particles recorded from the Unreal emitter, one by one, in Play mode. The Particle System keeps drawing them (material,
/// colour over life, custom data); this script places, sizes and turns them. Disable the component to see the approximated system.
/// </summary>
[RequireComponent(typeof(ParticleSystem))]
public class PorterParticleReplay : MonoBehaviour
{
    public float[] born, life, data;
    public int[] start;
    public float duration = 1f;
    public bool loop = true, mesh;
    public string rotationMode = "built";

    const int Stride = 10;
    ParticleSystem ps;
    ParticleSystem.Particle[] buffer;
    Vector3 baseSize, baseRotation;
    Color32 tint;
    float elapsed;

    static float Mid(ParticleSystem.MinMaxCurve c)
    {
        return c.mode == ParticleSystemCurveMode.TwoConstants ? (c.constantMin + c.constantMax) * 0.5f : c.constantMax;
    }

    void Start()
    {
        ps = GetComponent<ParticleSystem>();
        ps.Stop(false, ParticleSystemStopBehavior.StopEmittingAndClear);
        var main = ps.main;
        if (main.startSize3D) baseSize = new Vector3(Mid(main.startSizeX), Mid(main.startSizeY), Mid(main.startSizeZ));
        else baseSize = Vector3.one * Mid(main.startSize);
        tint = main.startColor.color;
        const float deg = Mathf.Rad2Deg;
        if (main.startRotation3D) baseRotation = new Vector3(Mid(main.startRotationX), Mid(main.startRotationY), Mid(main.startRotationZ)) * deg;
        else baseRotation = new Vector3(0f, 0f, Mid(main.startRotation) * deg);

        // everything that would move, resize or spawn particles is now this script's job
        main.startSize3D = true;
        main.startRotation3D = true;
        main.loop = true;
        main.startDelay = 0f;
        main.gravityModifier = 0f;
        main.simulationSpace = ParticleSystemSimulationSpace.Local;
        int overlap = 1;
        for (int i = 0; i < life.Length; i++) overlap = Mathf.Max(overlap, Mathf.CeilToInt(life[i] / Mathf.Max(0.05f, duration)) + 1);
        buffer = new ParticleSystem.Particle[born.Length * (loop ? overlap : 1)];
        main.maxParticles = buffer.Length;
        var emission = ps.emission; emission.enabled = false;
        var shape = ps.shape; shape.enabled = false;
        var velocity = ps.velocityOverLifetime; velocity.enabled = false;
        var limit = ps.limitVelocityOverLifetime; limit.enabled = false;
        var force = ps.forceOverLifetime; force.enabled = false;
        var noise = ps.noise; noise.enabled = false;
        var size = ps.sizeOverLifetime; size.enabled = false;
        if (rotationMode != "built") { var turn = ps.rotationOverLifetime; turn.enabled = false; }
        ps.Play(false);
    }

    void LateUpdate()
    {
        elapsed += ps.main.useUnscaledTime ? Time.unscaledDeltaTime : Time.deltaTime;
        float length = Mathf.Max(0.05f, duration);
        float local = loop ? Mathf.Repeat(elapsed, length) : elapsed;
        int count = 0;
        for (int i = 0; i < born.Length; i++)
        {
            // k counts loops back, so a particle that outlives its loop is still drawn
            for (int k = 0; count < buffer.Length; k++)
            {
                float age = local - born[i] + k * length;
                if (age >= life[i] || (loop && age > elapsed)) break;
                if (age >= 0f) buffer[count++] = Make(i, age);
                if (!loop) break;
            }
        }
        ps.SetParticles(buffer, count);
    }

    ParticleSystem.Particle Make(int i, float age)
    {
        int first = start[i], last = start[i + 1] - Stride;
        int a = first;
        while (a < last && data[a + Stride] <= age) a += Stride;
        int b = Mathf.Min(a + Stride, last);
        float span = data[b] - data[a];
        float f = span > 0f ? Mathf.Clamp01((age - data[a]) / span) : 0f;

        // Unreal (x, y, z) cm is Unity (x, z, y) m
        Vector3 pa = new Vector3(data[a + 1], data[a + 3], data[a + 2]) * 0.01f;
        Vector3 pb = new Vector3(data[b + 1], data[b + 3], data[b + 2]) * 0.01f;
        Vector3 s = new Vector3(Mathf.Lerp(data[a + 4], data[b + 4], f), Mathf.Lerp(data[a + 5], data[b + 5], f), Mathf.Lerp(data[a + 6], data[b + 6], f));
        if (mesh) s = new Vector3(s.x, s.z, s.y);

        Vector3 rotation = baseRotation;
        if (rotationMode == "sprite") rotation = new Vector3(0f, 0f, Mathf.LerpAngle(data[a + 9], data[b + 9], f));
        else if (rotationMode == "mesh")
            rotation = new Vector3(Mathf.LerpAngle(data[a + 7], data[b + 7], f), -Mathf.LerpAngle(data[a + 9], data[b + 9], f), Mathf.LerpAngle(data[a + 8], data[b + 8], f));

        var p = new ParticleSystem.Particle();
        p.position = Vector3.Lerp(pa, pb, f);
        p.velocity = span > 0f ? (pb - pa) / span : Vector3.zero;
        p.startSize3D = Vector3.Scale(baseSize, s);
        p.rotation3D = rotation;
        p.startColor = tint;
        p.randomSeed = (uint)(i + 1);
        p.startLifetime = life[i];
        p.remainingLifetime = Mathf.Max(0.001f, life[i] - age);
        return p;
    }
}
