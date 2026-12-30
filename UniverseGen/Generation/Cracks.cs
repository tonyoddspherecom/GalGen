using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using V = System.Runtime.Intrinsics.Vector256<float>;

namespace UniverseGen.Generation;

/// <summary>
/// What a crust of ice does as it's pulled about: long cracks, most with a ridge pushed up along each side; belts of ridges and grooves side by side;
/// and plains where fresh ice has welled up and split into many-sided plates. All depend only on where a place is, so squares meet, and smaller squares
/// can take a bigger one's off its ground and put them back sharper, as they do with <see cref="Craters"/>.
/// </summary>
internal sealed class Cracks(WorldGenerator.World world)
{
    private readonly double _radius = world.RadiusKm * 1000.0;
    private readonly int _seed = world.Seed;
    /// How cracked it is, from 0 to 1.
    private readonly float _amount = world.Cracking;

    /// How long cracks are next to how wide, and how much shorter each size is than the last.
    private const double Thin = 500, Shorter = .4;

    /// Belts of grooves. The widest are what's seen from far off, and have the smaller ones on them.
    private static readonly Dunes.Wave[] Grooves = [new(7000, 260, true, 401), new(1500, 70, true, 402), new(300, 11, true, 403)];

    /// <summary>Adds them to the heights of a tile, and marks where dark ice has come up.</summary>
    /// <param name="metres">How far apart the square's points are, which decides how small they get.</param>
    public void Open(Craters.Tile tile, double metres)
    {
        float[] fresh = Fresh(tile);
        Belts(tile, metres, fresh);
        // Plates of fresh ice some tens of kilometres across, and everywhere small ones, as the ground shrinks in the cold of each night or winter.
        if (metres < 700 && fresh.Max() > 0f) Plates(tile, 24_000, 411, 900, 70, fresh);
        if (metres < 1.5) Plates(tile, 26, 412, 2.4f, .5f, null);
        Lines(tile, metres);
    }

    /// How far each point is into a plain of fresh ice, from 0 to 1.
    private float[] Fresh(Craters.Tile tile)
    {
        var fresh = new float[Craters.Points];
        float often = (float)(1 / _radius);
        V x = Vector256.Create((float)(tile.X / _radius)), y = Vector256.Create((float)(tile.Y / _radius)), z = Vector256.Create((float)(tile.Z / _radius));
        for (int i = 0; i < Craters.Points; i += 8)
            world.Fresh(Vector256.Create(tile.Dx, i) * often + x, Vector256.Create(tile.Dy, i) * often + y, Vector256.Create(tile.Dz, i) * often + z).CopyTo(fresh, i);
        return fresh;
    }

    private static float Part(uint h, int from) => (h >> from & 1023) * (1f / 1024f);

    /// A direction along the ground at a place that's the nearest to one in space.
    private static Vector3 Along(Vector3 up, uint chance)
    {
        var way = new Vector3(Part(chance, 0) - .5f, Part(chance, 10) - .5f, Part(chance, 20) - .5f);
        way -= up * Vector3.Dot(way, up);
        return way.LengthSquared() > 1e-4f ? Vector3.Normalize(way) : Vector3.Normalize(Vector3.Cross(up, MathF.Abs(up.Y) < .8f ? Vector3.UnitY : Vector3.UnitX));
    }

    // ── belts of grooves ──────────────────────────────────────────────────────

    private void Belts(Craters.Tile tile, double metres, float[] fresh)
    {
        // The crust is in blocks. Some were stretched, each its own way.
        double block = Math.Min(260_000, _radius * .45);
        List<(Vector3 At, Vector3 Up, uint Chance)>? blocks = null;
        foreach (Dunes.Wave wave in Grooves)
        {
            if (wave.Length < metres * Dunes.Fewest) continue;
            blocks ??= [.. Dunes.Places(tile, _radius, block, block * 2.5, _seed + 400)];
            var patches = new List<Dunes.Patch>();
            bool any = false;
            foreach (var (at, up, chance) in Dunes.Places(tile, _radius, wave.Length * 1.75, wave.Length * 6, _seed + wave.Salt))
            {
                (Vector3 At, Vector3 Up, uint Chance) mine = default;
                float nearest = float.MaxValue;
                foreach (var one in blocks)
                    if (Vector3.DistanceSquared(one.At, at) is var d && d < nearest) (nearest, mine) = (d, one);
                float strength = nearest < float.MaxValue && Part(mine.Chance, 3) < .15f + .4f * _amount ? .55f + .45f * Part(mine.Chance, 13) : 0f;
                any |= strength > 0f;
                // One way for all of a block, laid along the ground wherever it is.
                Vector3 way = nearest < float.MaxValue ? Along(mine.Up, mine.Chance * 2654435761u) : Along(up, chance), along = Vector3.Normalize(way - up * Vector3.Dot(way, up)), across = Vector3.Cross(up, along);
                float turned = (Part(chance, 10) - .5f) * .16f;
                patches.Add(new(at, Part(chance, 0), Vector3.Normalize(across - along * turned), Vector3.Normalize(along + across * turned), strength));
            }
            if (!any) continue;
            // Fresh ice has drowned them.
            var stretched = new float[Craters.Points];
            for (int i = 0; i < stretched.Length; i++) stretched[i] = 1f - fresh[i];
            Dunes.Ridges(tile, wave, patches, stretched, tile.Height);
        }
    }

    // ── plates ────────────────────────────────────────────────────────────────

    /// Cuts the ground into plates, each what's nearest to its middle, with a trough between them.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal void Plates(Craters.Tile tile, float size, int salt, float width, float depth, float[]? where)
    {
        Vector3[] middles = [.. Dunes.Places(tile, _radius, size, size * 3, _seed + salt).Select(p => p.At)];
        if (middles.Length < 2) return;
        for (int i = 0; i < Craters.Points; i += 8)
        {
            V much = where == null ? V.One : Vector256.Create(where, i);
            if (Vector256.EqualsAll(much, V.Zero)) continue;
            V x = Vector256.Create(tile.Dx, i), y = Vector256.Create(tile.Dy, i), z = Vector256.Create(tile.Dz, i);
            V near = Vector256.Create(1e30f), nx = V.Zero, ny = V.Zero, nz = V.Zero;
            foreach (Vector3 p in middles)
            {
                V dx = x - Vector256.Create(p.X), dy = y - Vector256.Create(p.Y), dz = z - Vector256.Create(p.Z), d = dx * dx + dy * dy + dz * dz, closer = Vector256.LessThan(d, near);
                near = Vector256.Min(near, d);
                (nx, ny, nz) = (Vector256.ConditionalSelect(closer, Vector256.Create(p.X), nx), Vector256.ConditionalSelect(closer, Vector256.Create(p.Y), ny), Vector256.ConditionalSelect(closer, Vector256.Create(p.Z), nz));
            }
            // How far it is to the nearest place that's as near to another.
            V edge = Vector256.Create(1e30f);
            foreach (Vector3 p in middles)
            {
                V dx = x - Vector256.Create(p.X), dy = y - Vector256.Create(p.Y), dz = z - Vector256.Create(p.Z), d = dx * dx + dy * dy + dz * dz;
                V ax = nx - Vector256.Create(p.X), ay = ny - Vector256.Create(p.Y), az = nz - Vector256.Create(p.Z), apart = Vector256.Sqrt(ax * ax + ay * ay + az * az);
                V to = (d - near) * .5f / Vector256.Max(apart, Vector256.Create(1e-3f));
                edge = Vector256.Min(edge, Vector256.ConditionalSelect(Vector256.LessThan(apart, Vector256.Create(size * 1e-3f)), edge, to));
            }
            V t = Vector256.Max(V.One - edge * (1f / width), V.Zero), swell = Vector256.Min(edge * (2.5f / size), V.One);
            // They bulge a little where the ice comes up.
            V height = swell * (Vector256.Create(2f) - swell) * (depth * .5f) - t * t * (Vector256.Create(3f) - t * 2f) * depth;
            (Vector256.Create(tile.Height, i) + height * much).CopyTo(tile.Height, i);
        }
    }

    // ── cracks ────────────────────────────────────────────────────────────────

    private void Lines(Craters.Tile tile, double metres)
    {
        float[]? wander = null;
        double length = Math.Min(1_500_000, _radius * 1.2);
        for (int size = 0; length / Thin > metres * 1.6; size++, length *= Shorter)
        {
            bool known = false;
            foreach (var (at, up, chance) in Dunes.Places(tile, _radius, length * .45, length * .52, _seed + 420 + size))
            {
                uint more = chance * 2654435761u ^ chance >> 7;
                // Small ones are everywhere there's ice, however still it lies.
                if (Part(chance, 0) >= Math.Max(.1f + .75f * _amount, size > 3 ? .4f : 0f)) continue;
                Vector3 along = Along(up, more), across = Vector3.Cross(up, along);
                // A great circle is where a plane through the planet's centre cuts the ground.
                float from = (float)(tile.X * across.X + tile.Y * across.Y + tile.Z * across.Z), half = (float)(length * (.3 + .2 * Part(chance, 10)));
                float width = (float)(length / Thin) * (.6f + .8f * Part(chance, 20)), bend = (Part(more, 5) - .5f) * .5f * half, most = .012f * (float)length;
                if (MathF.Abs(from) > tile.Far + width * 2f + MathF.Abs(bend) + most) continue;
                if (!known)
                {
                    wander ??= new float[Craters.Points];
                    Array.Clear(wander);
                    // They follow weak places in the ice, so none is quite straight.
                    for (int octave = 0; octave < 4; octave++) AirlessGenerator.AddNoise(tile, length * .16 / (1 << octave), _seed + 440 + size * 8 + octave, null, .0085f * (float)length / (1 << octave), wander, 0);
                    known = true;
                }
                // The older, the more it has sunk back.
                float left = 1f - .75f * Part(more, 15);
                bool ridged = Part(more, 21) < (width > 40f ? .7f : .25f);
                Line(tile, at, along, across, from, half, bend, width, left, ridged, ridged && left > .55f && width > metres * 2.5, wander!);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Line(Craters.Tile tile, Vector3 at, Vector3 along, Vector3 across, float from, float half, float bend, float width, float left, bool ridged, bool dark, float[] wander)
    {
        V one = V.One, zero = V.Zero;
        float start = Vector3.Dot(at, along), high = width * (ridged ? .11f : .16f) * left;
        for (int i = 0; i < Craters.Points; i += 8)
        {
            V x = Vector256.Create(tile.Dx, i), y = Vector256.Create(tile.Dy, i), z = Vector256.Create(tile.Dz, i);
            V a = (x * along.X + y * along.Y + z * along.Z - Vector256.Create(start)) * (1f / half), taper = one - a * a;
            if (Vector256.LessThanOrEqualAll(taper, zero)) continue;
            taper = Vector256.Max(taper, zero);
            V d = x * across.X + y * across.Y + z * across.Z + Vector256.Create(from) + a * a * bend + Vector256.Create(wander, i);
            // It gets narrower towards its ends.
            V wide = Vector256.Sqrt(taper) * width, q = Vector256.Abs(d) / Vector256.Max(wide, Vector256.Create(width * .02f)), height;
            if (Vector256.GreaterThanAll(q, Vector256.Create(1.5f))) continue;
            if (ridged)
            {
                // Up the outside to a crest, and down into the crack.
                V rise = Vector256.Max(one - Vector256.Abs(q - Vector256.Create(.5f)) * 2f, zero), foot = Vector256.Max(one - q * (1f / 1.5f), zero);
                height = rise * rise * (Vector256.Create(3f) - rise * 2f) * .85f + foot * foot * .4f - Vector256.Max(one - q * 5f, zero) * .75f;
            }
            else
            {
                V open = Vector256.Max(one - q * 1.6f, zero), lip = Vector256.Max(one - Vector256.Abs(q - Vector256.Create(.8f)) * 1.6f, zero);
                height = lip * lip * .15f - open * (Vector256.Create(2f) - open);
            }
            (Vector256.Create(tile.Height, i) + height * high * Vector256.Sqrt(taper)).CopyTo(tile.Height, i);
            if (!dark) continue;
            for (int k = 0; k < 8; k++) if (q[k] < .62f) tile.On[i + k] = Craters.Dark;
        }
    }
}
