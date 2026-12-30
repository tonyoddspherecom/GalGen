using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using UniverseGen.Models;
using V = System.Runtime.Intrinsics.Vector256<float>;
using I = System.Runtime.Intrinsics.Vector256<int>;

namespace UniverseGen.Generation;

/// <summary>
/// Makes the surface of a planet or moon from what its system says about it: continents and mountain ranges where plates meet,
/// craters where there's no air to wear them away, seas, ice and climate. Quickly, for flying past or round: there are
/// no rivers, and nothing to land on. Giants get their cloud tops: see <see cref="CloudGenerator"/>.
///
/// A height is a function of a direction from the planet's centre and nothing else. What depends on the planet as a
/// whole (its sea level, and where rain falls) is worked out first, coarsely.
/// </summary>
public sealed class WorldGenerator
{
    /// Whether there's anything to make: an asteroid belt has no surface.
    public static bool HasSurface(StarSystemBody planet) => planet.Type != BodyType.AsteroidBelt;

    /// A moon smaller than this isn't heavy enough to have pulled itself round, so it has no surface to put on a globe.
    public const float SmallestRoundMoonKm = 200f;
    public static bool HasSurface(Moon moon) => moon.RadiusKm >= SmallestRoundMoonKm;

    /// <summary>A planet's surface, or a giant's cloud tops; or null for a belt.</summary>
    /// <param name="size">Samples along each side of the cube's six faces.</param>
    public PlanetSurface? Generate(StarSystemBody planet, int size)
    {
        if (size < 2) throw new ArgumentOutOfRangeException(nameof(size));
        return planet.Type switch
        {
            BodyType.AsteroidBelt => null,
            BodyType.GasGiant or BodyType.IceGiant => new CloudGenerator(planet, Seed(planet)).Surface(size),
            _ => new World(planet).Surface(size),
        };
    }

    /// <summary>A moon's surface, or null if it's too small to be round.</summary>
    public PlanetSurface? Generate(StarSystemBody planet, Moon moon, int size) => HasSurface(moon) ? Generate(AsPlanet(planet, moon), size) : null;

    /// A moon as if it were a planet in its own right, which is all its surface depends on.
    public static StarSystemBody AsPlanet(StarSystemBody planet, Moon moon)
    {
        float radius = moon.RadiusKm / 6371f, warmth = StarSystemGenerator.WithoutGreenhouse(planet.TemperatureK, planet.Atmosphere);
        // The nearest moons of a gas giant are kneaded by its pull until they melt, as Io is. Big cold ones are half ice.
        BodyType type = moon.Type == MoonType.Rocky && planet.Type == BodyType.GasGiant && moon.OrbitParentRadii < 9f ? BodyType.Lava
            : moon.Type == MoonType.Icy || moon.Type == MoonType.Large && warmth < 190f ? BodyType.Frozen : BodyType.Airless;
        float density = type == BodyType.Frozen ? .34f : .6f, mass = radius * radius * radius * density;     // the Earth's is 1
        return new StarSystemBody(moon.Name, type, AtmosphereType.None,
            type switch { BodyType.Lava => SurfaceType.Volcanic, BodyType.Frozen => SurfaceType.Icy, _ => SurfaceType.Cratered },
            planet.OrbitAu, mass, radius, warmth * .95f, radius * density, 0, false, planet.InHabitableZone);
    }

    internal const float EarthRadiusKm = 6371f;

    /// <summary>
    /// What makes one planet's surface different from another's, beyond what its system says about it. It's all from its seed, except where someone chose
    /// it themselves (<see cref="StarSystemBody.Own"/>).
    /// </summary>
    /// <param name="Seed">Where all its noise starts.</param>
    /// <param name="Sea">How much of it is sea: nothing, or at least <see cref="SmallestSea"/>.</param>
    /// <param name="Craters">How thick with craters it is, from 0 to 1.</param>
    /// <param name="Mountains">How strongly plates push mountains up, from 0 to 1.</param>
    /// <param name="Rng">The seed after all that, for its plates.</param>
    internal readonly record struct Traits(int Seed, RockType Rock, float Sea, float Craters, float Mountains, float Volcanoes, float Cracks, ulong Rng)
    {
        /// Less of it than this, and there's none.
        public const float SmallestSea = .02f;

        public static Traits Of(StarSystemBody planet) => Of(planet, planet.Own?.Seed ?? WorldGenerator.Seed(planet));

        /// Those that a planet would have with another seed.
        public static Traits Of(StarSystemBody planet, ulong rng)
        {
            PlanetParams? own = planet.Own;
            float Roll() => (Next(ref rng) >> 40) / (float)(1 << 24);
            int seed = (int)Next(ref rng);

            float rock = Roll(), sea = Roll();
            RockType made = planet.Type switch
            {
                BodyType.Lava => rock < .75f ? RockType.Basalt : RockType.Sulphur,
                BodyType.Frozen => rock < .4f ? RockType.Tholins : rock < .7f ? RockType.Carbon : RockType.Silicate,
                BodyType.Airless => rock < .5f ? RockType.Silicate : rock < .8f ? RockType.Basalt : RockType.Carbon,
                BodyType.Desert => rock < .45f ? RockType.IronOxide : rock < .9f ? RockType.Silicate : RockType.Sulphur,
                _ => rock < .6f ? RockType.Silicate : rock < .8f ? RockType.IronOxide : RockType.Basalt,
            };

            // Water needs air over it, and to be neither frozen all through nor boiled away.
            bool wet = planet.Atmosphere != AtmosphereType.None && planet.TemperatureK is > 235f and < 390f;
            float share = planet.Type switch
            {
                BodyType.Lava => .05f + .25f * sea,
                BodyType.OceanWorld => .84f + .15f * sea,
                BodyType.Terrestrial when wet => planet.Atmosphere == AtmosphereType.Thin ? .3f * sea : .4f + .4f * sea,
                BodyType.Desert when planet.Atmosphere == AtmosphereType.Breathable && wet => .03f + .09f * sea,
                _ => 0f,
            };

            float cratering = Roll();
            float craters = (planet.Type, planet.Surface, planet.Atmosphere) switch
            {
                (BodyType.Airless, _, _) => 1f,
                (BodyType.Lava, _, _) => 0f,
                (BodyType.Frozen, _, _) => .3f + .5f * cratering,
                (_, SurfaceType.Cratered, AtmosphereType.None or AtmosphereType.Thin) => .9f,
                (_, SurfaceType.Cratered, _) => .35f,
                (_, _, AtmosphereType.None) => .6f,
                (_, _, AtmosphereType.Thin) => .3f,
                _ => 0f,
            };
            float mountains = planet.Type is BodyType.Airless or BodyType.Frozen ? 0f : planet.Surface switch
            {
                SurfaceType.Mountainous => 1f,
                SurfaceType.Cratered => .15f,
                SurfaceType.Flat => .45f,
                _ => .75f,
            };
            float fiery = Roll();
            float volcanoes = planet.Type switch
            {
                BodyType.Lava => 1f,
                BodyType.Terrestrial or BodyType.Desert or BodyType.OceanWorld => .15f + .35f * fiery,
                _ => 0f,
            };
            float cracks = planet.Type == BodyType.Frozen ? Roll() : 0f;
            // Everything is rolled for either way, so that choosing one thing leaves the rest as it was.
            if (own != null) (made, share, craters, mountains) = (own.Rock, own.Sea, own.Craters, own.Mountains);
            return new(seed, made, share < SmallestSea ? 0f : share, craters, mountains, volcanoes, cracks, rng);
        }
    }

    /// One planet, with what's worked out for the whole of it.
    internal sealed class World
    {
        /// Samples along the faces of the coarse globe that sea level and climate are worked out on.
        private const int Coarse = 48;

        private readonly StarSystemBody _planet;
        private readonly int _seed;
        private readonly RockType _rock;
        private readonly SeaType _sea;
        private readonly bool _air, _plants;
        private readonly float _radiusKm;
        private readonly float _relief;         // the height of a high mountain, in metres
        private readonly float _mountains;      // how strongly plates push them up
        private readonly float _step;           // how sharply continents stand out from the lowlands
        private readonly float _craters, _volcanoes, _cracks;
        private readonly float _seaShare;       // how much of the planet is sea
        private readonly float _poles;          // how much colder the poles are than the equator, in kelvin
        private readonly Plate[] _plates;
        private readonly Vec[,] _meeting;       // how fast each two plates close on each other, as a direction to measure it along
        private readonly float _shore;          // where continents start, in terms of crust
        private readonly float _level;          // sea level, in metres
        private readonly float[] _rain;         // over the coarse globe
        private readonly bool _past;
        private readonly float _temperature;    // in kelvin

        private readonly record struct Vec(float X, float Y, float Z)
        {
            public static Vec operator -(Vec a, Vec b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
            public static Vec operator *(Vec a, float f) => new(a.X * f, a.Y * f, a.Z * f);
            public Vec Cross(Vec b) => new(Y * b.Z - Z * b.Y, Z * b.X - X * b.Z, X * b.Y - Y * b.X);
            public Vec Unit() { float l = MathF.Sqrt(X * X + Y * Y + Z * Z); return l > 0f ? this * (1f / l) : new(0f, 1f, 0f); }
        }

        /// Crust is from -1, ocean floor, to 1, continent.
        private readonly record struct Plate(Vec Centre, Vec Spin, float Crust);

        /// A place's height, and what of it matters to what the ground is.
        private readonly record struct Shape(V Height, V Mountain, V Edge, V Crust);

        /// The share of a dry world's craters that are from before its rivers ran dry: the oldest.
        internal const float OldCraters = .5f;

        /// The highest or deepest a place on the coarse globe may be, in metres. Finer land has peaks half as high again, and heights are kept in 16 bits.
        private const float Highest = 20_000f;

        /// <param name="past">A world with air but no seas, as it was long ago when it had some: the same land, but warmer, with water in the lowest of it.</param>
        public World(StarSystemBody planet, bool past = false)
        {
            (_planet, _temperature) = (planet, planet.TemperatureK);
            Traits traits = Traits.Of(planet);
            (_seed, _rock, _seaShare, _craters, _mountains, _volcanoes, _cracks, ulong rng) = traits;
            float Roll() => (Next(ref rng) >> 40) / (float)(1 << 24);
            float Between(float low, float high) => low + (high - low) * Roll();
            _radiusKm = planet.Own?.RadiusKm ?? planet.RadiusEarth * EarthRadiusKm;
            _air = planet.Atmosphere != AtmosphereType.None;
            // Mountains stand higher where gravity is weaker, though not without end on a small world.
            _relief = Math.Min(Math.Clamp(8500f / Math.Max(planet.GravitySurface, .05f), 3000f, 24000f), _radiusKm * 7f);

            _sea = _seaShare == 0f ? SeaType.None : planet.Type == BodyType.Lava ? SeaType.Lava : SeaType.Water;
            _plants = planet.Atmosphere == AtmosphereType.Breathable && _sea == SeaType.Water;
            _step = _sea == SeaType.Water ? .5f : _mountains > 0f ? .22f : .1f;
            _poles = planet.TemperatureK / 288f * planet.Atmosphere switch
            {
                AtmosphereType.Thick => 12f,
                AtmosphereType.Toxic => 28f,
                AtmosphereType.Breathable => 50f,
                AtmosphereType.Thin => 75f,
                _ => 110f,
            };

            // A direction, evenly spread over the sphere: a point in a ball, taken out to its surface.
            Vec Anywhere()
            {
                while (true)
                {
                    var p = new Vec(Between(-1f, 1f), Between(-1f, 1f), Between(-1f, 1f));
                    if (p.X * p.X + p.Y * p.Y + p.Z * p.Z is > .01f and <= 1f) return p.Unit();
                }
            }
            _plates = new Plate[_mountains > 0f ? 9 + (int)(Roll() * 8f) : 0];
            for (int i = 0; i < _plates.Length; i++)
            {
                Vec centre = Anywhere(), spin = Anywhere() * Between(.4f, 1f);
                _plates[i] = new Plate(centre, spin, Roll() < 1f - _seaShare ? Between(.2f, 1f) : Between(-1f, -.2f));
            }
            _meeting = new Vec[_plates.Length, _plates.Length];
            for (int i = 0; i < _plates.Length; i++)
                for (int j = 0; j < i; j++)
                    // How fast i closes on j at p is ((Si - Sj) × p) · n, with n the way from i to j: that's p · (n × (Si - Sj)).
                    _meeting[i, j] = (_plates[j].Centre - _plates[i].Centre).Unit().Cross(_plates[i].Spin - _plates[j].Spin);

            // Sea level is wherever puts the right share of the planet under it.
            _shore = Percentile(Globe(s => s.Crust), _sea == SeaType.Water ? _seaShare : .45f);
            float[] heights;
            while (true)
            {
                heights = Globe(s => s.Height);
                _level = Percentile(heights, _sea != SeaType.None ? _seaShare : .5f);
                for (int i = 0; i < heights.Length; i++) heights[i] -= _level;
                float most = Math.Max(heights.Max(), -heights.Min());
                if (most <= Highest) break;
                // Weak gravity lets everything stand higher than can be written down, so all of it's brought down alike.
                _relief *= .95f * Highest / most;
            }
            if (past)
            {
                _past = true;
                heights = Globe(s => s.Height);
                (_sea, _seaShare, _poles) = (SeaType.Water, Between(.25f, .45f), 50f);
                _level = Percentile(heights, _seaShare);
                for (int i = 0; i < heights.Length; i++) heights[i] -= _level;
                _temperature = 291f;
            }
            _rain = Rain(heights);
        }

        // ── height ────────────────────────────────────────────────────────────

        /// The land at eight places. `finest` is the highest frequency worth adding, for how close the samples are.
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private Shape At(V x, V y, V z, float finest, bool craters = true)
        {
            V one = V.One, zero = V.Zero;
            // Bent out of shape a little, so that nothing follows a straight line or a circle.
            float bend = Math.Min(finest, 9f);
            V bx = x + SphereNoise.Rolling(x, y, z, 2.1f, bend, _seed + 11) * .2f;
            V by = y + SphereNoise.Rolling(x, y, z, 2.1f, bend, _seed + 12) * .2f;
            V bz = z + SphereNoise.Rolling(x, y, z, 2.1f, bend, _seed + 13) * .2f;

            V crust = SphereNoise.Rolling(bx, by, bz, 1.4f, finest, _seed + 21, .52f), closing = zero, edge = zero;
            if (_plates.Length > 0)
            {
                // Which plates each place is on: all of one, or near an edge, shared between those that meet there.
                Span<V> share = stackalloc V[_plates.Length];
                V nearest = Vector256.Create(-9f), total = zero, floor = zero;
                for (int i = 0; i < _plates.Length; i++)
                {
                    Vec c = _plates[i].Centre;
                    share[i] = bx * c.X + by * c.Y + bz * c.Z;
                    nearest = Vector256.Max(nearest, share[i]);
                }
                for (int i = 0; i < _plates.Length; i++)
                {
                    V s = Vector256.Max(one - (nearest - share[i]) * 5f, zero);
                    share[i] = s * s * s;
                    total += share[i];
                }
                for (int i = 0; i < _plates.Length; i++)
                {
                    share[i] /= total;
                    floor += share[i] * _plates[i].Crust;
                    for (int j = 0; j < i; j++)
                    {
                        V both = share[i] * share[j] * 4f;
                        if (Vector256.EqualsAll(both, zero)) continue;
                        Vec m = _meeting[i, j];
                        closing += both * (x * m.X + y * m.Y + z * m.Z);
                        edge += both;
                    }
                }
                crust += floor * .42f;
            }

            // Continents are plateaus with steep sides, not slopes all the way from the deepest sea to the highest land.
            V inland = crust - Vector256.Create(_shore), t = Vector256.Min(Vector256.Max(inland * 4f + Vector256.Create(.5f), zero), one);
            V land = t * t * (Vector256.Create(3f) - t * 2f);
            V height = (land - one) * _step + inland * (_step * .4f)
                     + SphereNoise.Rolling(bx, by, bz, 5f, finest, _seed + 31) * (.03f + .05f * _mountains);
            V mountain = zero;
            if (_mountains > 0f)
            {
                V ridges = SphereNoise.Ridged(bx, by, bz, 3.2f, finest, _seed + 41);
                V push = Vector256.Min(Vector256.Max(closing * 1.5f, zero), one), pull = Vector256.Min(Vector256.Max(closing * -1.5f, zero), one);
                // Old, worn ranges away from any edge, where there's a patch of them.
                V old = Vector256.Max(SphereNoise.Noise(x * 2.7f, y * 2.7f, z * 2.7f, _seed + 42) * 1.6f - Vector256.Create(.25f), zero) * .5f;
                mountain = (push + old * land) * ridges * _mountains;
                height += mountain * (land * .85f + Vector256.Create(.2f)) - push * (one - land) * (.16f * _mountains);
                height += pull * (one - land * 1.8f) * (.09f * _mountains);
            }
            height *= _relief;
            if (_cracks > 0f)
            {
                V lines = one - Vector256.Abs(SphereNoise.Rolling(bx, by, bz, 2.6f, Math.Min(finest, 11f), _seed + 51)) * 16f;
                V fine = one - Vector256.Abs(SphereNoise.Rolling(bx, by, bz, 5.5f, Math.Min(finest, 24f), _seed + 52)) * 13f;
                edge = Vector256.Max(Vector256.Max(lines, fine * .8f), zero) * _cracks;
                height -= edge * 500f;
            }
            if (_craters > 0f && craters) height += Pits(x, y, z, finest, .85f, _craters, _seed + 61, cones: false);
            if (_volcanoes > 0f) height += Pits(x, y, z, finest, .42f, _volcanoes, _seed + 71, cones: true);
            return new Shape(height, mountain, edge, crust);
        }

        /// <summary>
        /// Craters, or volcanoes, of every size down to the finest there's room for, in metres. Space is cut into cells
        /// with one ball in each, and where a ball cuts the planet's surface it leaves a circle: only the cells round a
        /// place need looking at.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private V Pits(V x, V y, V z, float finest, float cell, float amount, int seed, bool cones)
        {
            const float ball = .36f, reach = 1.9f;      // the ball, in cells; and how far out rubble is thrown, in crater radii
            V sum = V.Zero, one = V.One, half = Vector256.Create(.5f), quarter = Vector256.Create(.25f);
            for (int octave = 0; octave < (cones ? 3 : 24) && cell * ball * finest > .8f; octave++, cell *= .56f)
            {
                float acrossKm = 2f * ball * cell * _radiusKm;
                // Big craters are shallower for their size than small ones.
                float depth = cones ? _relief * 1.1f * cell / .42f
                    : Math.Min(Math.Min(.2f * acrossKm, 2f * MathF.Pow(acrossKm / 10f, .3f)) * 1000f, _relief * .7f);
                float chance = (cones ? .5f : octave == 0 ? .35f : .75f) * amount;
                float scale = 1f / cell;
                V fx = Vector256.Floor(x * scale - half), fy = Vector256.Floor(y * scale - half), fz = Vector256.Floor(z * scale - half);
                for (int corner = 0; corner < 8; corner++)
                {
                    V cx = fx + Vector256.Create((float)(corner & 1)), cy = fy + Vector256.Create((float)(corner >> 1 & 1)), cz = fz + Vector256.Create((float)(corner >> 2));
                    I h = SphereNoise.Hash(Vector256.ConvertToInt32(cx), Vector256.ConvertToInt32(cy), Vector256.ConvertToInt32(cz), seed + octave * 104729);
                    V age = Bits(h, 24), here = Vector256.LessThan(age, Vector256.Create(chance));
                    // The rest came after.
                    if (_past && !cones) here &= Vector256.GreaterThanOrEqual(age, Vector256.Create(chance * (1f - OldCraters)));
                    cx = (cx + quarter + Bits(h, 0) * .5f) * cell;
                    cy = (cy + quarter + Bits(h, 8) * .5f) * cell;
                    cz = (cz + quarter + Bits(h, 16) * .5f) * cell;
                    V away = Vector256.Sqrt(cx * cx + cy * cy + cz * cz), above = away - one;
                    V circle = Vector256.Create(ball * cell * ball * cell) - above * above;
                    V dx = x * away - cx, dy = y * away - cy, dz = z * away - cz;       // along the surface, near enough
                    V t2 = (dx * dx + dy * dy + dz * dz) / Vector256.Max(circle, Vector256.Create(1e-9f));
                    here &= Vector256.LessThan(t2, Vector256.Create(reach * reach)) & Vector256.GreaterThan(circle, V.Zero);
                    if (Vector256.EqualsAll(here.AsInt32(), I.Zero)) continue;
                    V t = Vector256.Sqrt(t2), shape;
                    if (cones)
                    {
                        V slope = one - t * (1f / reach), mouth = Vector256.Max(one - t2 * 40f, V.Zero);
                        shape = slope * slope - mouth * .25f;
                    }
                    else
                    {
                        V rim = Vector256.Create(.22f), bowl = rim - (one - t2) * 1.5f, skirt = (Vector256.Create(reach) - t) * (1f / (reach - 1f));
                        // A flat floor, with a peak in the middle of the big ones.
                        bowl = Vector256.Max(bowl, Vector256.Create(-.8f) + Vector256.Max(one - t2 * 30f, V.Zero) * (acrossKm > 60f ? .4f : 0f));
                        shape = Vector256.ConditionalSelect(Vector256.LessThan(t, one), bowl, skirt * skirt * skirt * rim);
                    }
                    // Older ones are worn down; and those the ball only grazed are smaller, so shallower too.
                    V strength = (one - age * (.75f / chance)) * Vector256.Sqrt(Vector256.Max(circle, V.Zero)) * (1f / (ball * cell));
                    sum += Vector256.ConditionalSelect(here, shape * strength, V.Zero) * depth;
                }
            }
            return sum;
        }

        /// Eight bits of a hash, as a number from 0 up to 1.
        private static V Bits(I hash, int from) =>
            Vector256.ConvertToSingle(Vector256.ShiftRightLogical(hash, from) & Vector256.Create(255)) * (1f / 256f);

        // ── the planet as a whole ─────────────────────────────────────────────

        /// One thing about the land, over the coarse globe.
        private float[] Globe(Func<Shape, V> of)
        {
            var values = new float[6 * Coarse * Coarse];
            var row = new SphereRow(Coarse);
            for (int face = 0; face < 6; face++)
                for (int j = 0; j < Coarse; j++)
                {
                    row.Place(face, j);
                    for (int i = 0; i < Coarse; i += 8)
                        of(At(row.X[i / 8], row.Y[i / 8], row.Z[i / 8], SphereRow.Finest(Coarse))).CopyTo(values, (face * Coarse + j) * Coarse + i);
                }
            return values;
        }

        /// Samples near a cube's corners are closer together, but not by enough to matter here.
        private static float Percentile(float[] values, float share)
        {
            var sorted = (float[])values.Clone();
            Array.Sort(sorted);
            return sorted[Math.Clamp((int)(share * sorted.Length), 0, sorted.Length - 1)];
        }

        /// How wet each place is, from 0 to 1: wind picks water up from the sea, and drops it on the land, most of all
        /// where the land rises.
        private float[] Rain(float[] heights)
        {
            var rain = new float[heights.Length];
            if (_sea != SeaType.Water) return rain;
            var from = new int[heights.Length];
            var belt = new float[heights.Length];
            for (int face = 0, at = 0; face < 6; face++)
                for (int j = 0; j < Coarse; j++)
                    for (int i = 0; i < Coarse; i++, at++)
                    {
                        var (px, py, pz) = PlanetSurface.OnCube(face, 2f * i / (Coarse - 1) - 1f, 2f * j / (Coarse - 1) - 1f);
                        Vec p = new Vec(px, py, pz).Unit();
                        float a = MathF.Abs(MathF.Asin(Math.Clamp(p.Y, -1f, 1f)));
                        var (toEast, toNorth) = Dunes.Prevailing(p.Y);
                        Vec east = new Vec(p.Z, 0f, -p.X).Unit(), north = p.Cross(east);
                        Vec upwind = p - east * (toEast * .05f) - north * (toNorth * .05f);
                        var (f, u, v) = PlanetSurface.Locate(upwind.X, upwind.Y, upwind.Z);
                        int Sample(float c) => Math.Clamp((int)MathF.Round((c + 1f) / 2f * (Coarse - 1)), 0, Coarse - 1);
                        from[at] = (f * Coarse + Sample(v)) * Coarse + Sample(u);
                        // Air rises, and it rains, on the equator and two thirds of the way to the poles; between, it's dry.
                        belt[at] = .62f + .38f * MathF.Cos(6f * Math.Min(a, 1.05f));
                    }
            var next = new float[rain.Length];
            for (int pass = 0; pass < 40; pass++)
            {
                for (int i = 0; i < rain.Length; i++)
                    next[i] = heights[i] < 0f ? 1f
                        : .965f * rain[from[i]] / (1f + 5f * Math.Max(heights[i] - Math.Max(heights[from[i]], 0f), 0f) / _relief);
                (rain, next) = (next, rain);
            }
            for (int i = 0; i < rain.Length; i++) rain[i] *= belt[i];
            return rain;
        }

        /// The coarse globe's rain at a place, smoothly between its samples.
        private float RainAt(int face, float a, float b)
        {
            float u = (a + 1f) / 2f * (Coarse - 1), v = (b + 1f) / 2f * (Coarse - 1);
            int i = Math.Clamp((int)u, 0, Coarse - 2), j = Math.Clamp((int)v, 0, Coarse - 2), at = (face * Coarse + j) * Coarse + i;
            u -= i; v -= j;
            float top = _rain[at] + (_rain[at + 1] - _rain[at]) * u, bottom = _rain[at + Coarse] + (_rain[at + Coarse + 1] - _rain[at + Coarse]) * u;
            return top + (bottom - top) * v;
        }

        // ── the surface ───────────────────────────────────────────────────────

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        public PlanetSurface Surface(int size)
        {
            var heights = new short[6 * size * size];
            var ground = new GroundType[heights.Length];
            var row = new SphereRow(size);
            float finest = SphereRow.Finest(size);
            Span<float> height = stackalloc float[8], mountain = stackalloc float[8], edge = stackalloc float[8];
            Span<float> patch = stackalloc float[8], wide = stackalloc float[8], north = stackalloc float[8];
            double sea = 0, all = 0;
            for (int face = 0; face < 6; face++)
                for (int j = 0; j < size; j++)
                {
                    row.Place(face, j);
                    float b = 2f * j / (size - 1) - 1f;
                    for (int i = 0; i < size; i += 8)
                    {
                        V x = row.X[i / 8], y = row.Y[i / 8], z = row.Z[i / 8];
                        Shape s = At(x, y, z, finest);
                        (s.Height - Vector256.Create(_level)).CopyTo(height);
                        s.Mountain.CopyTo(mountain);
                        s.Edge.CopyTo(edge);
                        y.CopyTo(north);
                        SphereNoise.Rolling(x, y, z, 7f, finest, _seed + 81, .6f).CopyTo(patch);
                        SphereNoise.Rolling(x, y, z, 1.8f, Math.Min(finest, 60f), _seed + 82).CopyTo(wide);
                        for (int k = 0; k < 8 && i + k < size; k++)
                        {
                            int at = (face * size + j) * size + i + k;
                            float a = 2f * (i + k) / (size - 1) - 1f, h = Math.Clamp(height[k], short.MinValue, short.MaxValue);
                            // Rounded down, so that a sample's height always says which side of sea level it's on.
                            heights[at] = (short)MathF.Floor(h);
                            float rain = _sea == SeaType.Water ? RainAt(face, a, b) : 0f;
                            ground[at] = Ground(h, mountain[k], edge[k], patch[k], wide[k], north[k], rain);
                            double area = 1.0 / Math.Pow(1.0 + a * a + b * b, 1.5);
                            all += area;
                            if (h < 0f && _sea != SeaType.None) sea += area;
                        }
                    }
                }
            return new PlanetSurface(size, _sea, _rock, (float)(sea / all), heights, ground);
        }

        /// How warm a place is in kelvin: colder towards the poles, and up mountains if there's air. `north` is from -1 at the south pole to 1.
        internal float Heat(float north, float height)
        {
            float heat = _temperature + _poles * (.33f - north * north);
            return _air ? heat - 6.5f * _planet.GravitySurface * Math.Max(height, 0f) / 1000f : heat;
        }

        /// Snow lies where it's colder than this. That takes water to make it; otherwise there's only what little freezes out at the poles of a cold world.
        internal float Freezing => _sea == SeaType.Water ? 264f : 172f;

        // ── for LandGenerator ─────────────────────────────────────────────────

        internal SeaType Sea => _sea;
        internal RockType Rock => _rock;
        internal float RadiusKm => _radiusKm;
        internal float Gravity => _planet.GravitySurface;
        internal int Seed => _seed;
        /// Sea level in the same metres for a world and for its past, which have different ones.
        internal float Level => _level;
        /// Whether it's a dry world as it was long ago.
        internal bool Past => _past;
        /// How much of it is under the sea, from 0 to 1.
        internal float SeaShare => _seaShare;
        /// How much of a square of it is, near enough: that goes by places spread over it, and shores move a little when its land is made.
        internal float SeaShareOf(LandSquare square)
        {
            const int each = 16;
            if (_sea == SeaType.None) return 0f;
            Span<float> x = stackalloc float[8], y = stackalloc float[8], z = stackalloc float[8];
            float finest = SphereRow.Finest(square.Across * each);
            int under = 0;
            for (int row = 0; row < each; row++)
                for (int column = 0; column < each; column += 8)
                {
                    for (int i = 0; i < 8; i++)
                    {
                        var (dx, dy, dz) = CubeGrid.Direction(square.Face, (square.Column + (column + i + .5) / each) / square.Across, (square.Row + (row + .5) / each) / square.Across);
                        (x[i], y[i], z[i]) = ((float)dx, (float)dy, (float)dz);
                    }
                    V height = At(Vector256.Create<float>(x), Vector256.Create<float>(y), Vector256.Create<float>(z), finest, craters: false).Height;
                    under += BitOperations.PopCount(Vector256.LessThan(height, Vector256.Create(_level)).ExtractMostSignificantBits());
                }
            return under / (float)(each * each);
        }
        internal AtmosphereType Air => _planet.Atmosphere;
        /// Whether its crust is ice.
        internal bool Icy => _planet.Type == BodyType.Frozen;
        /// Whether it's partly melted.
        internal bool Molten => _planet.Type == BodyType.Lava;
        /// How high the ground is in a direction from its centre, and which way it falls from there, leaving out what's smaller than so many radii.
        internal (float Height, Vector3 Down) Downhill(Vector3 up, float apart)
        {
            Vector3 east = Vector3.Normalize(Vector3.Cross(MathF.Abs(up.Y) < .8f ? Vector3.UnitY : Vector3.UnitX, up)), north = Vector3.Cross(up, east);
            Vector3 a = Vector3.Normalize(up + east * apart), b = Vector3.Normalize(up - east * apart), c = Vector3.Normalize(up + north * apart), d = Vector3.Normalize(up - north * apart);
            V heights = At(Vector256.Create(up.X, a.X, b.X, c.X, d.X, up.X, up.X, up.X), Vector256.Create(up.Y, a.Y, b.Y, c.Y, d.Y, up.Y, up.Y, up.Y),
                Vector256.Create(up.Z, a.Z, b.Z, c.Z, d.Z, up.Z, up.Z, up.Z), 1f / apart, craters: false).Height;
            Vector3 down = east * (heights[2] - heights[1]) + north * (heights[4] - heights[3]);
            return (heights[0] - _level, down.LengthSquared() > 1e-6f ? Vector3.Normalize(down) : east);
        }
        /// How cracked that is, from 0 to 1.
        internal float Cracking => _cracks;
        /// How far eight places are into plains where fresh ice has covered what was there, from 0 to 1. They're the bright ones.
        internal V Fresh(V x, V y, V z) =>
            Vector256.Min(Vector256.Max((SphereNoise.Rolling(x, y, z, 1.8f, 60f, _seed + 82) + SphereNoise.Rolling(x, y, z, 7f, 240f, _seed + 81, .6f) * .4f + Vector256.Create(.08f)) * -7f, V.Zero), V.One);
        /// How thick with craters it is, from 0 to 1.
        internal float Cratering => _craters;
        /// The height of a high mountain, in metres.
        internal float Relief => _relief;

        /// The heights of one row of cells as they'd be without craters, for a world without seas.
        internal void RowUnderCraters(CubeGrid grid, int row, float[] heights, byte[] mountains, byte[] edges)
        {
            int size = grid.Size;
            float[] x = new float[size], y = new float[size], z = new float[size];
            Place(grid, row / size, row % size, x, y, z);
            Span<float> mountain = stackalloc float[8], edge = stackalloc float[8];
            for (int i = 0; i < size; i += 8)
            {
                Shape s = At(Vector256.Create(x, i), Vector256.Create(y, i), Vector256.Create(z, i), size / MathF.PI, craters: false);
                int at = row * size + i;
                (s.Height - Vector256.Create(_level)).CopyTo(heights, at);
                s.Mountain.CopyTo(mountain);
                s.Edge.CopyTo(edge);
                for (int k = 0; k < 8; k++) (mountains[at + k], edges[at + k]) = ((byte)Math.Clamp(mountain[k] * 128f, 0f, 255f), (byte)Math.Clamp(edge[k] * 128f, 0f, 255f));
            }
        }

        /// What the ground of a world without seas is at eight places in directions from its centre, away from mountains; and how much sand has blown there, from 0 to 1.
        internal void Loose(V x, V y, V z, float finest, ReadOnlySpan<float> heights, Span<GroundType> ground, Span<float> sand)
        {
            Span<float> patch = stackalloc float[8], wide = stackalloc float[8], north = stackalloc float[8];
            SphereNoise.Rolling(x, y, z, 7f, finest, _seed + 81, .6f).CopyTo(patch);
            SphereNoise.Rolling(x, y, z, 1.8f, Math.Min(finest, 60f), _seed + 82).CopyTo(wide);
            y.CopyTo(north);
            for (int k = 0; k < 8; k++)
            {
                ground[k] = Ground(heights[k], 0f, 0f, patch[k], wide[k], north[k], 0f);
                // It has blown off the bare plains and lies deepest well inside the sandy ones.
                sand[k] = ground[k] is GroundType.Snow or GroundType.Ice ? 0f : Math.Clamp((wide[k] + .4f * patch[k] - .02f) * 5f, 0f, 1f);
            }
        }

        /// How wet it is in a direction from the planet's centre, from 0 to 1.
        internal float RainAt(float x, float y, float z)
        {
            var (face, a, b) = PlanetSurface.Locate(x, y, z);
            return RainAt(face, a, b);
        }

        /// The directions of the cells of one row, eight to a vector.
        private static void Place(CubeGrid grid, int face, int row, Span<float> x, Span<float> y, Span<float> z)
        {
            for (int i = 0; i < grid.Size; i++) (x[i], y[i], z[i]) = grid.Direction(grid.Index(face, i, row));
        }

        /// The heights of one row of cells, in metres above sea level, counting rows through all the faces; and how much each is mountain and edge, and how wet, from 0 to 255.
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        internal void Row(CubeGrid grid, int row, float[] heights, byte[] mountains, byte[] edges, byte[] rain)
        {
            int size = grid.Size;
            float[] x = new float[size], y = new float[size], z = new float[size];
            Place(grid, row / size, row % size, x, y, z);
            Span<float> mountain = stackalloc float[8], edge = stackalloc float[8], rx = stackalloc float[8], ry = stackalloc float[8], rz = stackalloc float[8];
            for (int i = 0; i < size; i += 8)
            {
                V vx = Vector256.Create(x, i), vy = Vector256.Create(y, i), vz = Vector256.Create(z, i);
                Shape s = At(vx, vy, vz, size / MathF.PI);
                // The rain is only known coarsely, so it's looked up a little to one side or another, or its borders would be straight lines.
                float finest = Math.Min(size / MathF.PI, 120f);
                (vx + SphereNoise.Rolling(vx, vy, vz, 5f, finest, _seed + 93, .6f) * .09f).CopyTo(rx);
                (vy + SphereNoise.Rolling(vx, vy, vz, 5f, finest, _seed + 94, .6f) * .09f).CopyTo(ry);
                (vz + SphereNoise.Rolling(vx, vy, vz, 5f, finest, _seed + 95, .6f) * .09f).CopyTo(rz);
                int at = row * size + i;
                Hills(s.Height - Vector256.Create(_level), Vector256.Create(x, i), Vector256.Create(y, i), Vector256.Create(z, i), size / MathF.PI).CopyTo(heights, at);
                s.Mountain.CopyTo(mountain);
                s.Edge.CopyTo(edge);
                for (int k = 0; k < 8; k++)
                {
                    mountains[at + k] = (byte)Math.Clamp(mountain[k] * 128f, 0f, 255f);
                    edges[at + k] = (byte)Math.Clamp(edge[k] * 128f, 0f, 255f);
                    var (face, a, b) = PlanetSurface.Locate(rx[k], ry[k], rz[k]);
                    rain[at + k] = (byte)Math.Clamp(RainAt(face, a, b) * 255f, 0f, 255f);
                }
            }
        }

        /// The cells near those of one row, each up to a cell and a half (of `width`, in radii) to one side, smoothly from one to the next.
        internal void Bent(CubeGrid grid, int row, float width, int[] cells)
        {
            int size = grid.Size;
            float[] x = new float[size], y = new float[size], z = new float[size];
            Place(grid, row / size, row % size, x, y, z);
            float often = 1f / (3.5f * width);
            for (int i = 0; i < size; i += 8)
            {
                V vx = Vector256.Create(x, i), vy = Vector256.Create(y, i), vz = Vector256.Create(z, i), sx = vx * often, sy = vy * often, sz = vz * often;
                (vx + SphereNoise.Noise(sx, sy, sz, _seed + 96 + size) * (width * 2.6f)).CopyTo(x, i);
                (vy + SphereNoise.Noise(sx, sy, sz, _seed + 97 + size) * (width * 2.6f)).CopyTo(y, i);
                (vz + SphereNoise.Noise(sx, sy, sz, _seed + 98 + size) * (width * 2.6f)).CopyTo(z, i);
            }
            for (int i = 0; i < size; i++) cells[i] = grid.At(x[i], y[i], z[i]);
        }

        /// The land with hills on it, for rivers to find their way between: from far off it's too smooth to need them. The highest
        /// peaks are brought down, as rock can't hold up any that stand so far above the rest.
        private V Hills(V height, V x, V y, V z, float finest)
        {
            V one = V.One, zero = V.Zero;
            V over = Vector256.Max(height - Vector256.Create(_relief * .5f), zero);
            height -= over - over / (one + over * (1f / (_relief * .8f)));
            V rough = SphereNoise.Rolling(x, y, z, 26f, finest, _seed + 91, .62f), uneven = SphereNoise.Noise(x * 6f, y * 6f, z * 6f, _seed + 92) + Vector256.Create(.75f);
            V high = Vector256.Min(Vector256.Max(height, zero) * .3f, Vector256.Create(_relief * .13f));
            V deep = Vector256.Min(Vector256.Max(-height, zero) * .06f, Vector256.Create(150f));
            return height + rough * uneven * (Vector256.Create(90f) + high + deep);
        }

        /// What the ground is along one row of cells, for the heights they have now. Worlds without seas have no rain either.
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        internal void RowGround(CubeGrid grid, int row, float[] heights, byte[] mountains, byte[] edges, byte[]? rain, bool[]? sea, GroundType[] ground)
        {
            int size = grid.Size;
            float[] x = new float[size], y = new float[size], z = new float[size];
            Place(grid, row / size, row % size, x, y, z);
            Span<float> patch = stackalloc float[8], wide = stackalloc float[8];
            float finest = size / MathF.PI;
            for (int i = 0; i < size; i += 8)
            {
                V vx = Vector256.Create(x, i), vy = Vector256.Create(y, i), vz = Vector256.Create(z, i);
                SphereNoise.Rolling(vx, vy, vz, 7f, finest, _seed + 81, .6f).CopyTo(patch);
                SphereNoise.Rolling(vx, vy, vz, 1.8f, Math.Min(finest, 60f), _seed + 82).CopyTo(wide);
                for (int k = 0; k < 8; k++)
                {
                    int at = row * size + i + k;
                    float height = sea == null ? heights[at] : sea[at] ? Math.Min(heights[at], -1f) : Math.Max(heights[at], 0f);
                    ground[at] = Ground(height, mountains[at] / 128f, edges[at] / 128f, patch[k], wide[k], y[i + k], rain == null ? 0f : rain[at] / 255f);
                }
            }
        }

        /// What the ground is. `patch` and `wide` are noise, fine and coarse, that keep borders from being smooth lines.
        private GroundType Ground(float height, float mountain, float edge, float patch, float wide, float north, float rain)
        {
            bool under = height < 0f && _sea != SeaType.None;
            float heat = Heat(north, under ? 0f : height) + 5f * patch;
            float mottled = wide + .4f * patch;

            switch (_planet.Type)
            {
                case BodyType.Lava:
                    if (under || edge > .97f + .1f * patch) return GroundType.Lava;
                    return mottled > .12f ? GroundType.Dust : GroundType.Rock;
                case BodyType.Airless:
                    if (heat < 130f && north * north > .6f + .3f * patch) return GroundType.Ice;
                    // Dark plains where lava once filled the low ground, and pale rubble on the rest.
                    return mottled - height / _relief * .5f > .2f ? GroundType.Rock : GroundType.Dust;
                case BodyType.Frozen:
                    if (edge > .45f + .5f * patch || mottled > .33f) return GroundType.Dust;
                    return mottled < -.2f || _air && north * north > .5f ? GroundType.Snow : GroundType.Ice;
            }
            if (under) return heat < 266f ? GroundType.Ice : GroundType.Water;
            if (heat < Freezing) return heat < Freezing - 12f && mountain < .2f ? GroundType.Ice : GroundType.Snow;
            if (mountain > .33f + .15f * patch) return GroundType.Rock;
            rain += .22f * patch + .1f * wide;
            if (_plants && heat < 318f)
            {
                if (rain > .42f && heat > 274f) return GroundType.Forest;
                if (rain > .17f) return GroundType.Grass;
            }
            if (_sea == SeaType.Water && rain > .07f) return GroundType.Soil;
            return mottled > .05f ? GroundType.Sand : mottled < -.25f ? GroundType.Rock : GroundType.Dust;
        }
    }

    // ── chance ────────────────────────────────────────────────────────────

    internal static ulong Next(ref ulong s)
    {
        s += 0x9e3779b97f4a7c15UL;
        ulong x = s;
        x = (x ^ (x >> 30)) * 0xbf58476d1ce4e5b9UL;
        x = (x ^ (x >> 27)) * 0x94d049bb133111ebUL;
        return x ^ (x >> 31);
    }

    /// From the planet's orbit and mass, as its moons are, but not in step with them.
    internal static ulong Seed(StarSystemBody planet) =>
        (uint)BitConverter.SingleToInt32Bits(planet.OrbitAu) * 0x9e3779b97f4a7c15UL
        ^ (uint)BitConverter.SingleToInt32Bits(planet.MassEarth) * 0x517cc1b727220a95UL ^ 0x5ca1ab1e0ddba11UL;
}
