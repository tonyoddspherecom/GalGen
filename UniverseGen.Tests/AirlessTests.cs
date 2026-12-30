using System.Runtime.InteropServices;
using System.Security.Cryptography;
using UniverseGen.Generation;
using UniverseGen.Models;

namespace UniverseGen.Tests;

/// <summary>The land of planets and moons of bare rock.</summary>
public class AirlessTests
{
    private static readonly AirlessGenerator Generator = new();

    private static StarSystemBody Planet(BodyType type, AtmosphereType air = AtmosphereType.None, float radius = .6f, float orbit = .5f) =>
        new("Test b", type, air, type == BodyType.Terrestrial ? SurfaceType.Mountainous : SurfaceType.Cratered, orbit, radius * radius * radius, radius, 330f, radius, 1, false, false);

    private static StarSystemBody Moon(float radiusKm) => WorldGenerator.AsPlanet(Planet(BodyType.Terrestrial, AtmosphereType.Breathable, 1f), new Moon("I", 60f, radiusKm, MoonType.Rocky));

    /// A moon like the Earth's, with a Land, a Ground and a Site in it.
    private static readonly StarSystemBody Home = Moon(1737f);
    private static readonly Lazy<PlanetLand> Whole = new(() => Generator.Generate(Home, 256, 4));
    private static readonly LandSquare LandAt = LandSquare.Land(1737f, .3, .2, 1) with { Size = 512 };
    private static readonly LandSquare GroundAt = Inside(LandAt, LandStep.Ground), SiteAt = Inside(GroundAt, LandStep.Site);
    private static readonly Lazy<LandPatch> Land = new(() => FromPlanet(LandAt)), Ground = new(() => FromLand(GroundAt)), Site = new(() => FromGround(SiteAt));

    /// The square in the middle of a bigger one, which is all that it needs.
    private static LandSquare Inside(LandSquare square, LandStep step)
    {
        int across = LandSquare.AcrossFace(1737f, step), each = across / square.Across;
        return new(square.Face, square.Column * each + each / 2, square.Row * each + each / 2, across, 512);
    }

    private static LandPatch FromPlanet(LandSquare square) => Generator.Generate(Home, Whole.Value, square, 4);
    private static LandPatch FromLand(LandSquare square) => Generator.Generate(Home, [Land.Value], square, 4);
    private static LandPatch FromGround(LandSquare square) => Generator.Generate(Home, [Ground.Value], square, 4);

    private static string Fingerprint(LandPatch land)
    {
        byte[] all = [.. MemoryMarshal.AsBytes<float>(land.Heights), .. MemoryMarshal.AsBytes<GroundType>(land.Ground)];
        return Convert.ToHexString(MD5.HashData(all));
    }

    [Fact]
    public void Only_bare_rock_without_air_suits()
    {
        foreach (BodyType type in Enum.GetValues<BodyType>())
        {
            Assert.Equal(type is BodyType.Airless or BodyType.Terrestrial or BodyType.Desert, AirlessGenerator.Suits(Planet(type)));
            Assert.False(AirlessGenerator.Suits(Planet(type, AtmosphereType.Thin)));
            // Never both.
            Assert.False(AirlessGenerator.Suits(Planet(type)) && LandGenerator.HasRivers(Planet(type)));
        }
        Assert.True(AirlessGenerator.Suits(Home));
        Assert.Throws<ArgumentException>(() => Generator.Generate(Planet(BodyType.Frozen), 64));
        Assert.Throws<ArgumentOutOfRangeException>(() => Generator.Generate(Home, 100));
        Assert.Throws<ArgumentOutOfRangeException>(() => Generator.Generate(Home, Whole.Value, LandAt with { Size = 100 }));
    }

    [Fact]
    public void Nothing_is_wet_or_under_the_sea()
    {
        PlanetLand land = Whole.Value;
        Assert.Equal(SeaType.None, land.Sea);
        Assert.DoesNotContain(land.Flow, f => f != 0);
        Assert.DoesNotContain(Enumerable.Range(0, land.Grid.Count), land.InSea);
        Assert.DoesNotContain(land.Ground, g => g is GroundType.Water or GroundType.Soil or GroundType.Grass or GroundType.Forest or GroundType.Lava);
        foreach (LandPatch patch in new[] { Land.Value, Ground.Value, Site.Value })
        {
            Assert.DoesNotContain(true, patch.Sea);
            Assert.DoesNotContain(patch.Cover, c => c != 0f);
            Assert.DoesNotContain(patch.Ground, g => g is not (GroundType.Rock or GroundType.Dust or GroundType.Sand or GroundType.Ice or GroundType.Snow));
            Assert.All(patch.Heights, h => Assert.True(float.IsFinite(h)));
        }
    }

    /// It's the same planet as is flown past: basins and plains are where they were.
    [Fact]
    public void It_matches_the_quick_surface()
    {
        PlanetLand land = Whole.Value;
        PlanetSurface quick = new WorldGenerator().Generate(Home, 128)!;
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
    }

    /// Every step keeps to the shape of the one before.
    [Fact]
    public void Smaller_squares_fit_the_bigger_ones()
    {
        void Fits(ILand from, LandPatch to, double most)
        {
            double apart = 0, mean = 0, spread = 0;
            var heights = new List<double>();
            for (int point = 0; point < to.Heights.Length; point += 5)
            {
                var (x, y, z) = to.Direction(point);
                var (face, column, row) = CubeGrid.Locate(x, y, z);
                double height = from.Height(from.Find(face, column * from.Total, row * from.Total).Cell);
                heights.Add(height);
                apart += Math.Abs(to.Heights[point] - height);
            }
            mean = heights.Average();
            spread = heights.Average(h => Math.Abs(h - mean));
            Assert.True(apart / heights.Count < most * spread, $"{to.Metres:0} m: {apart / heights.Count:0.0} m apart, in land that varies by {spread:0.0}");
        }
        Fits(Whole.Value, Land.Value, .5);
        Fits(new LandMosaic(GroundAt, [Land.Value]), Ground.Value, .5);
        Fits(new LandMosaic(SiteAt, [Ground.Value]), Site.Value, .5);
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
                Assert.True(over < inside * 1.25, $"{one.Metres:0} m, way {way}: bends {over / inside:0.00} times as much over the edge");
            }
        }
        Meet(Land.Value, FromPlanet);
        Meet(Ground.Value, FromLand);
        Meet(Site.Value, FromGround);
    }

    /// Over the edge of a face too, where the next one's points run another way, and at the corner where only three meet.
    [Fact]
    public void Squares_meet_over_the_edges_of_faces()
    {
        int across = LandAt.Across;
        LandPatch one = FromPlanet(new LandSquare(0, across - 1, across - 1, across, 512));
        foreach (int way in new[] { 0, 2 })
        {
            LandPatch two = FromPlanet(one.Square.Next(way)!.Value);
            var there = new Dictionary<(long, long, long), int>();
            // The nearest point of the other one along the edge.
            double most = 0, steps = 0, usual = 0;
            int size = one.Size;
            for (int i = 8; i < size - 8; i += 3)
            {
                int a = way == 0 ? i * size + size - 1 : (size - 1) * size + i;
                var (x, y, z) = one.Direction(a);
                double near = double.MaxValue;
                int best = 0;
                for (int j = 0; j < size; j++)
                    foreach (int b in new[] { j, (size - 1) * size + j, j * size, j * size + size - 1 })
                    {
                        var (u, v, w) = two.Direction(b);
                        double d = (u - x) * (u - x) + (v - y) * (v - y) + (w - z) * (w - z);
                        if (d < near) (near, best) = (d, b);
                    }
                Assert.True(Math.Sqrt(near) * 1737e3 < one.Metres * 1.6, "They aren't side by side.");
                steps += Math.Abs(one.Heights[a] - two.Heights[best]);
                usual += Math.Abs(one.Heights[a] - one.Heights[a - (way == 0 ? 1 : size)]);
                most = Math.Max(most, Math.Abs(one.Heights[a] - two.Heights[best]));
            }
            Assert.True(steps < usual * 1.4, $"Way {way}: steps of {steps / usual:0.00} times the usual, and up to {most:0} m");
        }
    }

    /// Tiles are made on their own, so one that didn't know of a crater would show as a straight line.
    [Fact]
    public void There_are_no_lines_between_tiles()
    {
        foreach (LandPatch land in new[] { Land.Value, Ground.Value, Site.Value })
        {
            double between = 0, inside = 0;
            int size = land.Size, lines = size / Craters.Side - 1;
            for (int i = 0; i < size; i++)
                for (int j = 2; j < size - 1; j++)
                {
                    double Bend(int step, int at) => Math.Abs(land.Heights[at - 2 * step] - 3 * land.Heights[at - step] + 3 * land.Heights[at] - land.Heights[at + step]);
                    double bend = Bend(1, i * size + j) + Bend(size, j * size + i);
                    if (j % Craters.Side == 0) between += bend / lines; else inside += bend / (size - 3 - lines);
                }
            Assert.True(between < inside * 1.12, $"{land.Metres:0} m: {between / inside:0.00} times as rough between tiles");
        }
    }

    /// Each tile finds the craters near it for itself, so two that overlap have to agree on all of them, and which have buried which.
    [Fact]
    public void Overlapping_tiles_have_the_same_craters()
    {
        var world = new WorldGenerator.World(Home);
        double radius = world.RadiusKm * 1000;
        var craters = new Craters(world);
        const int half = Craters.Side / 2;
        foreach (double metres in new[] { 2000.0, 500, 25 })
            Parallel.For(0, 400, n =>
            {
                double step = metres / radius, u = (n % 20 - 10) * .09, v = (n / 20 - 10) * .09;
                Craters.Tile At(int columns)
                {
                    var tile = new Craters.Tile();
                    tile.Place((c, r) =>
                    {
                        double x = u + (c + columns) * step, y = v + r * step, l = Math.Sqrt(x * x + y * y + 1);
                        return (x / l, y / l, 1 / l);
                    }, radius);
                    craters.Dig(tile, metres, false);
                    return tile;
                }
                Craters.Tile one = At(0), two = At(half);
                for (int row = 0; row < Craters.Side; row++)
                    for (int column = 0; column < half; column++)
                    {
                        float a = one.Height[row * Craters.Side + half + column], b = two.Height[row * Craters.Side + column];
                        Assert.True(Math.Abs(a - b) < metres * .0005 + .01, $"{metres} m apart, tile {n}: {a} and {b}");
                    }
            });
    }

    [Fact]
    public void There_are_craters_of_every_size_and_boulders()
    {
        // Rough at every step, next to how far apart its points are.
        foreach (LandPatch land in new[] { Land.Value, Ground.Value, Site.Value })
        {
            double steep = 0;
            for (int i = 1; i < land.Heights.Length; i++) steep += Math.Abs(land.Heights[i] - land.Heights[i - 1]) / land.Metres;
            Assert.InRange(steep / land.Heights.Length, .02, .4);
        }
        // Hollows with nothing lower next to them are the middles of craters.
        foreach (LandPatch land in new[] { Land.Value, Ground.Value })
        {
            int hollows = 0, size = land.Size;
            for (int row = 3; row < size - 3; row++)
                for (int column = 3; column < size - 3; column++)
                {
                    bool lowest = true;
                    for (int r = -3; r <= 3 && lowest; r++)
                        for (int c = -3; c <= 3 && lowest; c++)
                            lowest = land.Heights[(row + r) * size + column + c] >= land.Heights[row * size + column];
                    if (lowest) hollows++;
                }
            Assert.InRange(hollows / (size * (double)size), .001, .02);
        }
    }

    [Fact]
    public void It_comes_out_the_same_however_many_threads_make_it()
    {
        Assert.Equal(Fingerprint(Land.Value), Fingerprint(Generator.Generate(Home, Whole.Value, LandAt, 1)));
        PlanetLand again = Generator.Generate(Home, 256, 1);
        Assert.Equal(Whole.Value.Heights, again.Heights);
        Assert.Equal(Whole.Value.Ground, again.Ground);
    }

    /// If this fails on purpose, change LandJobs.Version, or servers will mix old land with new.
    [Fact]
    public void Land_does_not_change_by_accident() => Assert.Equal("A4F34B03CD7544D786A6EE4E6940ADC8", Fingerprint(Site.Value));

    [Fact]
    public void Small_moons_have_fewer_squares_not_finer_ones()
    {
        foreach (float radius in new[] { 200f, 400f, 700f, 1000f, 1737f, 6371f })
        {
            int lands = LandSquare.AcrossFace(radius, LandStep.Land), grounds = LandSquare.AcrossFace(radius, LandStep.Ground), sites = LandSquare.AcrossFace(radius, LandStep.Site);
            Assert.InRange(new LandSquare(0, 0, 0, grounds, LandSquare.GroundSize).Metres(radius), 18, 32);
            Assert.InRange(new LandSquare(0, 0, 0, sites, LandSquare.SiteSize).Metres(radius), .75, 1.35);
            Assert.True(lands > 0 && sites == grounds * LandSquare.SitesInGround);
            if (lands > 1) Assert.Equal(lands * LandSquare.GroundsInLand, grounds);
        }
        // And one can be made all the way down, though Grounds don't fit evenly in its Lands' points.
        StarSystemBody small = Moon(210f);
        PlanetLand whole = Generator.Generate(small, 128, 4);
        LandSquare site = LandSquare.Site(210f, -.7, .5, .4) with { Size = 256 }, any = new(0, 0, 0, LandSquare.AcrossFace(210f, LandStep.Ground), 256);
        LandPatch land = Generator.Generate(small, whole, LandSquare.Land(210f, -.7, .5, .4) with { Size = 256 }, 4);
        LandPatch[] grounds2 = [.. site.Needs(any.Across, 256).Select(g => Generator.Generate(small, [.. g.Needs(land.Square.Across, 256).Select(l => l == land.Square ? land : Generator.Generate(small, whole, l, 4))], g, 4))];
        Assert.Equal(256 * 256, Generator.Generate(small, grounds2, site, 4).Heights.Length);
    }

    [Fact]
    public void Planets_can_have_mountains_and_craters()
    {
        StarSystemBody rocky = Planet(BodyType.Terrestrial);
        PlanetLand land = Generator.Generate(rocky, 128, 4);
        Assert.True(land.Heights.Max() - land.Heights.Min() > 4000);
        LandPatch patch = Generator.Generate(rocky, land, LandSquare.Land(land.RadiusKm, 1, .2, .1) with { Size = 128 }, 4);
        Assert.Contains(patch.Ground, g => g != patch.Ground[0]);
    }

    [Fact]
    public void Progress_reaches_the_end_and_it_can_be_stopped()
    {
        var told = new List<float>();
        Generator.Generate(Home, 64, 1, new Teller(told));
        Assert.Equal(1f, told[^1]);
        Assert.Equal(told.Order(), told);
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => Generator.Generate(Home, 64, 1, null, stop.Token));
        Assert.ThrowsAny<OperationCanceledException>(() => Generator.Generate(Home, Whole.Value, LandAt, 1, null, stop.Token));
    }

    private sealed class Teller(List<float> told) : IProgress<float> { public void Report(float value) => told.Add(value); }
}
