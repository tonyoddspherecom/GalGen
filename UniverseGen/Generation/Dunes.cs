using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using V = System.Runtime.Intrinsics.Vector256<float>;

namespace UniverseGen.Generation;

/// <summary>
/// Sand dunes: long ridges, crescents, and stars with several arms where the wind keeps changing. They depend only on where a place is and how much sand there is,
/// so squares meet, and a dune is the same at every step that can show it.
///
/// Ridges are waves that travel with the wind. Each is made of many patches of straight waves, all lying a little differently, that overlap. What's added up is where in
/// its wave each patch is, not its height, so the ridges stay as high all along, and join and fork as real ones do.
/// </summary>
internal sealed class Dunes(WorldGenerator.World world)
{
    private readonly double _radius = world.RadiusKm * 1000.0;
    private readonly int _seed = world.Seed;

    /// Waves of one size. How far apart they are and how high, in metres; and whether they're long ones that lie along the wind.
    internal readonly record struct Wave(float Length, float Height, bool Along, int Salt);

    private static readonly Wave[] Waves =
    [
        new(1300, 62, false, 301), new(1500, 58, true, 302),
        new(190, 8.5f, false, 303), new(38, 1.3f, false, 304),
    ];

    /// Ridges that the wind has carved out of bare rock, sharp and all lying the same way.
    private static readonly Wave Carved = new(210, 11, true, 307);

    /// The furthest that a smallest wave's points may be apart, next to its length.
    internal const float Fewest = 5f;

    /// A patch of waves: its middle, in metres from the tile's; where in the wave it is there, from 0 to 1; which way they travel; which way their crests lie; and how strong they are there.
    internal readonly record struct Patch(Vector3 At, float Phase, Vector3 On, Vector3 Crest, float Strength);

    /// <summary>Finds how thick the dunes on a tile are.</summary>
    /// <param name="metres">How far apart the square's points are.</param>
    /// <param name="sand">How much sand there is at each point, from 0 to 1.</param>
    /// <param name="thick">Filled in, in metres.</param>
    public void Blow(Craters.Tile tile, double metres, float[] sand, float[] thick)
    {
        Array.Clear(thick);
        float most = 0f;
        foreach (float s in sand) most = Math.Max(most, s);
        if (most <= .02f) return;
        var patches = new List<Patch>();
        foreach (Wave wave in Waves)
            if (wave.Length >= metres * Fewest && most > .2f)
            {
                Find(tile, wave, patches);
                if (patches.Count > 0) Ridges(tile, wave, patches, sand, thick);
            }
        if (metres <= 30) Crescents(tile, sand, thick);
        if (metres <= 60 && most > .3f) Stars(tile, sand, thick);
    }

    /// <summary>Finds how high the ridges carved out of the rock stand, where there are any. Sand fills the ground between them.</summary>
    public void Carve(Craters.Tile tile, double metres, float[] sand, float[] high)
    {
        Array.Clear(high);
        if (Carved.Length < metres * Fewest) return;
        var patches = new List<Patch>();
        Find(tile, Carved, patches);
        if (patches.Count == 0) return;
        var bare = new float[Craters.Points];
        for (int i = 0; i < bare.Length; i++) bare[i] = Math.Max(1f - sand[i] * 8f, 0f);
        Ridges(tile, Carved, patches, bare, high);
    }

    /// Where rock is soft enough to be carved, from 0 to 1.
    internal float Soft(Vector3 up) => Math.Clamp(Noise(up, 20f, 316) * 7f, 0f, 1f);

    // ── wind ──────────────────────────────────────────────────────────────────

    /// Which way the wind mostly blows where the sine of the latitude is so much. Easterlies in the tropics, westerlies beyond them, from 30 degrees, and weaker easterlies again by the poles, from 60.
    /// The easterlies blow towards the equator too, and the westerlies towards the poles.
    internal static (float ToEast, float ToNorth) Prevailing(float sine)
    {
        float s = Math.Clamp(sine, -1f, 1f), c = MathF.Sqrt(1f - s * s), a = MathF.Abs(s);
        // Of three times and six times the latitude, from the equator.
        float cos3 = 4f * c * c * c - 3f * c, sin6 = 2f * (3f * a - 4f * a * a * a) * cos3;
        return (a < .5f ? -cos3 : a < .8660254f ? -sin6 : -.5f * sin6, s < 0f ? .6f * sin6 : -.6f * sin6);
    }

    /// The way the wind blows at a place, along the ground, and across that. It's where the wind mostly blows, as where rain falls, but not steady.
    private (Vector3 On, Vector3 Across) Wind(Vector3 up)
    {
        var (toEast, toNorth) = Prevailing(up.Y);
        Vector3 east = Vector3.Normalize(new Vector3(up.Z, 0f, -up.X) + new Vector3(1e-5f, 0f, 0f)), north = Vector3.Cross(up, east);
        Vector3 on = Vector3.Normalize(east * (toEast + 1.5f * Noise(up, 9f, 311)) + north * (toNorth + 1.5f * Noise(up, 9f, 312)));
        return (on, Vector3.Cross(up, on));
    }

    private float Noise(Vector3 up, float often, int salt) =>
        SphereNoise.Noise(Vector256.Create(up.X * often), Vector256.Create(up.Y * often), Vector256.Create(up.Z * often), _seed + salt)[0];

    /// How much of the sand is in long ridges along the wind, and how much in stars, from 0 to 1. The rest lies across the wind.
    internal (float Along, float Stars) Kinds(Vector3 up) =>
        (Math.Clamp((Noise(up, 16f, 313) + .02f) * 40f, 0f, 1f), Math.Clamp((Noise(up, 14f, 314) - .16f) * 9f, 0f, 1f));

    // ── finding them ──────────────────────────────────────────────────────────

    private static float Part(uint h, int from) => (h >> from & 1023) * (1f / 1024f);

    private static uint Mix(uint h)
    {
        h = (h ^ h >> 15) * 0x2c1b3c6du;
        h = (h ^ h >> 12) * 0x297a2d39u;
        return h ^ h >> 15;
    }

    /// Gives a place to every cell of so many metres that the ground goes through, if it's near enough to a tile: metres from the tile's middle, its direction from the planet's centre, and a number for it.
    internal static IEnumerable<(Vector3 At, Vector3 Up, uint Chance)> Places(Craters.Tile tile, double radius, double cell, double reach, int seed)
    {
        double far = tile.Far + reach, wide = far + cell;
        int x0 = (int)Math.Floor((tile.X - wide) / cell), x1 = (int)Math.Floor((tile.X + wide) / cell);
        int y0 = (int)Math.Floor((tile.Y - wide) / cell), y1 = (int)Math.Floor((tile.Y + wide) / cell);
        int z0 = (int)Math.Floor((tile.Z - wide) / cell), z1 = (int)Math.Floor((tile.Z + wide) / cell);
        double most = radius + cell * 1.5, least = radius - cell * 1.5;
        for (int z = z0; z <= z1; z++)
            for (int y = y0; y <= y1; y++)
            {
                double my = (y + .5) * cell, mz = (z + .5) * cell, yz = my * my + mz * mz;
                for (int x = x0; x <= x1; x++)
                {
                    double mx = (x + .5) * cell, m = mx * mx + yz;
                    if (m > most * most || m < least * least) continue;
                    uint h = (uint)SphereNoise.Hash(Vector256.Create(x), Vector256.Create(y), Vector256.Create(z), seed)[0], g = Mix(h);
                    double px = (x + (double)Part(h, 0)) * cell, py = (y + (double)Part(h, 10)) * cell, pz = (z + (double)Part(h, 20)) * cell;
                    double away = Math.Sqrt(px * px + py * py + pz * pz);
                    if (Math.Abs(away - radius) > cell * .5) continue;
                    double onto = radius / away;
                    var at = new Vector3((float)(px * onto - tile.X), (float)(py * onto - tile.Y), (float)(pz * onto - tile.Z));
                    if (at.Length() <= far) yield return (at, new Vector3((float)(px / away), (float)(py / away), (float)(pz / away)), g);
                }
            }
    }

    /// How far a patch reaches, in lengths of its waves: across the crests, and along them.
    private static (float Across, float Along) Reach(Wave wave) => (1.5f, wave.Along ? 6f : wave.Length > 1000 ? 3f : 2.6f);

    private void Find(Craters.Tile tile, Wave wave, List<Patch> patches)
    {
        patches.Clear();
        var (_, along) = Reach(wave);
        foreach (var (at, up, chance) in Places(tile, _radius, wave.Length * (wave.Along ? 1.75 : 1.35), wave.Length * along, _seed + wave.Salt))
        {
            var (inLines, inStars) = Kinds(up);
            float strength = wave == Carved ? Soft(up) : (wave.Length < 1000 ? 1f : wave.Along ? inLines : 1f - inLines) * (1f - inStars * (wave.Length < 1000 ? .5f : 1f));
            var (on, across) = Wind(up);
            float turned = (Part(chance, 10) - .5f) * (wave == Carved ? .1f : wave.Along ? .25f : .5f);
            (on, across) = (Vector3.Normalize(on + across * turned), Vector3.Normalize(across - on * turned));
            patches.Add(wave.Along ? new Patch(at, Part(chance, 0), across, on, strength) : new Patch(at, Part(chance, 0), on, across, strength));
        }
        bool any = false;
        foreach (Patch patch in patches) any |= patch.Strength > 0f;
        if (!any) patches.Clear();
    }

    // ── their shape ───────────────────────────────────────────────────────────

    /// The sine of so many turns, near enough, for a half turn either way.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static V Sine(V turns)
    {
        turns -= Vector256.Floor(turns + Vector256.Create(.5f));
        V y = turns * 8f - turns * Vector256.Abs(turns) * 16f;
        return y + (y * Vector256.Abs(y) - y) * .225f;
    }

    /// The angle of a direction in turns, from 0 to 1.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static V Turns(V sine, V cosine)
    {
        V s = Vector256.Abs(sine), c = Vector256.Abs(cosine), big = Vector256.Max(s, c), a = Vector256.Min(s, c) / Vector256.Max(big, Vector256.Create(1e-12f)), a2 = a * a;
        V turns = (((a2 * -.0464964749f + Vector256.Create(.15931422f)) * a2 - Vector256.Create(.327622764f)) * a2 * a + a) * .159154943f;
        turns = Vector256.ConditionalSelect(Vector256.GreaterThan(s, c), Vector256.Create(.25f) - turns, turns);
        turns = Vector256.ConditionalSelect(Vector256.LessThan(cosine, V.Zero), Vector256.Create(.5f) - turns, turns);
        return Vector256.ConditionalSelect(Vector256.LessThan(sine, V.Zero), V.One - turns, turns);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static V Clamp(V x) => Vector256.Min(Vector256.Max(x, V.Zero), V.One);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static V Smooth(V x) => x * x * (Vector256.Create(3f) - x * 2f);

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static void Ridges(Craters.Tile tile, Wave wave, List<Patch> patches, float[] sand, float[] thick)
    {
        var (across, along) = Reach(wave);
        float often = 1f / wave.Length, perAcross = often / across, perAlong = often / along;
        // Sand slips down the sheltered side at a slope of about 30 degrees.
        float slip = Math.Clamp(wave.Height / (.58f * wave.Length), .05f, .4f);
        for (int i = 0; i < Craters.Points; i += 8)
        {
            V supply = Vector256.Create(sand, i), gate = Smooth(Clamp((supply - Vector256.Create(.2f)) * 2f));
            if (Vector256.EqualsAll(gate, V.Zero)) continue;
            V x = Vector256.Create(tile.Dx, i), y = Vector256.Create(tile.Dy, i), z = Vector256.Create(tile.Dz, i);
            V sine = V.Zero, cosine = V.Zero, total = Vector256.Create(1e-6f), strength = V.Zero;
            foreach (Patch patch in patches)
            {
                V dx = x - Vector256.Create(patch.At.X), dy = y - Vector256.Create(patch.At.Y), dz = z - Vector256.Create(patch.At.Z);
                V on = dx * patch.On.X + dy * patch.On.Y + dz * patch.On.Z, side = (dx * patch.Crest.X + dy * patch.Crest.Y + dz * patch.Crest.Z) * perAlong, to = on * perAcross;
                V near = V.One - to * to - side * side;
                if (Vector256.LessThanOrEqualAll(near, V.Zero)) continue;
                near = Vector256.Max(near, V.Zero);
                near *= near * near;
                V turns = on * often + Vector256.Create(patch.Phase);
                sine += near * Sine(turns);
                cosine += near * Sine(turns + Vector256.Create(.25f));
                total += near;
                strength += near * patch.Strength;
            }
            V phase = Turns(sine, cosine), clear = Smooth(Clamp(Vector256.Sqrt(sine * sine + cosine * cosine) / total * 2.6f)), height;
            if (wave.Along)
            {
                // The same on both sides, with bare ground between them.
                V up = Clamp(V.One - Vector256.Abs(phase - Vector256.Create(.5f)) * 3.1f);
                height = up * (Vector256.Create(.45f) + up * .55f);
            }
            else
            {
                V up = phase * (1f / (1f - slip));
                height = Vector256.ConditionalSelect(Vector256.LessThan(up, V.One), up * (Vector256.Create(.35f) + up * (Vector256.Create(1.3f) - up * .65f)), (V.One - phase) * (1f / slip));
            }
            // Where there's less sand only the tops of them are left, further apart.
            V low = (V.One - gate) * .7f;
            height = Vector256.Max(height * clear - low, V.Zero) * gate * (strength / total) * wave.Height;
            // Long ridges of either kind take each other's place. Small ones ride on them.
            V there = Vector256.Create(thick, i);
            (wave.Length > 1000 ? Vector256.Max(there, height) : there + height).CopyTo(thick, i);
        }
    }

    /// Where there's little sand it gathers in crescents, which march downwind over bare ground with their horns ahead of them.
    private void Crescents(Craters.Tile tile, float[] sand, float[] thick)
    {
        bool some = false;
        foreach (float s in sand) some |= s is > .02f and < .5f;
        if (!some) return;
        const float biggest = 125f;
        foreach (var (at, up, chance) in Places(tile, _radius, 340, biggest * 2.6, _seed + 305))
        {
            // They travel in swarms.
            if (Part(chance, 0) > .35f + 1.6f * Noise(up, (float)(_radius / 9000), 315)) continue;
            float size = Part(chance, 10), half = 38f + (biggest - 38f) * size * size, tall = half * .2f;
            var (on, across) = Wind(up);
            for (int i = 0; i < Craters.Points; i++)
            {
                if (sand[i] is <= .02f or >= .5f) continue;
                var d = new Vector3(tile.Dx[i] - at.X, tile.Dy[i] - at.Y, tile.Dz[i] - at.Z);
                float v = Vector3.Dot(d, across) / half, wide = 1f - v * v;
                if (wide <= 0f) continue;
                float u = Vector3.Dot(d, on) / half - 1.1f * v * v + .4f, crest = tall * wide, height;
                if (u < 0f)
                {
                    float rise = 1f + u / (.15f + 1.5f * MathF.Sqrt(wide));
                    if (rise <= 0f) continue;
                    height = crest * rise * (.4f + rise * (1.2f - .6f * rise));
                }
                else height = crest - .58f * u * half;
                float there = Math.Clamp((sand[i] - .02f) * 12f, 0f, 1f) * Math.Clamp((.5f - sand[i]) * 6f, 0f, 1f);
                thick[i] = Math.Max(thick[i], height * there);
            }
        }
    }

    /// Where the wind comes from all sides in turn, sand piles up in the middle, with a ridge for each wind.
    private void Stars(Craters.Tile tile, float[] sand, float[] thick)
    {
        const float biggest = 1150f;
        foreach (var (at, up, chance) in Places(tile, _radius, 1500, biggest * 1.1, _seed + 306))
        {
            var (_, inStars) = Kinds(up);
            if (inStars <= 0f) continue;
            float size = (.4f + .6f * Part(chance, 0)) * biggest, tall = size * .13f * inStars;
            if (at.Length() > tile.Far + size) continue;
            var (on, across) = Wind(up);
            int arms = 3 + (int)(Part(chance, 10) * 2.99f);
            var way = new Vector3[arms];
            var side = new Vector3[arms];
            float[] length = new float[arms], bend = new float[arms];
            float turn = Part(chance, 20) * MathF.Tau;
            for (int k = 0; k < arms; k++)
            {
                uint h = Mix(chance + (uint)k * 7919u);
                float angle = turn + (k + (Part(h, 0) - .5f) * .6f) * MathF.Tau / arms, c = MathF.Cos(angle), s = MathF.Sin(angle);
                (way[k], side[k], length[k]) = (on * c + across * s, across * c - on * s, size * (.55f + .45f * Part(h, 10)));
                bend[k] = (Part(h, 20) - .5f) * .9f * length[k];
            }
            for (int i = 0; i < Craters.Points; i++)
            {
                if (sand[i] <= .3f) continue;
                var d = new Vector3(tile.Dx[i] - at.X, tile.Dy[i] - at.Y, tile.Dz[i] - at.Z);
                if (d.LengthSquared() > size * size * 1.05f) continue;
                float away = d.Length(), middle = 1f - away * away / (size * size), top = tall - away * .4f;
                for (int k = 0; k < arms; k++)
                {
                    float a = Vector3.Dot(d, way[k]) / length[k];
                    if (a is <= 0f or >= 1f) continue;
                    // Each arm gets lower outwards, and bends.
                    float b = MathF.Abs(Vector3.Dot(d, side[k]) + bend[k] * a * a), less = 1f - a, arm = tall * less * (.55f + .45f * less) - b * (.4f - .12f * a);
                    // The hollows where they join are rounded.
                    float mix = Math.Max(tall * .16f - MathF.Abs(top - arm), 0f);
                    top = Math.Max(top, arm) + mix * mix / (tall * .64f) * Math.Min(a * 4f, 1f);
                }
                // They stand on a broad heap.
                top = Math.Max(top, 0f) + (middle > 0f ? tall * .3f * middle * middle : 0f);
                if (top > 0f) thick[i] += top * Math.Clamp((sand[i] - .3f) * 3f, 0f, 1f);
            }
        }
    }
}
