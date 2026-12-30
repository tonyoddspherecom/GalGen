using System.Runtime.InteropServices;
using System.Security.Cryptography;
using UniverseGen.Generation;
using UniverseGen.Models;

namespace UniverseGen.Tests;

public class SurfaceTests
{
    /// It used to blow from the west all the way from 30 degrees to the poles.
    [Theory]
    [InlineData(5, -1, -1)]
    [InlineData(25, -1, -1)]
    [InlineData(35, 1, 1)]
    [InlineData(55, 1, 1)]
    [InlineData(65, -1, -1)]
    [InlineData(85, -1, -1)]
    public void Winds_turn_round_twice_on_the_way_to_the_poles(int latitude, int toEast, int toPole)
    {
        float sine = MathF.Sin(latitude * MathF.PI / 180f);
        var north = Dunes.Prevailing(sine);
        var south = Dunes.Prevailing(-sine);
        Assert.Equal(toEast, Math.Sign(north.ToEast));
        Assert.Equal(toPole, Math.Sign(north.ToNorth));
        // The south has the same, the other way up.
        Assert.Equal(north.ToEast, south.ToEast);
        Assert.Equal(north.ToNorth, -south.ToNorth);
        // Nowhere does it change all at once.
        for (float at = -1f; at < 1f; at += .001f) Assert.True(Math.Abs(Dunes.Prevailing(at + .001f).ToEast - Dunes.Prevailing(at).ToEast) < .2f);
    }

    private static readonly WorldGenerator Generator = new();

    private static StarSystemBody Planet(BodyType type, AtmosphereType air, SurfaceType surface, float orbit = 1f, float temperature = 288f) =>
        new("Test b", type, air, surface, orbit, 1f, 1f, temperature, 1f, 0, false, true);

    /// A few of every kind of planet that has a surface, as systems make them.
    private static IEnumerable<StarSystemBody> Planets()
    {
        for (int i = 0; i < 5; i++)
        {
            float orbit = .8f + .1f * i;
            yield return Planet(BodyType.Terrestrial, AtmosphereType.Breathable, SurfaceType.Mountainous, orbit);
            yield return Planet(BodyType.Terrestrial, AtmosphereType.Thin, SurfaceType.Cratered, orbit, 220f);
            yield return Planet(BodyType.Terrestrial, AtmosphereType.Toxic, SurfaceType.Flat, orbit, 340f);
            yield return Planet(BodyType.OceanWorld, AtmosphereType.Breathable, SurfaceType.Oceanic, orbit);
            yield return Planet(BodyType.Desert, AtmosphereType.None, SurfaceType.Flat, orbit, 350f);
            yield return Planet(BodyType.Airless, AtmosphereType.None, SurfaceType.Cratered, orbit, 200f);
            yield return Planet(BodyType.Frozen, AtmosphereType.None, SurfaceType.Icy, orbit, 80f);
            yield return Planet(BodyType.Lava, AtmosphereType.None, SurfaceType.Volcanic, orbit, 900f);
        }
    }

    [Fact]
    public void Surfaces_suit_their_planets()
    {
        foreach (StarSystemBody planet in Planets())
        {
            PlanetSurface s = Generator.Generate(planet, 40)!;
            var ground = s.Ground.ToHashSet();
            Assert.True(s.Heights.Max() - s.Heights.Min() > 1000, $"{planet.Type} is flat");
            if (planet.Atmosphere != AtmosphereType.Breathable)
                Assert.False(ground.Contains(GroundType.Grass) || ground.Contains(GroundType.Forest), $"Plants on a {planet.Atmosphere} {planet.Type}");
            if (planet.Type is BodyType.Airless or BodyType.Frozen or BodyType.Lava || planet.Atmosphere == AtmosphereType.None) Assert.DoesNotContain(GroundType.Water, ground);
            Assert.Equal(planet.Type == BodyType.Lava, ground.Contains(GroundType.Lava));
            Assert.Equal(planet.Type switch { BodyType.Lava => SeaType.Lava, BodyType.OceanWorld => SeaType.Water, _ => s.Sea }, s.Sea);
            if (planet.Type == BodyType.OceanWorld) Assert.InRange(s.SeaCover, .75f, 1f);
            if (s.Sea == SeaType.None) Assert.Equal(0f, s.SeaCover);
            // Below sea level is sea, and above it isn't.
            else for (int i = 0; i < s.Heights.Length; i++)
                if (s.Heights[i] < 0) Assert.True(s.Ground[i] is GroundType.Water or GroundType.Lava or GroundType.Ice);
                else Assert.NotEqual(GroundType.Water, s.Ground[i]);
        }
        // Life isn't squeezed out where there's air for it.
        Assert.Contains(Planets().Where(p => p.Type == BodyType.Terrestrial), p => Generator.Generate(p, 40)!.Ground.Contains(GroundType.Forest));
        Assert.Null(Generator.Generate(Planet(BodyType.AsteroidBelt, AtmosphereType.None, SurfaceType.Flat), 40));
    }

    /// Giants from far out to very close in. The temperature is far down, where it's 2.4 times what the star makes it.
    private static IEnumerable<StarSystemBody> Giants() =>
        from type in new[] { BodyType.GasGiant, BodyType.IceGiant }
        from top in new[] { 60f, 110f, 250f, 600f, 1200f }
        select Planet(type, AtmosphereType.Thick, SurfaceType.Gaseous, 100f / top, top * 2.4f);

    [Fact]
    public void Giants_have_clouds_that_suit_how_warm_they_are()
    {
        foreach (StarSystemBody giant in Giants())
        {
            PlanetSurface s = Generator.Generate(giant, 65)!;
            float top = giant.TemperatureK / 2.4f;
            GroundType[] fitting = top switch
            {
                > 900f => [GroundType.MineralCloud, GroundType.HotGas],
                > 350f => [GroundType.Haze, GroundType.ClearGas],
                > 150f => [GroundType.WaterCloud, GroundType.ClearGas],
                _ when giant.Type == BodyType.IceGiant => [GroundType.MethaneCloud, GroundType.ClearGas],
                _ => [GroundType.AmmoniaCloud, GroundType.SulphideCloud, GroundType.StormCloud],
            };
            Assert.Subset(fitting.ToHashSet(), s.Ground.ToHashSet());
            Assert.Equal((SeaType.None, RockType.None, 0f), (s.Sea, s.Rock, s.SeaCover));

            // Bands: places with the same latitude are more alike than places in general.
            var all = new List<double>();
            var bands = new Dictionary<int, List<double>>();
            for (int face = 0; face < PlanetSurface.Faces; face++)
                for (int row = 0; row < s.Size; row++)
                    for (int column = 0; column < s.Size; column++)
                    {
                        float y = s.Direction(face, column, row).Y;
                        if (MathF.Abs(y) > .7f) continue;
                        double h = s.Heights[s.Index(face, column, row)];
                        all.Add(h);
                        int band = (int)MathF.Floor(y * 40);
                        if (!bands.TryGetValue(band, out var list)) bands[band] = list = [];
                        list.Add(h);
                    }
            static double Spread(List<double> of) { double mean = of.Average(); return of.Average(h => (h - mean) * (h - mean)); }
            double within = bands.Values.Sum(b => Spread(b) * b.Count) / all.Count;
            Assert.True(within < .7 * Spread(all), $"{giant.Type} at {top} K has no bands: {within / Spread(all):0.00}");
        }
    }

    /// Moons of a gas giant and of an ice giant.
    private static IEnumerable<(StarSystemBody Planet, Moon Moon)> Moons()
    {
        foreach (StarSystemBody giant in Giants().Where(g => g.TemperatureK < 700f))
        {
            yield return (giant, new Moon("near", 6f, 1800f, MoonType.Rocky));
            yield return (giant, new Moon("far", 20f, 1500f, MoonType.Rocky));
            yield return (giant, new Moon("large", 15f, 2500f, MoonType.Large));
            yield return (giant, new Moon("icy", 12f, 700f, MoonType.Icy));
            yield return (giant, new Moon("small", 30f, 250f, MoonType.Small));
        }
    }

    [Fact]
    public void Round_moons_have_surfaces_and_no_air()
    {
        foreach (var (planet, moon) in Moons())
        {
            PlanetSurface s = Generator.Generate(planet, moon, 40)!;
            var ground = s.Ground.ToHashSet();
            Assert.True(s.Heights.Max() - s.Heights.Min() > 500, $"{moon.Name} is flat");
            Assert.False(ground.Overlaps([GroundType.Water, GroundType.Grass, GroundType.Forest]), moon.Name);
            // Only a gas giant pulls hard enough to melt what's near it.
            Assert.Equal(planet.Type == BodyType.GasGiant && moon.Name == "near", ground.Contains(GroundType.Lava));
            if (moon.Type == MoonType.Icy) Assert.True(ground.Overlaps([GroundType.Ice, GroundType.Snow]));
            // Two moons of one planet aren't twins.
            Assert.NotEqual(s.Heights, Generator.Generate(planet, moon with { RadiusKm = moon.RadiusKm + 10f }, 40)!.Heights);
        }
        Moon lump = new("lump", 10f, WorldGenerator.SmallestRoundMoonKm - 1f, MoonType.Small);
        Assert.Null(Generator.Generate(Giants().First(), lump, 40));
        Assert.NotNull(Generator.Generate(Giants().First(), lump with { RadiusKm = WorldGenerator.SmallestRoundMoonKm }, 40));
    }

    [Fact]
    public void Faces_meet_without_a_seam()
    {
        foreach (StarSystemBody planet in Planets().Take(8).Concat(Giants()))
        {
            PlanetSurface s = Generator.Generate(planet, 33)!;
            var seen = new Dictionary<(int, int, int), int>();
            int shared = 0;
            for (int face = 0; face < PlanetSurface.Faces; face++)
                for (int row = 0; row < s.Size; row++)
                    for (int column = 0; column < s.Size; column++)
                    {
                        var (x, y, z) = s.Direction(face, column, row);
                        Assert.Equal(1f, x * x + y * y + z * z, 5);
                        var place = ((int)MathF.Round(x * 5000), (int)MathF.Round(y * 5000), (int)MathF.Round(z * 5000));
                        int at = s.Index(face, column, row);
                        if (seen.TryAdd(place, at)) continue;
                        shared++;
                        Assert.InRange(Math.Abs(s.Heights[at] - s.Heights[seen[place]]), 0, 5);
                    }
            // Twelve edges, whose ends are shared by three faces and the rest by two.
            Assert.Equal(12 * (s.Size - 2) + 8 * 2, shared);
            // And finding a sample by its direction gives it back.
            var (dx, dy, dz) = s.Direction(4, 7, 20);
            Assert.Equal(s.Index(4, 7, 20), s.IndexAt(dx * 3, dy * 3, dz * 3));
        }
    }

    [Fact]
    public void A_bigger_surface_is_the_same_planet_in_more_detail()
    {
        foreach (StarSystemBody planet in Planets().Take(8).Concat(Giants()))
        {
            PlanetSurface small = Generator.Generate(planet, 65)!, big = Generator.Generate(planet, 129)!;
            Assert.Equal((small.Sea, small.Rock), (big.Sea, big.Rock));
            Assert.Equal(small.SeaCover, big.SeaCover, .02f);
            var differences = new List<int>();
            int sameGround = 0;
            for (int face = 0; face < PlanetSurface.Faces; face++)
                for (int row = 0; row < small.Size; row++)
                    for (int column = 0; column < small.Size; column++)
                    {
                        int b = big.Index(face, column * 2, row * 2), s = small.Index(face, column, row);
                        differences.Add(Math.Abs(big.Heights[b] - small.Heights[s]));
                        if (big.Ground[b] == small.Ground[s]) sameGround++;
                    }
            // Not everywhere: a crater too small for the one can be hundreds of metres deep in the other.
            differences.Sort();
            Assert.InRange(differences[differences.Count / 2], 0, small.Rock == RockType.None ? 700 : 100);
            Assert.InRange(sameGround, .8 * differences.Count, differences.Count);
        }
    }

    /// If this fails and you meant to change what's generated, raise GalaxyMath.AlgorithmVersion, so that nobody's stored
    /// answers are taken for the new surfaces, and put the new hash here.
    [Fact]
    public void Surfaces_do_not_change_by_accident()
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (PlanetSurface s in Planets().Concat(Giants()).Select(p => Generator.Generate(p, 40)!).Concat(Moons().Select(m => Generator.Generate(m.Planet, m.Moon, 40)!)))
        {
            hash.AppendData(MemoryMarshal.AsBytes<short>(s.Heights));
            hash.AppendData(MemoryMarshal.AsBytes<GroundType>(s.Ground));
        }
        Assert.Equal("7994F086AE62B8B93EA9E8EA5DB6752E", Convert.ToHexString(hash.GetHashAndReset())[..32]);
    }
}
