using System.Runtime.InteropServices;
using System.Security.Cryptography;
using UniverseGen.Generation;
using UniverseGen.Models;

namespace UniverseGen.Tests;

public class LandTests
{
    private static readonly LandGenerator Generator = new();

    private static StarSystemBody Planet(BodyType type, AtmosphereType air, float orbit, float temperature) =>
        new("Test b", type, air, SurfaceType.Mountainous, orbit, 1f, 1f, temperature, 1f, 0, false, true);

    private static readonly StarSystemBody Home = Planet(BodyType.Terrestrial, AtmosphereType.Breathable, .8f, 288f);
    private static readonly StarSystemBody[] Watered =
    [
        Home, Planet(BodyType.Terrestrial, AtmosphereType.Breathable, 1f, 270f), Planet(BodyType.Desert, AtmosphereType.Breathable, 1.3f, 300f), Planet(BodyType.OceanWorld, AtmosphereType.Breathable, 1.2f, 288f),
    ];

    [Theory]
    [InlineData(8)]
    [InlineData(64)]
    public void Cells_fit_together_over_every_edge(int size)
    {
        var grid = new CubeGrid(size);
        double area = 0;
        float cell = MathF.Sqrt(4f * MathF.PI / grid.Count);
        int nowhere = 0;
        for (int i = 0; i < grid.Count; i++)
        {
            area += grid.Area(i);
            var (x, y, z) = grid.Direction(i);
            Assert.Equal(i, grid.At(x, y, z));
            for (int way = 0; way < CubeGrid.Ways; way++)
            {
                int next = grid.Next(i, way);
                if (next < 0) { nowhere++; continue; }
                var (a, b, c) = grid.Direction(next);
                float apart = MathF.Sqrt((a - x) * (a - x) + (b - y) * (b - y) + (c - z) * (c - z));
                Assert.InRange(apart, .5f * cell, 2.1f * cell);
                // If one is next to another, then the other is next to it.
                Assert.Contains(i, Enumerable.Range(0, CubeGrid.Ways).Select(w => grid.Next(next, w)));
            }
        }
        Assert.Equal(4 * Math.PI, area, 2.0 / size);
        Assert.Equal(24, nowhere);      // one at each corner of each face
    }

    [Fact]
    public void Great_rivers_run_to_the_sea_or_into_each_other()
    {
        Assert.Null(RiverMap.Generate(Planet(BodyType.Airless, AtmosphereType.None, 1f, 300f)));
        foreach (StarSystemBody planet in Watered)
        {
            PlanetRiver[] rivers = RiverMap.Generate(planet)!;
            PlanetLand land = Generator.Generate(planet, RiverMap.Size, RiverMap.Passes)!;
            var places = rivers.SelectMany(r => r.Points.SkipLast(1)).Select(p => (p.X, p.Y, p.Z)).ToHashSet();
            int ends = 0;
            foreach (PlanetRiver river in rivers)
            {
                Assert.True(river.Points.Length >= 3);
                Assert.All(river.Points, p => { Assert.Equal(1f, p.X * p.X + p.Y * p.Y + p.Z * p.Z, .001f); Assert.True(p.Flow >= RiverMap.Least * .9f); });
                foreach (var (a, b) in river.Points.Zip(river.Points.Skip(1)))
                    Assert.InRange(MathF.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y) + (a.Z - b.Z) * (a.Z - b.Z)), 0f, .06f);
                RiverPoint end = river.Points[^1];
                int cell = land.Grid.At(end.X, end.Y, end.Z);
                bool BySea(int c) => land.Downstream[c] == PlanetLand.Nowhere || land.Ground[c] == GroundType.Ice;
                if (places.Contains((end.X, end.Y, end.Z)) || BySea(cell) || Enumerable.Range(0, CubeGrid.Ways).Any(w => land.Grid.Next(cell, w) is >= 0 and var n && BySea(n))) ends++;
            }
            // A few run into lakes that dry up, or streams too short to count.
            Assert.True(ends >= rivers.Length * .8, $"{ends} of {rivers.Length} end somewhere");
        }
        Assert.NotEmpty(RiverMap.Generate(Home)!);
    }

    [Fact]
    public void Water_from_everywhere_can_reach_the_sea()
    {
        foreach (StarSystemBody planet in Watered)
        {
            PlanetLand land = Generator.Generate(planet, 128)!;
            bool Sea(int cell) => land.Downstream[cell] == PlanetLand.Nowhere;
            double reaches = 0;
            for (int start = 0; start < land.Grid.Count; start++)
            {
                int cell = start, steps = 0;
                while (!Sea(cell))
                {
                    cell = land.Grid.Next(cell, land.Downstream[cell]);
                    Assert.True(cell >= 0 && ++steps < land.Grid.Count, "Water runs in a circle");
                }
                if (steps == 1) reaches += PlanetLand.ByteToFlow(land.Flow[start]);
            }
            Assert.True(reaches > 1000, $"Only {reaches} m³/s reaches the sea");
        }
    }

    [Fact]
    public void Rivers_run_downhill_and_grow()
    {
        PlanetLand land = Generator.Generate(Home, 256)!;
        int uphill = 0, shrinking = 0, rivers = 0;
        for (int cell = 0; cell < land.Grid.Count; cell++)
        {
            if (land.Downstream[cell] == PlanetLand.Nowhere || PlanetLand.ByteToFlow(land.Flow[cell]) < 50f) continue;
            int next = land.Grid.Next(cell, land.Downstream[cell]);
            if (land.Downstream[next] == PlanetLand.Nowhere) continue;
            rivers++;
            bool ice = land.Ground[cell] == GroundType.Ice || land.Ground[next] == GroundType.Ice, lake = land.Ground[cell] == GroundType.Water || land.Ground[next] == GroundType.Water;
            // The top of the water, where it's in a lake. Under an ice sheet, water can be pushed uphill.
            if (!ice && land.Heights[next] + land.Cover[next] > land.Heights[cell] + land.Cover[cell] + 5) uphill++;
            if (!lake && !ice && land.Flow[next] < land.Flow[cell]) shrinking++;
        }
        Assert.True(rivers > 500, $"{rivers} river cells");
        Assert.InRange(uphill, 0, rivers / 50);
        Assert.InRange(shrinking, 0, rivers / 50);
    }

    [Fact]
    public void It_is_the_same_planet_as_from_far_off()
    {
        foreach (StarSystemBody planet in Watered)
        {
            PlanetLand land = Generator.Generate(planet, 128)!;
            PlanetSurface surface = new WorldGenerator().Generate(planet, 256)!;
            Assert.Equal((surface.Sea, surface.Rock), (land.Sea, land.Rock));
            int same = 0;
            for (int cell = 0; cell < land.Grid.Count; cell++)
            {
                var (x, y, z) = land.Grid.Direction(cell);
                if (land.Downstream[cell] == PlanetLand.Nowhere == surface.Heights[surface.IndexAt(x, y, z)] < 0) same++;
            }
            Assert.InRange(same, .94 * land.Grid.Count, land.Grid.Count);
        }
    }

    [Fact]
    public void Ice_lies_where_it_is_cold()
    {
        PlanetLand land = Generator.Generate(Home, 128)!;
        double Share(Func<float, bool> where)
        {
            int all = 0, ice = 0;
            for (int cell = 0; cell < land.Grid.Count; cell++)
            {
                if (land.Downstream[cell] == PlanetLand.Nowhere || !where(MathF.Abs(land.Grid.Direction(cell).Y))) continue;
                all++;
                if (land.Ground[cell] == GroundType.Ice && land.Cover[cell] > 25) ice++;
            }
            return (double)ice / all;
        }
        Assert.InRange(Share(y => y > .92f), .5, 1);
        Assert.InRange(Share(y => y < .4f), 0, .05);
        Assert.InRange(Enumerable.Range(0, land.Grid.Count).Where(c => land.Ground[c] == GroundType.Ice).Max(c => land.Cover[c]), 1000, 6500);
    }

    [Fact]
    public void Only_planets_with_seas_have_rivers()
    {
        foreach (BodyType type in new[] { BodyType.Airless, BodyType.Frozen, BodyType.Lava, BodyType.GasGiant, BodyType.IceGiant, BodyType.AsteroidBelt })
        {
            StarSystemBody planet = Planet(type, AtmosphereType.None, 1f, 250f);
            Assert.False(LandGenerator.HasRivers(planet));
            Assert.Null(Generator.Generate(planet, 64));
        }
        Assert.All(Watered, p => Assert.True(LandGenerator.HasRivers(p)));
        Assert.Throws<ArgumentOutOfRangeException>(() => Generator.Generate(Home, 100));
        Assert.Throws<ArgumentOutOfRangeException>(() => Generator.Generate(Home, 32));
    }

    [Fact]
    public void Progress_reaches_the_end_and_it_can_be_stopped()
    {
        var told = new List<float>();
        Generator.Generate(Home, 64, progress: new Told(told.Add));
        Assert.Equal(told.Order(), told);
        Assert.Equal(1f, told[^1], .001f);
        using var stop = new CancellationTokenSource();
        Assert.Throws<OperationCanceledException>(() => Generator.Generate(Home, 256, progress: new Told(done => { if (done > .3f) stop.Cancel(); }), cancellationToken: stop.Token));
    }

    private sealed class Told(Action<float> tell) : IProgress<float> { public void Report(float value) => tell(value); }

    [Fact]
    public void Flow_survives_being_a_byte()
    {
        foreach (float flow in new[] { .02f, 1f, 50f, 7000f, 200_000f, 2_000_000f })
            Assert.Equal(1f, PlanetLand.ByteToFlow(PlanetLand.FlowToByte(flow)) / flow, .06f);
        Assert.Equal(0f, PlanetLand.ByteToFlow(PlanetLand.FlowToByte(0f)));
    }

    /// The same on any number of processors, and the same as it was. If you meant to change it, put the new hash here.
    [Fact]
    public void Land_does_not_change_by_accident()
    {
        string Hash(int threads)
        {
            PlanetLand land = Generator.Generate(Home, 128, threads: threads)!;
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            hash.AppendData(MemoryMarshal.AsBytes<short>(land.Heights));
            hash.AppendData(MemoryMarshal.AsBytes<ushort>(land.Cover));
            hash.AppendData(land.Flow);
            hash.AppendData(land.Downstream);
            hash.AppendData(MemoryMarshal.AsBytes<GroundType>(land.Ground));
            return Convert.ToHexString(hash.GetHashAndReset())[..32];
        }
        string one = Hash(1);
        Assert.Equal(one, Hash(4));
        Assert.Equal("46C9FB201097702E21BB87CD91203C77", one);
    }
}
