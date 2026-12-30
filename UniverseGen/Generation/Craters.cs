using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using UniverseGen.Models;
using V = System.Runtime.Intrinsics.Vector256<float>;

namespace UniverseGen.Generation;

/// <summary>
/// The craters of a world with no air, from basins hundreds of kilometres across down to hollows of a few metres, and the boulders thrown out of them.
///
/// They're where <see cref="WorldGenerator"/> has them, and go on from there to any size: space is cut into cells with one ball in each, and where a ball cuts
/// the ground it leaves a circle. A crater is the same whichever square sees it and however close its points are, so squares meet, and
/// smaller squares can take a bigger one's craters off its ground and put them back sharper.
///
/// Heights are found for a tile at a time: <see cref="Side"/> points each way.
/// </summary>
internal sealed class Craters
{
    public const int Side = 64, Points = Side * Side;
    /// The ball, in cells; how far rubble is thrown, in crater radii; how much smaller each size of cell is than the last; and the biggest, in planet radii. As in WorldGenerator.
    private const float Ball = .36f, Reach = 1.9f, Smaller = .56f, Biggest = .85f;
    /// How far out boulders are thrown, in crater radii.
    private const float Thrown = 2.8f;
    /// Craters newer than this, from 0 to 1, still have pale streaks round them.
    private const float New = .1f;
    /// How far out a new crater does away with what was there, in its radii.
    private const float Cleared = 1.35f;

    private readonly double _radius;            // the planet's, in metres
    private readonly float _amount, _relief, _simple;
    private readonly int _seed;
    private readonly bool _air;
    private readonly float _share = 1f;         // only those newer than this, from 0 to 1
    private readonly WorldGenerator.World _world;
    private readonly Cracks? _cracks;           // on worlds of ice
    private readonly Flows? _flows;             // on worlds of lava, which have no craters
    private readonly double _least;             // the smallest there are, as a radius in metres

    public Craters(WorldGenerator.World world)
    {
        (_radius, _amount, _relief, _seed) = (world.RadiusKm * 1000.0, world.Cratering, world.Relief, world.Seed);
        // Bowls up to this many metres across, and flat floors with a peak in the middle well beyond it. Weaker pull lets bigger bowls stand.
        _simple = 2500f / Math.Clamp(world.Gravity, .02f, 3f);
        _world = world;
        if (world.Icy) (_cracks, _simple) = (new Cracks(world), _simple * .7f);
        if (world.Molten) _flows = new Flows(world);
        _air = world.Air != AtmosphereType.None;
        // Air stops small ones before they land, and wind and dust wear away those that do. Thick air lets only great ones through.
        _least = world.Air switch { AtmosphereType.None => 0, AtmosphereType.Thin => 60, _ => 1200 };
    }

    /// <param name="share">How much of them there are: only the newest. 0 is none.</param>
    public Craters(WorldGenerator.World world, float share) : this(world) => (_share, _amount) = (share, share > 0f ? _amount : 0f);

    /// What craters, cracks in ice or flows of lava have left on the ground at a point.
    public const byte Plain = 0, Pale = 1, Bare = 2, Boulder = 3, Dark = 4, Molten = 5, Set = 6;

    public Flows? Flows => _flows;

    /// Where a tile's points are: in metres from its middle, which is itself in metres from the planet's centre.
    public sealed class Tile
    {
        public double X, Y, Z;
        public readonly float[] Dx = new float[Points], Dy = new float[Points], Dz = new float[Points];
        /// What craters add to the height of each point, in metres.
        public readonly float[] Height = new float[Points];
        public readonly byte[] On = new byte[Points];
        /// How deep melted rock lies on each point, in metres, and how wide that is.
        public readonly float[] Melt = new float[Points], Room = new float[Points];
        /// How far the furthest point is from the middle.
        internal double Far;
        /// What turns metres into columns and rows, near the middle.
        internal (Vector3 Column, Vector3 Row) Turn;
        /// The most columns or rows that's out by anywhere in the tile, as the ground curves.
        internal float Bend;
        internal readonly List<Pit> Pits = [];

        /// <param name="direction">The direction of a column and row of the tile from the planet's centre.</param>
        /// <param name="radius">The planet's, in metres.</param>
        public void Place(Func<double, double, (double X, double Y, double Z)> direction, double radius)
        {
            const double half = (Side - 1) / 2.0;
            (X, Y, Z) = direction(half, half);
            (X, Y, Z) = (X * radius, Y * radius, Z * radius);
            Vector3 From(double column, double row)
            {
                var (x, y, z) = direction(column, row);
                return new((float)(x * radius - X), (float)(y * radius - Y), (float)(z * radius - Z));
            }
            float far = 0f;
            for (int row = 0, i = 0; row < Side; row++)
                for (int column = 0; column < Side; column++, i++)
                {
                    Vector3 p = From(column, row);
                    (Dx[i], Dy[i], Dz[i]) = (p.X, p.Y, p.Z);
                    far = Math.Max(far, p.LengthSquared());
                }
            Far = Math.Sqrt(far);
            Vector3 c = (From(half + 4, half) - From(half - 4, half)) / 8f, r = (From(half, half + 4) - From(half, half - 4)) / 8f;
            float cc = c.LengthSquared(), rr = r.LengthSquared(), cr = Vector3.Dot(c, r), d = cc * rr - cr * cr;
            Turn = ((c * rr - r * cr) / d, (r * cc - c * cr) / d);
            Bend = 0f;
            for (int i = 0; i < Points; i++)
            {
                var p = new Vector3(Dx[i], Dy[i], Dz[i]);
                Bend = Math.Max(Bend, Math.Max(Math.Abs(Vector3.Dot(p, Turn.Column) + (float)half - i % Side), Math.Abs(Vector3.Dot(p, Turn.Row) + (float)half - i / Side)));
            }
        }
    }

    /// One crater, or one boulder. Its middle is in metres from the tile's. Worn is from 0, sharp, to 1, and so is Age among those of its size.
    /// Buried is whether a bigger one has done away with most of it.
    internal readonly record struct Pit(Vector3 At, float Radius, float Depth, float Worn, float Age, uint Chance, bool Buried = false);

    /// <summary>Finds what craters do to a tile.</summary>
    /// <param name="tile">Where it is. Its heights are filled in.</param>
    /// <param name="metres">How far apart the points of the square are, or of the whole planet, which decides how small craters get.</param>
    /// <param name="ground">Whether to add boulders, and say what the ground is.</param>
    public void Dig(Tile tile, double metres, bool ground)
    {
        Array.Clear(tile.Height);
        Array.Clear(tile.On);
        tile.Pits.Clear();
        _cracks?.Open(tile, metres);
        _flows?.Pour(tile, metres);
        if (_amount <= 0f) return;
        double smallest = Math.Max(metres * 2.2, _least), cell = Biggest * _radius;
        for (int size = 0; cell * Ball > smallest; size++, cell *= Smaller)
        {
            int before = tile.Pits.Count;
            Find(tile, cell, _seed + 61 + size * 104729, (size == 0 ? .35f : .75f) * _amount, _share, Reach * Ball * cell, smallest);
            for (int i = before; i < tile.Pits.Count; i++)
            {
                Pit pit = tile.Pits[i];
                float left = Left(tile.Pits, before, pit);
                if (left < 1f) tile.Pits[i] = pit with { Depth = pit.Depth * left, Worn = left < .5f ? 1f : pit.Worn, Buried = left < .5f };
            }
        }
        for (int i = 0; i < tile.Pits.Count; i++)
            if (tile.Pits[i] is var pit && pit.At.Length() < tile.Far + pit.Radius * Reach * 1.2f) Shape(tile, pit);
        if (!ground || _air) return;
        Streaks(tile, metres);
        if (metres < 3) Boulders(tile, metres);
    }

    /// How much is left of a crater that bigger, newer ones have landed on or thrown rubble over. It doesn't matter whether those have been buried since:
    /// if it did, it would depend on ones ever further from the tile, which not every tile would know of.
    private static float Left(List<Pit> pits, int bigger, in Pit pit)
    {
        float left = 1f;
        for (int i = 0; i < bigger; i++)
        {
            Pit other = pits[i];
            if (other.Age >= pit.Age) continue;
            float t2 = Vector3.DistanceSquared(other.At, pit.At) / (other.Radius * other.Radius);
            if (t2 >= 1.96f) continue;
            float t = Math.Clamp((MathF.Sqrt(t2) - .9f) * 2f, 0f, 1f);
            left *= t * t * (3f - 2f * t);
        }
        return left;
    }

    /// Finds the craters of one size that could matter to a tile.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void Find(Tile tile, double cell, int seed, float chance, float share, double reach, double smallest)
    {
        // Further out than they reach, as they can bury smaller ones that do.
        double far = tile.Far + reach * 1.65, ball = Ball * cell, off = (Ball + .45) * cell;
        // The middle of a ball can be that far above or below the ground.
        double wide = far + ball;
        int x0 = (int)Math.Floor((tile.X - wide) / cell - .75), x1 = (int)Math.Floor((tile.X + wide) / cell - .25);
        int y0 = (int)Math.Floor((tile.Y - wide) / cell - .75), y1 = (int)Math.Floor((tile.Y + wide) / cell - .25);
        int z0 = (int)Math.Floor((tile.Z - wide) / cell - .75), z1 = (int)Math.Floor((tile.Z + wide) / cell - .25);
        double most = (_radius + off) * (_radius + off), least = Math.Max(_radius - off, 0);
        least *= least;
        for (int z = z0; z <= z1; z++)
            for (int y = y0; y <= y1; y++)
            {
                double my = (y + .5) * cell, mz = (z + .5) * cell, yz = my * my + mz * mz;
                for (int x = x0; x <= x1; x++)
                {
                    double mx = (x + .5) * cell, m = mx * mx + yz;
                    if (m > most || m < least) continue;
                    uint h = (uint)SphereNoise.Hash(Vector256.Create(x), Vector256.Create(y), Vector256.Create(z), seed)[0];
                    float age = (h >> 24) * (1f / 256f);
                    if (age >= chance * share) continue;
                    double cx = (x + .25 + (h & 255) * (.5 / 256)) * cell, cy = (y + .25 + (h >> 8 & 255) * (.5 / 256)) * cell, cz = (z + .25 + (h >> 16 & 255) * (.5 / 256)) * cell;
                    double away = Math.Sqrt(cx * cx + cy * cy + cz * cz), above = away - _radius, circle = ball * ball - above * above;
                    if (circle < smallest * smallest) continue;
                    double onto = _radius / away, radius = Math.Sqrt(circle);
                    var at = new Vector3((float)(cx * onto - tile.X), (float)(cy * onto - tile.Y), (float)(cz * onto - tile.Z));
                    if (at.Length() > far) continue;
                    age /= chance;
                    // Fresh ice has covered all but the newest, and those too big to be covered.
                    if (_cracks != null && radius < 60_000 && reach > cell * .5)
                    {
                        float r = (float)(1 / away), fresh = _world.Fresh(Vector256.Create((float)cx * r), Vector256.Create((float)cy * r), Vector256.Create((float)cz * r))[0];
                        if (age > 1f - .93f * fresh) continue;
                    }
                    float across = (float)(2 * ball), depth = Math.Min(Math.Min(.2f * across, 2000f * MathF.Pow(across / 10_000f, .3f)), _relief * .7f) * (float)(radius / ball);
                    // Small ones wear away soonest, so most of those there are at any time are old.
                    float small = Math.Clamp(1f - MathF.Log10(across / 60f) / 2.2f, 0f, 1f), since = 1f - age;
                    float strength = .25f + .75f * since * MathF.Sqrt(since);
                    strength += (since * since * .92f + .05f - strength) * small;
                    float worn = Math.Min(age * (.55f + .6f * small), 1f);
                    // Ice gives way in time, and the sooner the bigger the crater: great ones are hardly more than a ring.
                    if (_cracks != null)
                    {
                        float slumped = Math.Clamp(MathF.Log10(across / 3000f) / 1.6f, 0f, 1f);
                        (worn, strength) = (Math.Max(worn, slumped * (.35f + .5f * age)), strength * (.85f - .5f * slumped));
                    }
                    // Wind rounds off the rims and half fills them with dust.
                    if (_air) (worn, strength) = (.35f + .65f * Math.Min(worn + .4f * small, 1f), strength * (.8f - .3f * small));
                    tile.Pits.Add(new Pit(at, (float)radius, depth * strength, worn, age, Mix(h)));
                }
            }
    }

    private static uint Mix(uint h)
    {
        h = (h ^ h >> 15) * 0x2c1b3c6du;
        h = (h ^ h >> 12) * 0x297a2d39u;
        return h ^ h >> 15;
    }

    /// The columns and rows of a tile that a circle can touch.
    private static bool Box(Tile tile, Vector3 at, float reach, out int left, out int right, out int top, out int bottom)
    {
        float column = Vector3.Dot(at, tile.Turn.Column) + (Side - 1) / 2f, row = Vector3.Dot(at, tile.Turn.Row) + (Side - 1) / 2f;
        float across = reach * tile.Turn.Column.Length() + tile.Bend + 1f, down = reach * tile.Turn.Row.Length() + tile.Bend + 1f;
        left = (int)Math.Clamp(column - across, 0f, Side) & ~7;
        right = (int)Math.Clamp(column + across + 1f, 0f, Side);
        top = (int)Math.Clamp(row - down, 0f, Side);
        bottom = (int)Math.Clamp(row + down + 1f, 0f, Side);
        return left < right && top < bottom;
    }

    /// Two directions along the ground at a place, square to each other.
    private static (Vector3 East, Vector3 North) Along(Tile tile, Vector3 at)
    {
        var up = Vector3.Normalize(new Vector3((float)(tile.X + at.X), (float)(tile.Y + at.Y), (float)(tile.Z + at.Z)));
        // The one or the other by where the crater is, not the tile.
        Vector3 east = Vector3.Normalize(Vector3.Cross(MathF.Abs(up.Y) < .8f ? Vector3.UnitY : Vector3.UnitX, up));
        return (east, Vector3.Cross(up, east));
    }

    /// What one crater does to the height of the ground, anywhere near it.
    private readonly struct Form
    {
        private readonly V _x, _y, _z, _eastX, _eastY, _eastZ, _northX, _northY, _northZ, _per, _flat, _worn, _depth, _peak, _a2, _b2, _a3, _b3, _a5, _b5;

        public Form(Tile tile, in Pit pit, float simple)
        {
            var (east, north) = Along(tile, pit.At);
            (_x, _y, _z) = (Vector256.Create(pit.At.X), Vector256.Create(pit.At.Y), Vector256.Create(pit.At.Z));
            (_eastX, _eastY, _eastZ) = (Vector256.Create(east.X), Vector256.Create(east.Y), Vector256.Create(east.Z));
            (_northX, _northY, _northZ) = (Vector256.Create(north.X), Vector256.Create(north.Y), Vector256.Create(north.Z));
            float flat = Math.Clamp((2f * pit.Radius / simple - .6f) * .9f, 0f, 1f);
            _per = Vector256.Create(1f / (pit.Radius * pit.Radius));
            _flat = Vector256.Create(flat);
            _worn = Vector256.Create(pit.Worn);
            _depth = Vector256.Create(pit.Depth);
            _peak = Vector256.Create(Math.Clamp((2f * pit.Radius / simple - 2f) * .3f, 0f, .4f));
            uint chance = pit.Chance;
            // How far from round it is.
            V Some(int bits, float most) => Vector256.Create(((chance >> bits & 255) / 127.5f - 1f) * most);
            (_a2, _b2, _a3, _b3, _a5, _b5) = (Some(0, .035f), Some(8, .035f), Some(16, .025f), Some(24, .025f), Some(4, .02f), Some(12, .02f));
        }

        /// Metres up or down, for places in metres from the tile's middle. It's 0 further out than Reach and a little more.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public V At(V x, V y, V z)
        {
            V one = V.One, zero = V.Zero;
            x -= _x;
            y -= _y;
            z -= _z;
            V away = x * x + y * y + z * z, t2 = away * _per;
            if (!Vector256.LessThanAny(t2, Vector256.Create(Reach * Reach * 1.45f))) return zero;
            // The bearing from the middle, as the sine and cosine of it and of a few times it.
            V turn = one / Vector256.Sqrt(Vector256.Max(away, Vector256.Create(1e-6f)));
            V c = (x * _eastX + y * _eastY + z * _eastZ) * turn, s = (x * _northX + y * _northY + z * _northZ) * turn;
            V c2 = c * c - s * s, s2 = c * s * 2f, c3 = c2 * c - s2 * s, s3 = s2 * c + c2 * s, c5 = c3 * c2 - s3 * s2, s5 = s3 * c2 + c3 * s2;
            V wide = one + _a2 * c2 + _b2 * s2 + _a3 * c3 + _b3 * s3 + _a5 * c5 + _b5 * s5;
            t2 *= wide * wide;
            V t = Vector256.Sqrt(t2), less = one - t2, rim = Vector256.Create(.22f);
            V bowl = rim - less * 1.02f;
            // The walls of big ones have slumped, in steps.
            V steps = t * 7f + c5 * .25f + s3 * .2f, step = Vector256.Abs(steps - Vector256.Floor(steps) - Vector256.Create(.5f)) * 2f;
            V wall = rim - less * 1.5f + (step * step * (Vector256.Create(3f) - step * 2f) - Vector256.Create(.5f)) * Vector256.Max(Vector256.Min(less, Vector256.Create(.4f)), zero) * .13f;
            V hill = Vector256.Max(one - t2 * 28f, zero), floor = -Lower(-wall, Vector256.Create(.8f) - hill * hill * _peak, .08f);
            V skirt = Vector256.Max((Vector256.Create(Reach) - t) * (1f / (Reach - 1f)), zero);
            // The wall meets the slope outside at the rim, and is the lower of the two on either side of it.
            V sharp = Lower(bowl + (floor - bowl) * _flat, skirt * skirt * skirt * rim, .1f);
            // Old ones are shallow dishes without much of a rim.
            V dish = Vector256.Max(one - t2 * .5f, zero), off = t - Vector256.Create(1.15f), brim = Vector256.Max(one - off * off * 4f, zero);
            V soft = brim * brim * .12f - dish * dish * .72f;
            return (sharp + (soft - sharp) * _worn) * _depth;
        }

        /// The lower of two, rounded off where they're nearly the same.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static V Lower(V a, V b, float round)
        {
            V near = Vector256.Max(Vector256.Create(round) - Vector256.Abs(a - b), V.Zero);
            return Vector256.Min(a, b) - near * near * (.25f / round);
        }
    }

    /// Adds one crater to a tile's heights. Where a newer one that isn't much smaller has landed on it, the ground was thrown up and left level.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void Shape(Tile tile, in Pit pit)
    {
        if (pit.Depth <= 0f) return;
        // The circle isn't quite round, so it's looked for a little further out.
        if (!Box(tile, pit.At, pit.Radius * Reach * 1.2f, out int left, out int right, out int top, out int bottom)) return;
        var form = new Form(tile, pit, _simple);
        List<(V X, V Y, V Z, V Per, V Level)>? newer = null;
        foreach (Pit other in tile.Pits)
        {
            // They're in order of size, but for how much of its ball each shows.
            if (other.Buried || other.Age >= pit.Age || other.Radius < pit.Radius * .33f || other.At.Length() > tile.Far + other.Radius * Cleared
                || Vector3.Distance(other.At, pit.At) > other.Radius * Cleared + pit.Radius * Reach) continue;
            V x = Vector256.Create(other.At.X), y = Vector256.Create(other.At.Y), z = Vector256.Create(other.At.Z);
            (newer ??= []).Add((x, y, z, Vector256.Create(1f / (other.Radius * other.Radius)), form.At(x, y, z)));
        }
        V mx = Vector256.Create(pit.At.X), my = Vector256.Create(pit.At.Y), mz = Vector256.Create(pit.At.Z), own = Vector256.Create(1f / (pit.Radius * pit.Radius));
        for (int row = top; row < bottom; row++)
            for (int i = row * Side + left, end = row * Side + right; i < end; i += 8)
            {
                V x = Vector256.Create(tile.Dx, i), y = Vector256.Create(tile.Dy, i), z = Vector256.Create(tile.Dz, i), height = form.At(x, y, z);
                if (newer != null)
                {
                    // What's level fades out where the crater itself would have, or it would end in a step.
                    V ax = x - mx, ay = y - my, az = z - mz;
                    V fade = Vector256.Min(Vector256.Max((Vector256.Create(Reach * 1.18f) - Vector256.Sqrt((ax * ax + ay * ay + az * az) * own)) * (1f / (Reach * .4f)), V.Zero), V.One);
                    fade = fade * fade * (Vector256.Create(3f) - fade * 2f);
                    foreach (var (ox, oy, oz, per, level) in newer)
                    {
                        V dx = x - ox, dy = y - oy, dz = z - oz;
                        V t = Vector256.Min(Vector256.Max((Vector256.Sqrt((dx * dx + dy * dy + dz * dz) * per) - Vector256.Create(.8f)) * (1f / (Cleared - .8f)), V.Zero), V.One);
                        V to = level * fade;
                        height = to + (height - to) * (t * t * (Vector256.Create(3f) - t * 2f));
                    }
                }
                (Vector256.Create(tile.Height, i) + height).CopyTo(tile.Height, i);
            }
    }

    /// Marks what new craters have thrown out, as pale rubble in streaks, and the bare rock on the floors of big ones.
    private void Streaks(Tile tile, double metres)
    {
        const float furthest = 3.6f;
        foreach (Pit pit in tile.Pits)
        {
            // Small ones are soon dulled.
            float recent = New * Math.Clamp(pit.Radius / 150f, .3f, 1f);
            if (pit.Buried || pit.Age > recent || pit.Radius < metres * 9 || !Box(tile, pit.At, pit.Radius * furthest, out int left, out int right, out int top, out int bottom)) continue;
            var (east, north) = Along(tile, pit.At);
            float strength = 1f - pit.Age / recent, one = (pit.Chance & 255) / 127.5f - 1f, two = (pit.Chance >> 8 & 255) / 127.5f - 1f;
            for (int row = top; row < bottom; row++)
                for (int i = row * Side + left, end = row * Side + right; i < end; i++)
                {
                    var away = new Vector3(tile.Dx[i] - pit.At.X, tile.Dy[i] - pit.At.Y, tile.Dz[i] - pit.At.Z);
                    float t = away.Length() / pit.Radius;
                    if (t > furthest) continue;
                    // The floor of a great one in ice has filled with fresh ice, not rock.
                    if (t < .5f) { tile.On[i] = 2f * pit.Radius > _simple * 1.4f && !(_cracks != null && pit.Radius > 25_000) ? Bare : Pale; continue; }
                    // A few waves round the crater, all out of step.
                    var way = new Complex(Vector3.Dot(away, east), Vector3.Dot(away, north)) / Math.Max(away.Length(), 1e-6f);
                    Complex w3 = way * way * way, w7 = w3 * w3 * way, w12 = w7 * w3 * way * way;
                    double streak = w3.Real * one + w7.Imaginary * .8 + w12.Real * two + w12.Imaginary * .5;
                    // Thinner further out.
                    float speck = (Mix(pit.Chance + (uint)i * 2654435761u) >> 8) * (1f / (1 << 24));
                    if (t + speck * .9f < 1.6f + strength * (.3f + (float)Math.Max(streak, 0) * 1.3f)) tile.On[i] = Pale;
                }
        }
    }

    /// A few boulders lie about everywhere. Most were thrown out of craters big enough to reach solid rock, and crumble in time.
    private void Boulders(Tile tile, double metres)
    {
        int pits = tile.Pits.Count;
        double cell = 15;
        for (int size = 0; cell * Ball > metres * 1.3; size++, cell *= Smaller)
        {
            Find(tile, cell, _seed + 67 + size * 104729, 1f, 1f, Ball * cell, metres * 1.1);
            for (int i = pits; i < tile.Pits.Count; i++)
            {
                Pit stone = tile.Pits[i];
                if (stone.At.Length() > tile.Far + stone.Radius) continue;
                float many = .003f;
                for (int k = 0; k < pits; k++)
                {
                    Pit pit = tile.Pits[k];
                    if (pit.Radius < 40f || pit.Worn > .3f || pit.Radius < stone.Radius * 12f) continue;
                    float t = Vector3.Distance(pit.At, stone.At) / pit.Radius, near = (Thrown - t) / (Thrown - .8f);
                    if (near > 0f) many += (1f - pit.Worn / .3f) * .3f * (t < .8f ? .3f : near * near * near);
                }
                // The bigger the fewer.
                if (_cracks != null) many *= .5f;
                many *= stone.Radius > 3.2f ? .1f : stone.Radius > 1.8f ? .4f : 1f;
                if ((stone.Chance >> 8) * (1f / (1 << 24)) >= many || !Box(tile, stone.At, stone.Radius, out int left, out int right, out int top, out int bottom)) continue;
                float squash = .55f + (stone.Chance & 255) * .0025f;
                for (int row = top; row < bottom; row++)
                    for (int j = row * Side + left, end = row * Side + right; j < end; j++)
                    {
                        float t2 = Vector3.DistanceSquared(new(tile.Dx[j], tile.Dy[j], tile.Dz[j]), stone.At) / (stone.Radius * stone.Radius);
                        if (t2 >= 1f) continue;
                        tile.Height[j] += MathF.Sqrt(1f - t2) * stone.Radius * squash;
                        tile.On[j] = Boulder;
                    }
            }
            tile.Pits.RemoveRange(pits, tile.Pits.Count - pits);
        }
    }
}
