using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Security.Cryptography;
using UniverseGen.Generation;
using UniverseGen.Models;

namespace UniverseGen.Tests;

/// <summary>The land of planets and moons that are partly melted.</summary>
public class LavaTests
{
    private static readonly LavaGenerator Generator = new();

    private static StarSystemBody Planet(BodyType type = BodyType.Lava, AtmosphereType air = AtmosphereType.None, float radius = 1737f / 6371f, float orbit = 6f) =>
        new("Test b", type, air, SurfaceType.Volcanic, orbit, radius * radius * radius * .34f, radius, 1300f, radius * .34f, 0, false, false);

    /// As big as the Moon, with a Land, a Ground and a Site in it, with a sea of lava.
    private static readonly StarSystemBody Home = Planet();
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
    public void Only_lava_suits()
    {
        foreach (BodyType type in Enum.GetValues<BodyType>())
        {
            Assert.Equal(type == BodyType.Lava, LavaGenerator.Suits(Planet(type)));
            foreach (AtmosphereType air in new[] { AtmosphereType.None, AtmosphereType.Thin, AtmosphereType.Toxic })
                if (type == BodyType.Lava) Assert.False(IceGenerator.Suits(Planet(type, air)) || AirlessGenerator.Suits(Planet(type, air)) || DryGenerator.Suits(Planet(type, air)) || LandGenerator.HasRivers(Planet(type, air)));
        }
        // Close to a giant, moons are kneaded until they melt.
        Assert.True(LavaGenerator.Suits(WorldGenerator.AsPlanet(Planet(BodyType.GasGiant, radius: 11f), new Moon("I", 6f, 1800f, MoonType.Rocky))));
        Assert.Throws<ArgumentException>(() => Generator.Generate(Planet(BodyType.Airless), 64));
        Assert.Throws<ArgumentOutOfRangeException>(() => Generator.Generate(Home, 100));
    }

    [Fact]
    public void Seas_are_level_and_crust_floats_on_them()
    {
        PlanetLand whole = Whole.Value;
        Assert.Equal(SeaType.Lava, whole.Sea);
        for (int i = 0; i < whole.Heights.Length; i++)
        {
            Assert.Equal(Math.Max(-whole.Heights[i], 0), whole.Cover[i]);
            if (whole.Heights[i] < 0) Assert.Equal(GroundType.Lava, whole.Ground[i]);
        }
        foreach (LandPatch patch in new[] { Land.Value, Ground.Value, Site.Value })
        {
            Assert.DoesNotContain(patch.Ground, g => g is not (GroundType.Lava or GroundType.Rock or GroundType.Dust));
            for (int i = 0; i < patch.Heights.Length; i++)
            {
                Assert.True(float.IsFinite(patch.Heights[i]) && patch.Cover[i] >= 0f);
                Assert.Equal(patch.Heights[i] < 0f, patch.Sea[i]);
                if (!patch.Sea[i]) continue;
                float top = patch.Heights[i] + patch.Cover[i];
                if (patch.Ground[i] == GroundType.Lava) Assert.Equal(0f, top, .001f); else Assert.True(top is > .05f and < 60f, $"Crust {top} m above the sea");
            }
        }
    }

    /// Where it welled up between plates it would have run off, so only cracks still glow.
    [Fact]
    public void Melt_on_land_has_mostly_set()
    {
        PlanetLand whole = Whole.Value;
        PlanetSurface quick = new WorldGenerator().Generate(Home, 256)!;
        int welled = 0, glows = 0;
        for (int cell = 0; cell < whole.Heights.Length; cell++)
        {
            var (x, y, z) = whole.Grid.Direction(cell);
            if (whole.Heights[cell] < 200 || quick.Ground[quick.IndexAt(x, y, z)] != GroundType.Lava) continue;
            welled++;
            if (whole.Ground[cell] == GroundType.Lava) glows++;
        }
        Assert.True(welled > 500 && glows > welled * .02 && glows < welled * .4, $"{glows} of {welled} glow");
    }

    /// There's some of everything, over a few Lands.
    [Fact]
    public void There_are_rivers_and_crust_and_open_melt()
    {
        int rivers = 0, crust = 0, open = 0;
        for (double x = -.9; x < 1; x += .3)
        {
            LandPatch patch = FromPlanet(LandSquare.Land(1737f, x, .2, 1) with { Size = 1024 });
            for (int i = 0; i < patch.Heights.Length; i++)
                if (patch.Sea[i]) { if (patch.Ground[i] == GroundType.Lava) open++; else crust++; }
                else if (patch.Cover[i] > 0f && patch.Ground[i] == GroundType.Lava) rivers++;
        }
        Assert.True(rivers > 100 && crust > 5000 && open > crust * .3, $"{rivers} points of river, {crust} of crust and {open} open");
    }

    /// Each tile finds the flows, cones and rafts near it for itself, so two that overlap have to agree on them.
    [Fact]
    public void Overlapping_tiles_have_the_same_flows()
    {
        const int half = Craters.Side / 2;
        foreach (float km in new[] { 250f, 1737f, 5000f })
        {
            var world = new WorldGenerator.World(Planet(radius: km / 6371f, orbit: 2f));
            double radius = world.RadiusKm * 1000;
            var flows = new Flows(world);
            int some = 0;
            foreach (double metres in new[] { 500.0, 25, 1 })
                Parallel.For(0, 100, n =>
                {
                    double step = metres / radius, u = (n % 10 - 5) * .17, v = (n / 10 - 5) * .17;
                    (Craters.Tile, float[]) At(int columns)
                    {
                        var tile = new Craters.Tile();
                        tile.Place((c, r) =>
                        {
                            double x = u + (c + columns) * step, y = v + r * step, l = Math.Sqrt(x * x + y * y + 1);
                            return (x / l, y / l, 1 / l);
                        }, radius);
                        flows.Pour(tile, metres);
                        var its = (float[])tile.Height.Clone();
                        var crust = new float[Craters.Points];
                        flows.Cool(tile, metres, [.. Enumerable.Repeat(float.MaxValue, Craters.Points)], crust);
                        crust.CopyTo(tile.Room, 0);
                        its.CopyTo(tile.Height, 0);
                        return (tile, crust);
                    }
                    var ((one, first), (two, second)) = (At(0), At(half));
                    if (one.Height.Max() - one.Height.Min() > metres * .1) Interlocked.Increment(ref some);
                    int apart = 0;
                    for (int row = 0; row < Craters.Side; row++)
                        for (int column = 0; column < half; column++)
                        {
                            int i = row * Craters.Side + half + column, j = row * Craters.Side + column;
                            // Places are reckoned from each tile's own middle, so the last digits differ, which can show at a steep edge.
                            if (Math.Abs(one.Height[i] - two.Height[j]) > metres * .004 + .05 || one.On[i] != two.On[j] || Math.Abs(first[i] - second[j]) > metres * .004 + .05) apart++;
                        }
                    Assert.True(apart <= 12, $"{km} km, {metres} m apart, tile {n}: {apart} points differ");
                });
            Assert.True(some > 60, $"{km} km: only {some} had any");
        }
    }

    /// It's the same planet as is flown past: seas and mountains are where they were.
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
            // By place along a tile. Banks and cones are steep but few, so it varies: the first place should be no rougher than the others get.
            var rough = new double[Craters.Side];
            int size = land.Size;
            for (int i = 0; i < size; i++)
                for (int j = Craters.Side; j < size - Craters.Side; j++)
                {
                    double Bend(int step, int at) => Math.Abs(land.Heights[at - 2 * step] - 3 * land.Heights[at - step] + 3 * land.Heights[at] - land.Heights[at + step]);
                    rough[j % Craters.Side] += Bend(1, i * size + j) + Bend(size, j * size + i);
                }
            double most = rough.Skip(3).SkipLast(2).Max(), usual = rough.Average();
            Assert.True(rough[0] < most * 1.05, $"{land.Metres:0} m: {rough[0] / usual:0.00} times as rough between tiles, and up to {most / usual:0.00} inside");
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

    /// If this fails on purpose, change LandJobs.Version, or servers will mix old land with new.
    [Fact]
    public void Land_does_not_change_by_accident() => Assert.Equal("833A07F90BC6E8F122657D09C10533B8", Fingerprint(Site.Value));

    private sealed class Teller(List<float> told) : IProgress<float> { public void Report(float value) => told.Add(value); }
}
