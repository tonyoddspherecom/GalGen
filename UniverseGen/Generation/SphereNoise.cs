using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using V = System.Runtime.Intrinsics.Vector256<float>;
using I = System.Runtime.Intrinsics.Vector256<int>;

namespace UniverseGen.Generation;

/// <summary>
/// Noise over a sphere (or anywhere in space), eight points at a time. Only adds, multiplies and square roots, which
/// come out the same on every processor, so every server makes the same land. Compiled at full strength at once: the
/// first planet asked of a server would take several times as long otherwise.
/// </summary>
internal static class SphereNoise
{
    /// Scrambles a cell's coordinates.
    internal static I Hash(I x, I y, I z, int seed)
    {
        I h = (x * PX) ^ (y * PY) ^ (z * PZ) ^ Vector256.Create(seed);
        h *= 0x27d4eb2d;
        h ^= Vector256.ShiftRightLogical(h, 15);
        h *= 0x2c1b3c6d;
        return h ^ Vector256.ShiftRightLogical(h, 13);
    }

    private const int PX = 501125321, PY = 1136930381, PZ = 1720413743;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static V Mix(V a, V b, V t) => a + (b - a) * t;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static V Fade(V t) => t * t * t * (t * (t * 6f - Vector256.Create(15f)) + Vector256.Create(10f));

    /// A corner's gradient (one of the cube's eight diagonals) times the way to it, from its cell's x and y, already mixed, and z.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static V Corner(I xy, I z, V dx, V dy, V dz)
    {
        I h = (xy ^ z) * 0x27d4eb2d, sign = Vector256.Create(int.MinValue);
        // The top bits are the best mixed.
        return (dx.AsInt32() ^ (h & sign)).AsSingle()
             + (dy.AsInt32() ^ ((h << 1) & sign)).AsSingle()
             + (dz.AsInt32() ^ ((h << 2) & sign)).AsSingle();
    }

    /// Smooth noise from about -1 to 1, mostly within ±0.5, with features about one unit across.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static V Noise(V x, V y, V z, int seed) => NoiseFrom(I.Zero, I.Zero, I.Zero, x, y, z, seed);

    /// The same, counting from a place given in whole units: for places so far from the middle that a float has no room for the fraction.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static V NoiseFrom(I ox, I oy, I oz, V x, V y, V z, int seed)
    {
        V fx = Vector256.Floor(x), fy = Vector256.Floor(y), fz = Vector256.Floor(z), one = V.One;
        I ix = (Vector256.ConvertToInt32(fx) + ox) * PX, iy = (Vector256.ConvertToInt32(fy) + oy) * PY ^ Vector256.Create(seed), iz = (Vector256.ConvertToInt32(fz) + oz) * PZ;
        I jx = ix + Vector256.Create(PX), jy = (iy ^ Vector256.Create(seed)) + Vector256.Create(PY) ^ Vector256.Create(seed), jz = iz + Vector256.Create(PZ);
        I ii = ix ^ iy, ji = jx ^ iy, ij = ix ^ jy, jj = jx ^ jy;
        x -= fx; y -= fy; z -= fz;
        V x1 = x - one, y1 = y - one, z1 = z - one, u = Fade(x), v = Fade(y);
        V near = Mix(Mix(Corner(ii, iz, x, y, z), Corner(ji, iz, x1, y, z), u),
                     Mix(Corner(ij, iz, x, y1, z), Corner(jj, iz, x1, y1, z), u), v);
        V far = Mix(Mix(Corner(ii, jz, x, y, z1), Corner(ji, jz, x1, y, z1), u),
                    Mix(Corner(ij, jz, x, y1, z1), Corner(jj, jz, x1, y1, z1), u), v);
        return Mix(near, far, Fade(z));
    }

    /// <summary>Noise with finer and finer noise on top, each about half as strong: clouds, coasts, rolling hills.</summary>
    /// <param name="finest">Nothing finer than this frequency is added.</param>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static V Rolling(V x, V y, V z, float frequency, float finest, int seed, float roughness = .5f)
    {
        V sum = V.Zero;
        float amplitude = 1f;
        for (int octave = 0; octave == 0 || frequency <= finest; octave++, frequency *= 2.03f, amplitude *= roughness)
            sum += Noise(x * frequency, y * frequency, z * frequency, seed + octave * 7919) * amplitude;
        return sum;
    }

    /// Sharp crests with smooth valleys between, from 0 to about 1: rougher near the crests, as mountains are.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static V Ridged(V x, V y, V z, float frequency, float finest, int seed)
    {
        V sum = V.Zero, weight = V.One, one = V.One;
        float amplitude = .55f;
        for (int octave = 0; octave == 0 || frequency <= finest; octave++, frequency *= 2.03f, amplitude *= .5f)
        {
            V crest = one - Vector256.Abs(Noise(x * frequency, y * frequency, z * frequency, seed + octave * 7919)) * 1.9f;
            crest = Vector256.Max(crest, V.Zero);
            crest *= crest * weight;
            sum += crest * amplitude;
            weight = Vector256.Min(crest * 1.6f, one);
        }
        return sum;
    }
}
