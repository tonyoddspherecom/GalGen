using System.Numerics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using UniverseGen.Generation;
using UniverseGen.Models;

namespace UniverseGen.Tests;

/// <summary>The land of dry worlds with air: old river beds, dunes and worn craters.</summary>
public class DryTests
{
    private static readonly DryGenerator Generator = new();

    private static StarSystemBody Planet(BodyType type = BodyType.Desert, AtmosphereType air = AtmosphereType.Thin, float orbit = 1f, float heat = 300f, float radius = .8f) =>
        new("Test b", type, air, SurfaceType.Flat, orbit, radius * radius * radius, radius, heat, radius, 0, false, false);

    private static readonly StarSystemBody Wet = Enumerable.Range(0, 99).Select(i => Planet(orbit: 1 + i * .1f)).First(DryGenerator.HadRivers);
    private static readonly StarSystemBody Never = Planet(BodyType.Terrestrial, AtmosphereType.Toxic, .3f, 700f);

    /// A planet with a Land, a Ground and a Site in it, made with fewer points than the real thing.
    private sealed class Lands(StarSystemBody planet, Func<PlanetLand, Vector3> where)
    {
        public StarSystemBody Planet => planet;
        private LandSquare Square(LandStep step)
        {
            Vector3 at = where(Whole.Value);
            return LandSquare.At(at.X, at.Y, at.Z, LandSquare.AcrossFace(Whole.Value.RadiusKm, step), 512);
        }
        public readonly Lazy<PlanetLand> Whole = new(() => Generator.Generate(planet, 256, 5, 4));
        public Lazy<LandPatch> Land => _land ??= new(() => FromPlanet(Square(LandStep.Land)));
        public Lazy<LandPatch> Ground => _ground ??= new(() => FromLand(Square(LandStep.Ground)));
        public Lazy<LandPatch> Site => _site ??= new(() => FromGround(Square(LandStep.Site)));
        private Lazy<LandPatch>? _land, _ground, _site;
        private readonly Dictionary<LandSquare, LandPatch> _made = [];

        public LandPatch FromPlanet(LandSquare square) => Made(square, () => Generator.Generate(planet, Whole.Value, square, 4, 4));
        public LandPatch FromLand(LandSquare square) => Made(square, () => Generator.Generate(planet, [.. square.Needs(LandSquare.AcrossFace(Whole.Value.RadiusKm, LandStep.Land), 512).Select(FromPlanet)], square, 4, 4));
        public LandPatch FromGround(LandSquare square) => Made(square, () => Generator.Generate(planet, [.. square.Needs(LandSquare.AcrossFace(Whole.Value.RadiusKm, LandStep.Ground), 512).Select(FromLand)], square, 4, 4));

        private LandPatch Made(LandSquare square, Func<LandPatch> make)
        {
            lock (_made) return _made.TryGetValue(square, out LandPatch? land) ? land : _made[square] = make();
        }
    }

    /// Where a great river ran, and where there's most sand.
    private static readonly Lands Old = new(Wet, land => At(land, c => land.Past!.InSea(c) ? 0 : land.Past.Flow[c]));
    private static readonly Lands Sandy = new(Never, land => At(land, c => land.Past!.Sand![c] - Math.Abs(land.Grid.Direction(c).Y) * 9));

    private static Vector3 At(PlanetLand land, Func<int, double> good)
    {
        var (x, y, z) = land.Grid.Direction(Enumerable.Range(0, land.Grid.Count).MaxBy(good));
        return new(x, y, z);
    }

    private static string Fingerprint(LandPatch land)
    {
        byte[] all = [.. MemoryMarshal.AsBytes<float>(land.Heights), .. MemoryMarshal.AsBytes<GroundType>(land.Ground)];
        return Convert.ToHexString(MD5.HashData(all));
    }

    [Fact]
    public void Only_dry_rock_and_sand_with_air_suits()
    {
        foreach (BodyType type in Enum.GetValues<BodyType>())
            foreach (AtmosphereType air in Enum.GetValues<AtmosphereType>())
            {
                StarSystemBody planet = Planet(type, air);
                bool suits = DryGenerator.Suits(planet);
                // Each planet has one kind of land at most.
                Assert.True((suits ? 1 : 0) + (AirlessGenerator.Suits(planet) ? 1 : 0) + (type is BodyType.Terrestrial or BodyType.Desert && LandGenerator.HasRivers(planet) ? 1 : 0) <= 1);
                if (type is not (BodyType.Terrestrial or BodyType.Desert) || air == AtmosphereType.None) Assert.False(suits);
                if (!suits) Assert.False(DryGenerator.HadRivers(planet));
            }
        Assert.True(DryGenerator.Suits(Wet) && DryGenerator.Suits(Never));
        Assert.Throws<ArgumentException>(() => Generator.Generate(Planet(air: AtmosphereType.None), 64));
        Assert.Throws<ArgumentOutOfRangeException>(() => Generator.Generate(Wet, 100));
        // What's drawn isn't enough to go on.
        PlanetLand land = Old.Whole.Value;
        var bare = new PlanetLand(land.Grid, land.Sea, land.Rock, land.RadiusKm, land.Heights, land.Cover, land.Flow, land.Downstream, land.Ground);
        Assert.Throws<ArgumentException>(() => Generator.Generate(Wet, bare, Old.Land.Value.Square));
    }

    [Fact]
    public void Some_had_rivers_but_no_very_hot_ones()
    {
        StarSystemBody[] planets = [.. Enumerable.Range(0, 400).Select(i => Planet(orbit: 1 + i * .01f))];
        Assert.InRange(planets.Count(DryGenerator.HadRivers), 200, 300);
        Assert.DoesNotContain(planets, p => DryGenerator.HadRivers(Planet(orbit: p.OrbitAu, heat: 600f)));
    }

    [Fact]
    public void There_is_no_water_left()
    {
        foreach (Lands lands in new[] { Old, Sandy })
        {
            PlanetLand whole = lands.Whole.Value;
            Assert.Equal(SeaType.None, whole.Sea);
            Assert.DoesNotContain(whole.Flow, f => f != 0);
            Assert.DoesNotContain(whole.Cover, c => c != 0);
            Assert.DoesNotContain(whole.Ground, g => g is not (GroundType.Rock or GroundType.Dust or GroundType.Sand or GroundType.Ice or GroundType.Snow));
            foreach (LandPatch patch in new[] { lands.Land.Value, lands.Ground.Value, lands.Site.Value })
            {
                Assert.DoesNotContain(true, patch.Sea);
                Assert.DoesNotContain(patch.Cover, c => c != 0f);
                Assert.DoesNotContain(patch.Flow, f => f != 0);
                Assert.DoesNotContain(patch.Ground, g => g is not (GroundType.Rock or GroundType.Dust or GroundType.Sand or GroundType.Ice or GroundType.Snow));
                Assert.All(patch.Heights, h => Assert.True(float.IsFinite(h)));
            }
        }
    }

    [Fact]
    public void It_matches_the_quick_surface()
    {
        foreach (Lands lands in new[] { Old, Sandy })
        {
            PlanetLand land = lands.Whole.Value;
            PlanetSurface quick = new WorldGenerator().Generate(lands.Planet, 128)!;
            double a = 0, b = 0, aa = 0, bb = 0, ab = 0;
            int count = 0;
            for (int cell = 0; cell < land.Grid.Count; cell += 7, count++)
            {
                var (x, y, z) = land.Grid.Direction(cell);
                double h = land.Heights[cell], q = quick.Heights[quick.IndexAt(x, y, z)];
                (a, b, aa, bb, ab) = (a + h, b + q, aa + h * h, bb + q * q, ab + h * q);
            }
            double alike = (ab - a * b / count) / Math.Sqrt((aa - a * a / count) * (bb - b * b / count));
            Assert.True(alike > .75, $"Only {alike:0.00} alike");
            Assert.True(Math.Abs(a - b) / count < 250, $"{(a - b) / count:0} m higher");
        }
    }

    /// What was a river is still a valley, and it still goes down to where the sea was.
    [Fact]
    public void Rivers_have_left_their_valleys()
    {
        PlanetLand land = Old.Whole.Value, past = land.Past!;
        int rivers = 0, lower = 0;
        for (int cell = 0; cell < land.Grid.Count; cell++)
        {
            if (past.InSea(cell) || past.Flow[cell] < 110 || past.Downstream[cell] == PlanetLand.Nowhere) continue;
            int way = past.Downstream[cell];
            rivers++;
            if (land.Heights[land.Grid.Next(cell, way + 2 & 7)] + land.Heights[land.Grid.Next(cell, way + 6 & 7)] > 2 * land.Heights[cell]) lower++;
        }
        Assert.True(rivers > 200 && lower > rivers * .7, $"{lower} of {rivers} are lower than what's beside them");
        // A river bed is there at each step, sandy and without water.
        foreach (LandPatch patch in new[] { Old.Land.Value, Old.Ground.Value })
            Assert.Contains(Enumerable.Range(0, patch.Ground.Length), i => patch.Past!.Cover[i] > 0 && !patch.Past.Sea[i] && patch.Ground[i] is GroundType.Sand or GroundType.Dust);
        Assert.Null(Sandy.Whole.Value.Past!.Flow.Cast<byte?>().FirstOrDefault(f => f != 0));
    }

    /// Their beds used to be built up to where rivers stand in the bigger land, even where the ground is lower, which left walls across it.
    [Fact]
    public void Old_rivers_are_not_walls()
    {
        StarSystemBody planet = Planet(orbit: 1 + 3 * .1f);
        Assert.True(DryGenerator.HadRivers(planet));
        LandPatch land = new Lands(planet, whole => At(whole, c => whole.Past!.InSea(c) ? 0 : whole.Past.Flow[c])).Site.Value;
        int size = land.Size, walls = 0;
        for (int row = 2; row < size - 2; row++)
            for (int column = 2; column < size - 2; column++)
            {
                int point = row * size + column;
                // Higher than what's two points away on both sides, by as much as it's far from them.
                if (new[] { 1, size, size + 1, size - 1 }.Any(on => land.Heights[point] - Math.Max(land.Heights[point - 2 * on], land.Heights[point + 2 * on]) > land.Metres * (on is 1 || on == size ? 1f : 1.4142f))) walls++;
            }
        Assert.InRange(walls, 0, 20);
    }

    [Fact]
    public void Sand_makes_dunes()
    {
        LandPatch land = Sandy.Site.Value;
        // They cover it, and are as high as dunes are, but no steeper than sand can lie, but for where some meet.
        Assert.True(land.Ground.Count(g => g == GroundType.Sand) > land.Ground.Length * .8);
        Assert.True(land.Heights.Max() - land.Heights.Min() > 15);
        int steep = 0;
        for (int i = 0; i < land.Heights.Length - 1; i++)
            if (i % land.Size < land.Size - 1 && Math.Abs(land.Heights[i + 1] - land.Heights[i]) > .75 * land.Metres) steep++;
        Assert.True(steep < land.Heights.Length * .01, $"{steep} of {land.Heights.Length} are too steep");
    }

    /// The ground bends no more from one square to the next than it does inside them.
    [Fact]
    public void Squares_meet()
    {
        void Meet(LandPatch one, Func<LandSquare, LandPatch> make)
        {
            foreach (int way in new[] { 0, 2 })
            {
                LandPatch two = make(one.Square.Next(way)!.Value);
                int size = one.Size, step = way == 0 ? 1 : size;
                double over = 0, inside = 0;
                for (int i = 0; i < size; i++)
                {
                    int a = way == 0 ? i * size + size - 1 : (size - 1) * size + i, b = way == 0 ? i * size : i;
                    over += Math.Abs(one.Heights[a - step] - 2 * one.Heights[a] + two.Heights[b]) + Math.Abs(one.Heights[a] - 2 * two.Heights[b] + two.Heights[b + step]);
                    inside += Math.Abs(one.Heights[a] - 2 * one.Heights[a - step] + one.Heights[a - 2 * step]) + Math.Abs(two.Heights[b] - 2 * two.Heights[b + step] + two.Heights[b + 2 * step]);
                }
                Assert.True(over < inside * 1.35, $"{one.Metres:0} m, way {way}: bends {over / inside:0.00} times as much over the edge");
            }
        }
        foreach (Lands lands in new[] { Old, Sandy })
        {
            Meet(lands.Land.Value, lands.FromPlanet);
            Meet(lands.Ground.Value, lands.FromLand);
            Meet(lands.Site.Value, lands.FromGround);
        }
    }

    /// Each tile finds the dunes near it for itself, so two that overlap have to agree on them.
    [Fact]
    public void Overlapping_tiles_have_the_same_dunes()
    {
        var world = new WorldGenerator.World(Never);
        double radius = world.RadiusKm * 1000;
        var dunes = new Dunes(world);
        const int half = Craters.Side / 2;
        int some = 0;
        foreach (double metres in new[] { 200.0, 25, 1 })
            foreach (float sand in new[] { .3f, 1f })
                Parallel.For(0, 150, n =>
                {
                    double step = metres / radius, u = (n % 15 - 7) * .12, v = (n / 15 - 5) * .15;
                    float[] At(int columns, bool rock)
                    {
                        var tile = new Craters.Tile();
                        tile.Place((c, r) =>
                        {
                            double x = u + (c + columns) * step, y = v + r * step, l = Math.Sqrt(x * x + y * y + 1);
                            return (x / l, y / l, 1 / l);
                        }, radius);
                        float[] much = new float[Craters.Points], thick = new float[Craters.Points];
                        Array.Fill(much, rock ? 0f : sand);
                        if (rock) dunes.Carve(tile, metres, much, thick); else dunes.Blow(tile, metres, much, thick);
                        return thick;
                    }
                    foreach (bool rock in new[] { false, true })
                    {
                        float[] one = At(0, rock), two = At(half, rock);
                        if (one.Max() > 1) Interlocked.Increment(ref some);
                        for (int row = 0; row < Craters.Side; row++)
                            for (int column = 0; column < half; column++)
                            {
                                float a = one[row * Craters.Side + half + column], b = two[row * Craters.Side + column];
                                Assert.True(Math.Abs(a - b) < metres * .002 + .05, $"{metres} m apart, tile {n}: {a} and {b}");
                            }
                    }
                });
        Assert.True(some > 300, $"Only {some} had any");
    }

    [Fact]
    public void Air_keeps_small_craters_away()
    {
        // The same planet but for its air, so with the same craters but for those that never landed.
        int Hollows(AtmosphereType air)
        {
            var world = new WorldGenerator.World(Planet(BodyType.Terrestrial, air, heat: 700f));
            var craters = new Craters(world);
            double radius = world.RadiusKm * 1000;
            int found = 0;
            for (int n = 0; n < 60; n++)
            {
                var tile = new Craters.Tile();
                double u = (n % 8 - 4) * .1, v = (n / 8 - 4) * .1, step = 5 / radius;
                tile.Place((c, r) => { double x = u + c * step, y = v + r * step, l = Math.Sqrt(x * x + y * y + 1); return (x / l, y / l, 1 / l); }, radius);
                craters.Dig(tile, 5, false);
                found += tile.Pits.Count;
            }
            return found;
        }
        int none = Hollows(AtmosphereType.None), thin = Hollows(AtmosphereType.Thin), thick = Hollows(AtmosphereType.Toxic);
        Assert.True(none > 2 * thin && thin > 2 * thick, $"{none}, {thin}, {thick}");
    }

    [Fact]
    public void It_comes_out_the_same_however_many_threads_make_it()
    {
        foreach (Lands lands in new[] { Old, Sandy })
        {
            LandPatch land = lands.Land.Value, again = Generator.Generate(lands.Planet, lands.Whole.Value, land.Square, 4, 1);
            Assert.Equal(Fingerprint(land), Fingerprint(again));
            Assert.Equal(land.Past!.Sand, again.Past!.Sand);
        }
        PlanetLand whole = Generator.Generate(Never, 256, 5, 1);
        Assert.Equal(Sandy.Whole.Value.Heights, whole.Heights);
        Assert.Equal(Sandy.Whole.Value.Ground, whole.Ground);
    }

    /// If this fails on purpose, change LandJobs.Version, or servers will mix old land with new.
    [Fact]
    public void Land_does_not_change_by_accident()
    {
        Assert.Equal("40352FABE30AF0BF7A8C05BCD22D8363", Fingerprint(Old.Site.Value));
        Assert.Equal("CCC62CEA5E8FC122BE9D107E9C509869", Fingerprint(Sandy.Site.Value));
    }

    [Fact]
    public void Progress_reaches_the_end_and_it_can_be_stopped()
    {
        foreach (StarSystemBody planet in new[] { Wet, Never })
        {
            var told = new List<float>();
            Generator.Generate(planet, 64, 1, 1, new Teller(told));
            Assert.Equal(1f, told[^1]);
            Assert.Equal(told.Order(), told);
            using var stop = new CancellationTokenSource();
            stop.Cancel();
            Assert.ThrowsAny<OperationCanceledException>(() => Generator.Generate(planet, 64, 1, 1, null, stop.Token));
        }
    }

    private sealed class Teller(List<float> told) : IProgress<float> { public void Report(float value) => told.Add(value); }
}
