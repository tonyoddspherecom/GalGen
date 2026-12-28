using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using UniverseGen.Models;
using V = System.Runtime.Intrinsics.Vector256<float>;

namespace UniverseGen.Generation;

/// <summary>
/// Makes the cloud tops of gas and ice giants: bands blown east and west by turns, ragged where they rub together, with
/// great oval storms turning between them. What the clouds are of goes by how cold it is.
///
/// Heights are above and below the level where the upper clouds give way to what's under them, so the kind of cloud
/// says which side of it a place is on.
/// </summary>
internal sealed class CloudGenerator
{
    private readonly int _seed;
    private readonly bool _icy;
    private readonly GroundType _upper, _lower;
    private readonly float _bands;          // how many there are, about, in half the planet
    private readonly float _contrast, _turbulence;
    private readonly float _relief;         // metres
    private readonly Storm[] _storms;

    /// Where a storm is, the ways east and north from it, its size in radii, how far it turns what's round it, and how high it stands.
    private readonly record struct Storm(float X, float Y, float Z, float EastX, float EastZ, float NorthX, float NorthY, float NorthZ, float Size, float Turn, float Height);

    public CloudGenerator(StarSystemBody planet, ulong seed)
    {
        ulong rng = seed;
        float Between(float low, float high) => low + (high - low) * ((WorldGenerator.Next(ref rng) >> 40) / (float)(1 << 24));
        _seed = (int)WorldGenerator.Next(ref rng);
        _icy = planet.Type == BodyType.IceGiant;
        // The temperature we have is what it's like far down. The cloud tops only have the star's warmth.
        float top = StarSystemGenerator.WithoutGreenhouse(planet.TemperatureK, planet.Atmosphere);
        (_upper, _lower) = top switch
        {
            > 900f => (GroundType.MineralCloud, GroundType.HotGas),
            > 350f => (GroundType.Haze, GroundType.ClearGas),
            > 150f => (GroundType.WaterCloud, GroundType.ClearGas),
            _ => _icy ? (GroundType.MethaneCloud, GroundType.ClearGas) : (GroundType.AmmoniaCloud, GroundType.SulphideCloud),
        };
        _bands = _icy ? Between(1.6f, 3f) : Between(4f, 9f);
        _contrast = _icy ? Between(.15f, .4f) : Between(.45f, 1f);
        _turbulence = _icy ? Between(.2f, .5f) : Between(.5f, 1f);
        _relief = 14_000f;
        _storms = new Storm[_icy ? (int)Between(0f, 3.99f) : (int)Between(3f, 12f)];
        for (int i = 0; i < _storms.Length; i++)
        {
            // One great one, and the rest a good deal smaller. None near the poles, where they'd be round, not oval.
            float size = i == 0 ? Between(.07f, .17f) : Between(.02f, .06f), y = Between(-.75f, .75f);
            float ex = Between(-1f, 1f), ez = Between(-1f, 1f), l = Math.Max(MathF.Sqrt(ex * ex + ez * ez), .01f), r = MathF.Sqrt(1f - y * y);
            float x = ex / l * r, z = ez / l * r;
            (ex, ez) = (z / r, -x / r);
            // North is the storm's own direction crossed with east.
            _storms[i] = new Storm(x, y, z, ex, ez, y * ez, z * ex - x * ez, -y * ex, size, Between(.7f, 1.6f) * (y > 0f ? 1f : -1f), Between(.35f, 1f));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public PlanetSurface Surface(int size)
    {
        var heights = new short[PlanetSurface.Faces * size * size];
        var ground = new GroundType[heights.Length];
        var row = new SphereRow(size);
        float finest = SphereRow.Finest(size);
        Span<float> height = stackalloc float[8], storm = stackalloc float[8];
        for (int face = 0; face < PlanetSurface.Faces; face++)
            for (int j = 0; j < size; j++)
            {
                row.Place(face, j);
                for (int i = 0; i < size; i += 8)
                {
                    V inside = At(row.X[i / 8], row.Y[i / 8], row.Z[i / 8], finest, out V h);
                    h.CopyTo(height);
                    inside.CopyTo(storm);
                    for (int k = 0; k < 8 && i + k < size; k++)
                    {
                        int at = (face * size + j) * size + i + k;
                        heights[at] = (short)MathF.Floor(Math.Clamp(height[k], short.MinValue, short.MaxValue));
                        // The great storms of cold giants are stained by sunlight; the rest are the colour of the clouds they bring up.
                        ground[at] = storm[k] > .3f && _upper == GroundType.AmmoniaCloud ? GroundType.StormCloud : heights[at] >= 0 ? _upper : _lower;
                    }
                }
            }
        return new PlanetSurface(size, SeaType.None, RockType.None, 0f, heights, ground);
    }

    /// Gives how far inside a storm each of eight places is, 0 being outside, and the height of the clouds there.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private V At(V x, V y, V z, float finest, out V height)
    {
        V one = V.One, zero = V.Zero, storm = zero, lift = zero;
        foreach (Storm s in _storms)
        {
            V facing = x * s.X + y * s.Y + z * s.Z;
            V east = (x * s.EastX + z * s.EastZ) * (1f / (1.9f * s.Size)), north = (x * s.NorthX + y * s.NorthY + z * s.NorthZ) * (1f / s.Size);
            V d2 = east * east + north * north;
            V near = Vector256.Max(one - d2 * .2f, zero) & Vector256.GreaterThan(facing, zero);
            if (Vector256.EqualsAll(near, zero)) continue;
            // Winds what's there round the middle: t is the tangent of half the angle.
            V t = near * near * s.Turn, scale = one / (one + t * t), cos = (one - t * t) * scale, sin = t * 2f * scale;
            V de = (east * cos - north * sin - east) * (1.9f * s.Size), dn = (east * sin + north * cos - north) * s.Size;
            x += de * s.EastX + dn * s.NorthX;
            y += dn * s.NorthY;
            z += de * s.EastZ + dn * s.NorthZ;
            V within = Vector256.Max(one - d2, zero);
            storm = Vector256.Max(storm, within * (s.Size > .065f ? 1f : 0f));
            lift += within * s.Height;
        }

        // The winds draw everything out along the bands, some faster than others.
        V half = Vector256.Create(.5f);
        V wind = SphereNoise.Noise(y * (_bands * 1.3f), half, half, _seed + 1) * .8f, w2 = one / (one + wind * wind);
        V c = (one - wind * wind) * w2, sn = wind * 2f * w2, wx = x * c + z * sn, wz = z * c - x * sn;
        V swirl = SphereNoise.Rolling(wx * .55f, y * 2.4f, wz * .55f, 3.5f, finest, _seed + 11);
        V curl = SphereNoise.Rolling(wx + swirl * .22f, y * 2.2f + swirl * .3f, wz - swirl * .22f, 4.5f, finest, _seed + 21, .58f);

        V latitude = y + (swirl * .035f + curl * .025f) * _turbulence;
        V bands = SphereNoise.Noise(latitude * _bands, half, half, _seed + 31) * 1.3f
                + SphereNoise.Noise(latitude * (_bands * 2.3f), half, half, _seed + 32) * .8f
                + SphereNoise.Noise(latitude * (_bands * 5.7f), half, half, _seed + 33) * .35f;
        // By the poles the bands give way to a jumble of small storms.
        V polar = Vector256.Min(Vector256.Max((Vector256.Abs(y) - Vector256.Create(.72f)) * 4.5f, zero), one);
        V shape = bands * (one - polar * .8f) * _contrast + curl * (_turbulence * .28f) + polar * curl * .3f - polar * .15f;
        height = (shape + lift * (_icy ? .3f : .45f) * _contrast) * _relief;
        // An ice giant is clear most of the way, with a few streaks of white.
        if (_icy) height = (shape - Vector256.Create(.24f) + lift * .5f) * _relief;
        return storm;
    }
}
