using System.Collections.Concurrent;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using V = System.Runtime.Intrinsics.Vector256<float>;

namespace UniverseGen.Generation;

/// <summary>
/// What melted rock leaves on a world of lava: tongues of it that ran downhill and set, some with a river of melt still running down the middle between banks
/// it has built itself; cones round its vents; and the crust that cools on open melt and breaks into rafts. All depend only on where a place is, so squares meet,
/// and smaller squares can take a bigger one's off its ground and put them back sharper, as they do with <see cref="Craters"/>.
/// </summary>
internal sealed class Flows(WorldGenerator.World world)
{
    /// Flows of one size, in metres: how far apart they start and how far they run; half the width of the river, and of the whole tongue; and how thick it is.
    private readonly record struct Size(double Cell, double Length, float River, float Width, float Thick);

    private static readonly Size[] Sizes = [new(500_000, 460_000, 1500, 11_000, 75), new(60_000, 62_000, 230, 1_900, 26), new(8_500, 10_000, 42, 330, 9), new(1_250, 1_400, 7, 54, 2.6f)];

    /// How far cones reach from their middles, in metres.
    private static readonly float[] Cones = [2600, 700, 190, 9];

    /// Rafts of crust, smallest first: how far across, and what share of the places for them have one.
    private static readonly (float Across, float Share)[] Rafts = [(7.5f, .3f), (34, .3f), (160, .3f), (760, .35f), (3_600, .35f), (17_000, .35f)];

    private readonly double _radius = world.RadiusKm * 1000.0;
    private readonly int _seed = world.Seed;
    private readonly Cracks _slabs = new(world);

    /// Where one flow runs, in metres from the planet's centre. It's the same whichever tile asks.
    private sealed class Path
    {
        public required double[] X, Y, Z;
        public required bool Hot, ToSea;
        public required float Age, Wide;
    }

    private readonly ConcurrentDictionary<(int, Vector3), Path?> _paths = new();

    private static float Part(uint h, int from) => (h >> from & 1023) * (1f / 1024f);
    private static V Smooth(V t) { t = Vector256.Min(Vector256.Max(t, V.Zero), V.One); return t * t * (Vector256.Create(3f) - t * 2f); }

    /// <summary>Adds flows and cones to the heights of a tile, marks what the ground is there, and says how deep melt lies in rivers and vents. Heights are of the ground under it.</summary>
    /// <param name="metres">How far apart the square's points are, which decides how small they get.</param>
    public void Pour(Craters.Tile tile, double metres)
    {
        Array.Clear(tile.Melt);
        Array.Clear(tile.Room);
        // How much of a place is a bigger flow's river, which smaller ones don't cover.
        var river = new float[Craters.Points];
        for (int size = 0; size < Sizes.Length; size++) Run(tile, metres, size, river);
        Vents(tile, metres, river);
        // It cracks into slabs as it cools.
        if (metres < 1.5) _slabs.Plates(tile, 13, 512, 1.1f, .3f, null);
    }

    // ── flows ─────────────────────────────────────────────────────────────────

    private void Run(Craters.Tile tile, double metres, int number, float[] river)
    {
        Size size = Sizes[number];
        // There's less room on small moons.
        float scale = (float)Math.Min(1, _radius * .5 / size.Cell);
        size = new(size.Cell * scale, size.Length * scale, size.River * scale, size.Width * scale, size.Thick * MathF.Sqrt(scale));
        if (size.Width < metres * 2) return;
        List<(Path Path, Vector3 Up)>? near = null;
        double reach = size.Length * 1.3 + size.Width * 2;
        foreach (var (_, up, chance) in Dunes.Places(tile, _radius, size.Cell, reach, _seed + 500 + number))
            if (_paths.GetOrAdd((number, up), key => Trace(key.Item2, chance, size)) is { } path && Near(tile, path, size.Width * 1.7f)) (near ??= []).Add((path, up));
        if (near == null) return;
        // Newer ones lie on older ones.
        near.Sort((a, b) => a.Path.Age != b.Path.Age ? b.Path.Age.CompareTo(a.Path.Age) : a.Up.X.CompareTo(b.Up.X));
        // They wind about, by moving the places they're looked for from.
        var off = new float[3 * Craters.Points];
        foreach (var (length, much) in new[] { (5.5f, .55f), (1.9f, .24f), (.6f, .08f), (.2f, .025f) })
        {
            if (size.Width * length < metres * 2.5) break;
            for (int way = 0; way < 3; way++) AirlessGenerator.AddNoise(tile, size.Width * length, _seed + 520 + number * 16 + way + (int)(length * 100), null, size.Width * much * 1.6f, off, way * Craters.Points);
        }
        Level(tile, off);
        var layer = new float[Craters.Points];
        var its = new float[Craters.Points];
        foreach (var (path, _) in near) Lay(tile, metres, path, size, off, layer, river, its);
        for (int i = 0; i < layer.Length; i++) { tile.Height[i] += layer[i]; river[i] = Math.Max(river[i], its[i]); }
    }

    /// Takes the up and down out of what moves places about, or they'd be moved away from everything on the ground.
    private void Level(Craters.Tile tile, float[] off)
    {
        float per = (float)(1 / _radius);
        V ox = Vector256.Create((float)(tile.X / _radius)), oy = Vector256.Create((float)(tile.Y / _radius)), oz = Vector256.Create((float)(tile.Z / _radius));
        for (int i = 0; i < Craters.Points; i += 8)
        {
            V ux = ox + Vector256.Create(tile.Dx, i) * per, uy = oy + Vector256.Create(tile.Dy, i) * per, uz = oz + Vector256.Create(tile.Dz, i) * per;
            V x = Vector256.Create(off, i), y = Vector256.Create(off, Craters.Points + i), z = Vector256.Create(off, 2 * Craters.Points + i), up = x * ux + y * uy + z * uz;
            (x - up * ux).CopyTo(off, i);
            (y - up * uy).CopyTo(off, Craters.Points + i);
            (z - up * uz).CopyTo(off, 2 * Craters.Points + i);
        }
    }

    /// How much there is of something that comes in fields, from about -½ to ½.
    private static float Fields(Vector3 up, float often, int seed) => SphereNoise.Noise(Vector256.Create(up.X * often), Vector256.Create(up.Y * often), Vector256.Create(up.Z * often), seed)[0];

    /// Follows one downhill from where it came up, over the shape of the planet as it is for what's this big. Null if there isn't one.
    private Path? Trace(Vector3 up, uint chance, Size size)
    {
        const int steps = 16, finer = 4;
        if (Part(chance, 0) > Math.Min(.1f + Math.Max(Fields(up, (float)(_radius / (size.Cell * 9)), _seed + 590), 0f) * 2.4f, .95f)) return null;
        double step = size.Length * (.55 + .7 * Part(chance, 10)) / steps;
        float turn = (float)(step / _radius), apart = Math.Max(turn, 1 / 300f);
        var (height, down) = world.Downhill(up, apart);
        if (height < 0f) return null;
        var points = new List<Vector3> { up };
        // They spread out from where they start, more or less downhill.
        uint more = chance * 2654435761u ^ chance >> 9;
        float aside = (Part(more, 20) - .5f) * 2.4f;
        Vector3 heading = Vector3.Normalize(down + Vector3.Cross(up, down) * aside);
        bool sea = false;
        for (int i = 0; i < steps && !sea; i++)
        {
            up = Vector3.Normalize(up + heading * turn);
            points.Add(up);
            float before = height;
            (height, down) = world.Downhill(up, apart);
            sea = height < 0f;
            // It stops where it would have to climb, or turn back.
            if (height > before + size.Thick * .5f || Vector3.Dot(heading, down) < -.6f) break;
            heading += down * .45f;
            heading = Vector3.Normalize(heading - up * Vector3.Dot(heading, up));
        }
        if (points.Count < 4) return null;
        int count = (points.Count - 1) * finer + 1;
        double[] x = new double[count], y = new double[count], z = new double[count];
        for (int i = 0; i < count; i++)
        {
            int k = Math.Min(i / finer, points.Count - 2);
            double t = (double)i / finer - k;
            Vector3 a = points[Math.Max(k - 1, 0)], b = points[k], c = points[k + 1], d = points[Math.Min(k + 2, points.Count - 1)];
            double Mix(float a, float b, float c, float d) => .5 * (2.0 * b + (c - (double)a) * t + (2.0 * a - 5.0 * b + 4.0 * c - d) * t * t + (3.0 * b - a - 3.0 * c + d) * t * t * t);
            double px = Mix(a.X, b.X, c.X, d.X), py = Mix(a.Y, b.Y, c.Y, d.Y), pz = Mix(a.Z, b.Z, c.Z, d.Z), onto = _radius / Math.Sqrt(px * px + py * py + pz * pz);
            (x[i], y[i], z[i]) = (px * onto, py * onto, pz * onto);
        }
        float age = Part(more, 0);
        return new Path { X = x, Y = y, Z = z, Age = age, Hot = age < .42f, ToSea = sea, Wide = .65f + .6f * Part(more, 10) };
    }

    private static bool Near(Craters.Tile tile, Path path, double reach)
    {
        for (int i = 0; i + 1 < path.X.Length; i++) if (Near(tile, path, i, reach)) return true;
        return false;
    }

    private static bool Near(Craters.Tile tile, Path path, int part, double reach)
    {
        double x = path.X[part] - tile.X, y = path.Y[part] - tile.Y, z = path.Z[part] - tile.Z, dx = path.X[part + 1] - path.X[part], dy = path.Y[part + 1] - path.Y[part], dz = path.Z[part + 1] - path.Z[part];
        double t = Math.Clamp(-(x * dx + y * dy + z * dz) / (dx * dx + dy * dy + dz * dz), 0, 1), far = tile.Far + reach;
        (x, y, z) = (x + dx * t, y + dy * t, z + dz * t);
        return x * x + y * y + z * z < far * far;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Lay(Craters.Tile tile, double metres, Path path, Size size, float[] off, float[] layer, float[] bigger, float[] its)
    {
        float wide = size.Width * path.Wide, half = size.River * path.Wide, thick = size.Thick * (.7f + .5f * path.Wide);
        bool cut = half > metres * .7;
        float glow = Math.Max(half, (float)metres * .5f);
        int parts = path.X.Length - 1;
        var lines = new List<(Vector3 From, Vector3 Along, float Per, float Start)>();
        for (int i = 0; i < parts; i++)
        {
            if (!Near(tile, path, i, size.Width * 2.9)) continue;
            var from = new Vector3((float)(path.X[i] - tile.X), (float)(path.Y[i] - tile.Y), (float)(path.Z[i] - tile.Z));
            var along = new Vector3((float)(path.X[i + 1] - path.X[i]), (float)(path.Y[i + 1] - path.Y[i]), (float)(path.Z[i + 1] - path.Z[i]));
            lines.Add((from, along, 1f / along.LengthSquared(), i));
        }
        V one = V.One, zero = V.Zero;
        Span<float> q = stackalloc float[8], cover = stackalloc float[8], open = stackalloc float[8];
        for (int i = 0; i < Craters.Points; i += 8)
        {
            V x = Vector256.Create(tile.Dx, i) + Vector256.Create(off, i), y = Vector256.Create(tile.Dy, i) + Vector256.Create(off, Craters.Points + i), z = Vector256.Create(tile.Dz, i) + Vector256.Create(off, 2 * Craters.Points + i);
            V nearest = Vector256.Create(1e30f), place = zero;
            foreach (var (from, along, per, start) in lines)
            {
                V ax = x - Vector256.Create(from.X), ay = y - Vector256.Create(from.Y), az = z - Vector256.Create(from.Z);
                V t = Vector256.Min(Vector256.Max((ax * along.X + ay * along.Y + az * along.Z) * per, zero), one);
                V dx = ax - t * along.X, dy = ay - t * along.Y, dz = az - t * along.Z, d2 = dx * dx + dy * dy + dz * dz, closer = Vector256.LessThan(d2, nearest);
                nearest = Vector256.Min(nearest, d2);
                place = Vector256.ConditionalSelect(closer, t + Vector256.Create(start), place);
            }
            // How far along it is, from 0 to 1. It spreads out as it goes.
            V far = place * (1f / parts), d = Vector256.Sqrt(nearest), edge = (Vector256.Create(.72f) + far * .28f) * wide;
            if (Vector256.GreaterThanAll(d, edge)) continue;
            V free = one - Vector256.Create(bigger, i), on = Smooth((edge - d) * (4.5f / wide)) * free, across = d / edge;
            V height = Vector256.Create(layer, i);
            height += (Vector256.Create(thick) * (one - across * across * .3f) - height * .55f) * on;
            // The river runs from the vent to near the end, or into the sea.
            V flowing = Smooth(far * 40f + Vector256.Create(.2f)) * (path.ToSea ? one : Smooth((Vector256.Create(.9f) - far) * 14f)) * free, w = d / half;
            if (cut)
            {
                V bed = Smooth((Vector256.Create(1.5f) - w) * 2f) * flowing, bank = Vector256.Max(one - Vector256.Abs(w - Vector256.Create(1.75f)) * 1.3f, zero);
                height += (bank * bank * .3f * flowing - bed * .5f) * thick;
                if (path.Hot)
                {
                    V deep = Vector256.Max(one - w * w, zero) * flowing * (thick * .3f);
                    height -= deep;
                    // What an older one left here has gone.
                    (deep + Vector256.Create(tile.Melt, i) * (one - on)).CopyTo(tile.Melt, i);
                    Vector256.Max(bed, Vector256.Create(its, i) * (one - on)).CopyTo(its, i);
                }
                else (Vector256.Create(tile.Melt, i) * (one - on)).CopyTo(tile.Melt, i);
            }
            height.CopyTo(layer, i);
            (d / glow).CopyTo(q);
            on.CopyTo(cover);
            flowing.CopyTo(open);
            for (int k = 0; k < 8; k++)
            {
                if (cover[k] < .5f) continue;
                bool melt = path.Hot && q[k] < 1f && open[k] > .5f;
                (tile.On[i + k], tile.Room[i + k]) = (melt ? Craters.Molten : path.Age < .72f ? Craters.Bare : Craters.Pale, melt ? 2f * half : 0f);
                if (!melt) tile.Melt[i + k] = 0f;
            }
        }
    }

    // ── cones ─────────────────────────────────────────────────────────────────

    private void Vents(Craters.Tile tile, double metres, float[] river)
    {
        for (int size = 0; size < Cones.Length; size++)
        {
            if (Cones[size] < metres * 2.5) return;
            foreach (var (at, up, chance) in Dunes.Places(tile, _radius, Cones[size] * 6, Cones[size] * 1.5, _seed + 560 + size))
            {
                // They're in fields.
                float some = Fields(up, size == 3 ? (float)(_radius / 400) : 45f, _seed + 570 + size);
                if (Part(chance, 0) > .015f + Math.Max(some - .05f, 0f) * 1.3f) continue;
                float reach = Cones[size] * (.5f + .7f * Part(chance, 10)), high = reach * (.24f + .16f * Part(chance, 20));
                if (at.Length() > tile.Far + reach) continue;
                bool hot = (chance * 2654435761u >> 24) < 70;
                for (int i = 0; i < Craters.Points; i++)
                {
                    float t = Vector3.Distance(new(tile.Dx[i], tile.Dy[i], tile.Dz[i]), at) / reach;
                    if (t >= 1f) continue;
                    // Up the outside, a little steeper towards the top, and into the mouth, which is the lower of the two.
                    float side = (1f - t) * (1f - .25f * t), mouth = .4f + t * t * 5.2f, free = 1f - river[i], h = Math.Min(side, mouth), near = Math.Max(.06f - Math.Abs(side - mouth), 0f);
                    tile.Height[i] += (h - near * near * 4f) * high * free;
                    if (free < .5f) continue;
                    if (hot && t < .15f) (tile.On[i], tile.Melt[i], tile.Room[i]) = (Craters.Molten, (.4f + .15f * .15f * 5.2f - mouth) * high * free, reach * .3f);
                    else if (t < .8f) (tile.On[i], tile.Melt[i], tile.Room[i]) = (Craters.Bare, 0f, 0f);
                }
            }
        }
    }

    // ── crust ─────────────────────────────────────────────────────────────────

    /// <summary>Where melt has welled up between plates and set, all but a web of cracks: marks the rest of a tile, for what's not sea.</summary>
    /// <param name="metres">How far apart the points are, as cracks are at least a few of them wide.</param>
    public void Skin(Craters.Tile tile, double metres)
    {
        double length = Math.Max(Math.Min(110_000, _radius * .06), metres * 12);
        var web = new float[Craters.Points];
        foreach (var (part, much) in new[] { (1.0, 1f), (.45, .45f), (.2, .2f) }) AirlessGenerator.AddNoise(tile, length * part, _seed + 610 + (int)(part * 100), null, much, web, 0);
        for (int i = 0; i < web.Length; i++) if (tile.On[i] == Craters.Plain && Math.Abs(web[i]) > .06f) tile.On[i] = Craters.Set;
    }

    /// How much room to say there is for rafts where melt has welled up on land: more of it has set than of seas.
    public const float Ashore = 1e9f;

    /// <summary>Finds what's floating on open melt: rafts of crust of every size there's room for, with melt between them. Uses up the tile's heights.</summary>
    /// <param name="open">How much room there is at each point for rafts, in metres; 0 where there's no melt.</param>
    /// <param name="crust">Filled in: how far a raft stands above the melt, or 0 where there isn't one.</param>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public void Cool(Craters.Tile tile, double metres, float[] open, float[] crust)
    {
        const int side = 16;
        Array.Clear(crust);
        float most = open.Max();
        if (most <= 0f) return;
        Span<float> to = stackalloc float[8];
        // Their edges are ragged.
        var ragged = new float[3 * Craters.Points];
        float length = 2f;
        while (length < metres * 2.5) length *= 2f;
        for (int size = 0; size < Rafts.Length; size++)
        {
            var (across, share) = Rafts[size];
            if (across < metres * 6) continue;
            if (across * 2.5f > most) break;
            for (; length < across * .7f; length *= 2f)
                for (int way = 0; way < 3; way++) AirlessGenerator.AddNoise(tile, length, _seed + 600 + way + (int)length * 3, null, length * .17f, ragged, way * Craters.Points);
            var middles = Dunes.Places(tile, _radius, across, across * 2.4, _seed + 580 + size).ToArray();
            // They're thin next to how wide they are, with an edge pushed up by the others.
            float gap = across * .035f, thick = Math.Clamp(across * .004f, .2f, 5f);
            for (int block = 0; block < Craters.Points / (side * side); block++)
            {
                int left = block % (Craters.Side / side) * side, top = block / (Craters.Side / side) * side, centre = (top + side / 2) * Craters.Side + left + side / 2;
                var here = new Vector3(tile.Dx[centre], tile.Dy[centre], tile.Dz[centre]);
                int corner = top * Craters.Side + left, other = (top + side - 1) * Craters.Side + left + side - 1;
                float reach = Vector3.Distance(new(tile.Dx[corner], tile.Dy[corner], tile.Dz[corner]), new(tile.Dx[other], tile.Dy[other], tile.Dz[other])) + across * 2.4f;
                var some = middles.Where(m => Vector3.DistanceSquared(m.At, here) < reach * reach).ToArray();
                if (some.Length < 2) continue;
                for (int row = top; row < top + side; row++)
                    for (int i = row * Craters.Side + left; i < row * Craters.Side + left + side; i += 8)
                    {
                        V room = Vector256.Create(open, i);
                        if (Vector256.LessThanAll(room, Vector256.Create(across * 2.5f))) continue;
                        V x = Vector256.Create(tile.Dx, i) + Vector256.Create(ragged, i), y = Vector256.Create(tile.Dy, i) + Vector256.Create(ragged, Craters.Points + i), z = Vector256.Create(tile.Dz, i) + Vector256.Create(ragged, 2 * Craters.Points + i);
                        V near = Vector256.Create(1e30f), nx = V.Zero, ny = V.Zero, nz = V.Zero, there = V.One;
                        V often = Vector256.ConditionalSelect(Vector256.Equals(room, Vector256.Create(Ashore)), Vector256.Create(.7f), Vector256.Create(share));
                        foreach (var (at, _, chance) in some)
                        {
                            V dx = x - Vector256.Create(at.X), dy = y - Vector256.Create(at.Y), dz = z - Vector256.Create(at.Z), d = dx * dx + dy * dy + dz * dz, closer = Vector256.LessThan(d, near);
                            near = Vector256.Min(near, d);
                            (nx, ny, nz) = (Vector256.ConditionalSelect(closer, Vector256.Create(at.X), nx), Vector256.ConditionalSelect(closer, Vector256.Create(at.Y), ny), Vector256.ConditionalSelect(closer, Vector256.Create(at.Z), nz));
                            there = Vector256.ConditionalSelect(closer, Vector256.Create(Part(chance, 5)), there);
                        }
                        V one = Vector256.LessThan(there, often);
                        if (Vector256.EqualsAll(one, V.Zero)) continue;
                        V edge = Vector256.Create(1e30f);
                        foreach (var (at, _, _) in some)
                        {
                            V dx = x - Vector256.Create(at.X), dy = y - Vector256.Create(at.Y), dz = z - Vector256.Create(at.Z), d = dx * dx + dy * dy + dz * dz;
                            V ax = nx - Vector256.Create(at.X), ay = ny - Vector256.Create(at.Y), az = nz - Vector256.Create(at.Z), apart = Vector256.Sqrt(ax * ax + ay * ay + az * az);
                            edge = Vector256.Min(edge, Vector256.ConditionalSelect(Vector256.LessThan(apart, Vector256.Create(across * 1e-3f)), edge, (d - near) * .5f / Vector256.Max(apart, Vector256.Create(1e-3f))));
                        }
                        V inside = edge - Vector256.Create(gap), rim = Vector256.Max(V.One - Vector256.Abs(inside - Vector256.Create(gap * .7f)) * (1f / (gap * .7f)), V.Zero);
                        V high = (Vector256.Min(inside * (3f / gap), V.One) * .5f + rim * .5f) * thick + Vector256.Create(.1f);
                        Vector256.ConditionalSelect(Vector256.GreaterThan(inside, V.Zero) & one & Vector256.GreaterThanOrEqual(room, Vector256.Create(across * 2.5f)), high, V.Zero).CopyTo(to);
                        // Big ones are smaller ones stuck together.
                        for (int k = 0; k < 8; k++) if (to[k] > 0f) crust[i + k] = to[k] + crust[i + k] * .6f;
                    }
            }
        }
        // None is flat on top. What's under them has been read by now, so its place can be used.
        Array.Clear(tile.Height);
        for (float bump = 256f; bump >= metres * 2.5; bump *= .5f) AirlessGenerator.AddNoise(tile, bump, _seed + 640 + (int)bump, null, MathF.Sqrt(bump) * .16f, tile.Height, 0);
        if (metres < 1.5) _slabs.Plates(tile, 13, 513, 1.1f, .3f, null);
        for (int i = 0; i < Craters.Points; i++) if (crust[i] > 0f) crust[i] = Math.Max(crust[i] + tile.Height[i], .1f);
    }
}
