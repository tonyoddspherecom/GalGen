using UniverseGen.Generation;
using UniverseGen.Models;
using Xunit.Abstractions;

namespace UniverseGen.Tests;

/// <summary>
/// The default galaxy, a Milky Way, against the real one: how many stars, how dense round the Sun, how
/// thin the disk, how much of it is bulge. Ranges, not points: the galaxy is procedural and the real
/// figures are themselves uncertain by a factor of two.
/// </summary>
public class RealismTests(ITestOutputHelper output)
{
    private static readonly GalaxyParams MilkyWay = new() { Arms = 4, BarStrength = 0.4f };

    private static long Estimate(GalaxyParams p) => GalaxyCensus.Estimate(p, StarGenerator.For(p).ChunkSize, 40);

    /// Stars per cubic light year in the plane at the Sun's distance (26,000 ly), averaged round the galaxy.
    private static double LocalDensity(GalaxyParams p)
    {
        var generator = StarGenerator.For(p);
        float r = p.ToNormalised(26_000f);
        long stars = 0;
        const int samples = 2000;
        for (int i = 0; i < samples; i++)
        {
            float angle = i * MathF.Tau / samples;
            var at = new System.Numerics.Vector3(r * MathF.Cos(angle), 0f, r * MathF.Sin(angle));
            stars += generator.Generate(p, generator.WorldToChunk(at)).Stars.Length;
        }
        float chunkLy = p.ToLightYears(generator.ChunkSize);
        return stars / (double)samples / (chunkLy * chunkLy * chunkLy);
    }

    [Fact]
    public void A_milky_way_has_a_few_hundred_billion_stars()
    {
        long stars = Estimate(MilkyWay);
        output.WriteLine($"Milky Way: {stars:N0} stars");
        Assert.InRange(stars, 1e11, 5e11);
    }

    /// All the way up and down, without taking any layers together. Those used to count as if they were all as dense as the nearest, which made a fifth too many.
    [Fact]
    public void The_estimate_leaves_nothing_out_and_counts_nothing_twice()
    {
        var sampler = new GalaxySampler(MilkyWay);
        var generator = StarGenerator.For(MilkyWay);
        const int columns = 160, layers = 2000;
        double cell = 2.0 / columns, all = 0;
        for (int i = 0; i < columns * columns; i++)
        {
            float x = (float)(-1 + (i % columns + .5) * cell), z = (float)(-1 + (i / columns + .5) * cell);
            // Thin layers near the plane, and thicker further out.
            double below = 0;
            for (int k = 1; k <= layers; k++)
            {
                double above = Math.Pow((double)k / layers, 3);
                all += sampler.DensityAt(new System.Numerics.Vector3(x, (float)((below + above) / 2), z)) * (above - below) * 2 * cell * cell;
                below = above;
            }
        }
        double stars = all * 40 * MilkyWay.StarDensity / Math.Pow(generator.ChunkSize, 3);
        long estimate = Estimate(MilkyWay);
        output.WriteLine($"Milky Way: {stars:N0} stars, estimated as {estimate:N0}");
        Assert.InRange(estimate / stars, .97, 1.03);
    }

    /// Some of each class, from many places in the disk.
    private static readonly Lazy<(Star Star, RegionType Region)[]> Places = new(() =>
    {
        var generator = StarGenerator.For(MilkyWay);
        return [.. Enumerable.Range(0, 60_000).AsParallel().AsOrdered().SelectMany(i =>
        {
            float angle = i * 2.399963f, r = MathF.Sqrt((i + .5f) / 60_000) * .8f;
            StarChunk chunk = generator.Generate(MilkyWay, generator.WorldToChunk(new(r * MathF.Cos(angle), 0f, r * MathF.Sin(angle))));
            return chunk.Stars.Select(star => (star, chunk.Region));
        })];
    });
    private static readonly Lazy<Star[]> Stars = new(() => [.. Places.Value.Select(p => p.Star)]);

    [Fact]
    public void Stars_are_as_bright_as_real_ones()
    {
        double[] Of(SpectralClass type, StarFlags size = StarFlags.None) =>
            [.. Stars.Value.Where(s => s.Class == type && (s.Flags & ~StarFlags.Binary) == size).Select(s => (double)s.Suns).Order()];
        void Shine(string name, double[] suns, double middleFrom, double middleTo, double spread)
        {
            double Part(double part) => suns[(int)(part * (suns.Length - 1))];
            output.WriteLine($"{name}: {suns.Length} of them, {suns[0]:0.#####} to {suns[^1]:0.###}, half under {Part(.5):0.####}");
            Assert.True(suns.Length > 20, $"Only {suns.Length} of {name}");
            Assert.InRange(Part(.5), middleFrom, middleTo);
            Assert.True(Part(.9) / Part(.1) > spread, $"{name} are all much alike");
        }
        Shine("B", Of(SpectralClass.B), 100, 800, 20);
        Shine("A", Of(SpectralClass.A), 10, 25, 2.5);
        Shine("F", Of(SpectralClass.F), 2, 4, 2);
        Shine("G", Of(SpectralClass.G), .7, 1.1, 1.8);
        Shine("K", Of(SpectralClass.K), .12, .3, 2.5);
        Shine("M", Of(SpectralClass.M), .002, .01, 10);
        Shine("White dwarfs", Of(SpectralClass.WhiteDwarf), .0005, .005, 8);
        Shine("K giants", Of(SpectralClass.K, StarFlags.Giant), 50, 200, 3);
        Assert.All(Stars.Value.Where(s => s.Class >= SpectralClass.NeutronStar), s => Assert.Equal(0f, s.Suns));
        // Red dwarfs are most of the stars, and hardly any are giants, or the sky would be red.
        Assert.InRange(Stars.Value.Count(s => s.Class == SpectralClass.M && s.IsGiant) / (double)Stars.Value.Length, .00005, .002);
        Assert.InRange(Stars.Value.Count(s => s.IsGiant) / (double)Stars.Value.Length, .002, .012);
    }

    /// Away from nurseries there are at most 6 O stars in every million. The roll for a star's class used to have only 65,536 sides, which made 15.
    [Fact]
    public void The_rarest_stars_are_as_rare_as_they_should_be()
    {
        Star[] grown = [.. Places.Value.Where(p => p.Region != RegionType.Nursery).Select(p => p.Star)];
        int hottest = grown.Count(s => s.Class == SpectralClass.O);
        output.WriteLine($"{hottest} O stars of {grown.Length:N0}");
        Assert.True(grown.Length > 500_000);
        Assert.InRange(hottest * 1e6 / grown.Length, .5, 8);
    }

    [Theory]
    [InlineData(1f, 110)]
    [InlineData(10f, 134)]
    [InlineData(.0001f, 14)]
    [InlineData(0f, 0)]
    public void Brightness_is_ten_times_as_much_every_24(float suns, int luminosity)
    {
        Assert.Equal(luminosity, Star.LuminosityOf(suns));
        Assert.Equal(suns, new Star(0, 0, 0, SpectralClass.G, (byte)luminosity, StarFlags.None).Suns, suns * .01f);
    }

    [Fact]
    public void Round_the_sun_there_are_a_few_thousandths_of_a_star_a_cubic_light_year()
    {
        double density = LocalDensity(MilkyWay);
        output.WriteLine($"Local density: {density:0.0000} stars/ly³ (real: about 0.004)");
        Assert.InRange(density, 0.002, 0.012);
    }

    [Fact]
    public void The_disk_is_thin_and_the_bulge_a_fraction_of_the_stars()
    {
        var sampler = new GalaxySampler(MilkyWay);
        // A sech² scale of 600 ly is an exponential scale height of about 300 ly, the real thin disk's.
        Assert.InRange(MilkyWay.ToLightYears(sampler.DiskHeight), 450f, 800f);
        long all = Estimate(MilkyWay);
        long noBulge = Estimate(new GalaxyParams { Arms = 4, BarStrength = 0.4f, BulgeStrength = 0f });
        double share = 1.0 - (double)noBulge / all;
        output.WriteLine($"Bulge share: {share:P1}");
        Assert.InRange(share, 0.08, 0.35);
    }

    [Theory]
    [InlineData(12345UL)]
    [InlineData(0xFF8000UL)]    // the flattest, turned a quarter of the way round
    [InlineData(7UL)]           // all but round
    public void An_elliptical_galaxy_is_a_ball_of_old_stars(ulong seed)
    {
        var p = new GalaxyParams { Type = GalaxyType.Elliptical, Seed = seed };
        long stars = Estimate(p);
        output.WriteLine($"Elliptical, seed {seed}: {stars:N0} stars");
        Assert.InRange(stars, 5e10, 5e11);   // the flattest have half the room

        // Its side is the shape its edge-on map shows, which has 0 outside the galaxy.
        var sampler = new GalaxySampler(new GalaxyParams { Type = GalaxyType.Elliptical, Seed = seed, HaloStrength = 0f });
        float[] side = new GalaxyGenerator().GenerateSideView(p, 3, 401).DensityMap;
        float top = Enumerable.Range(0, 401).Where(i => side[i * 3 + 1] > 0).Max(i => i / 200f - 1f);
        Assert.InRange(top, 0.69f, 1f);
        Assert.True(sampler.DensityAt(new System.Numerics.Vector3(0f, top * 0.9f, 0f)) > 0f);
        if (top < 0.99f) Assert.True(sampler.DensityAt(new System.Numerics.Vector3(0f, top + 0.02f, 0f)) < 1e-5f);

        // It thins with height as it does outwards: a disk would have next to nothing left 5,000 ly up.
        float Up(float y) => sampler.DensityAt(new System.Numerics.Vector3(0.3f, y, 0.2f));
        Assert.InRange(Up(0.1f) / Up(0f), 0.7f, 1f);
        Assert.InRange(Up(0.3f) / Up(0f), 0.2f, 0.95f);

        // No arms, no nurseries, no disk, whatever the disk settings say.
        for (float x = -1f; x <= 1f; x += 0.1f) for (float y = -1f; y <= 1f; y += 0.1f)
            Assert.Contains(sampler.RegionAt(new System.Numerics.Vector3(x, y, 0.1f)), new[] { RegionType.Bulge, RegionType.Halo });
        Assert.Equal(stars, Estimate(new GalaxyParams { Type = GalaxyType.Elliptical, Seed = seed, DiskThickness = 0.1f, BulgeThickness = 0.1f }));
    }

    [Theory]
    [InlineData(12345UL)]
    [InlineData(99UL)]
    [InlineData(7UL)]
    public void An_irregular_galaxy_is_a_thick_patchy_cloud(ulong seed)
    {
        var p = new GalaxyParams { Type = GalaxyType.Irregular, Seed = seed };
        long stars = Estimate(p);
        Assert.InRange(stars, 1e11, 5e11);
        Assert.InRange(Estimate(new GalaxyParams { Type = GalaxyType.Irregular, Seed = seed, DiskThickness = 0.5f }) / (double)stars, 0.4, 0.6);
        // No bulge, so nothing set for one matters.
        Assert.Equal(stars, Estimate(new GalaxyParams { Type = GalaxyType.Irregular, Seed = seed, BulgeFactor = 0.5f, BulgeThickness = 0.1f }));

        var sampler = new GalaxySampler(p);
        double Layer(float y, Func<float, double> of) => Enumerable.Range(0, 41 * 41)
            .Average(i => of(sampler.DensityAt(new System.Numerics.Vector3((i % 41 - 20) / 40f, y, (i / 41 - 20) / 40f))));
        double middle = Layer(0f, d => d), up = Layer(0.1f, d => d), far = Layer(0.36f, d => d);
        // 5,000 ly up it is still mostly as dense, where a disk would have next to nothing; 18,000 ly up, next to nothing.
        Assert.InRange(up / middle, 0.55, 0.95);
        Assert.InRange(far / middle, 0.001, 0.06);
        double patchiness = Math.Sqrt(Layer(0f, d => (d - middle) * (d - middle))) / middle;

        var regions = new Dictionary<RegionType, int>();
        for (int i = 0; i < 200 * 200; i++) for (int k = -2; k <= 2; k++)
        {
            RegionType region = sampler.RegionAt(new System.Numerics.Vector3((i % 200 - 100) / 100f, k * 0.05f, (i / 200 - 100) / 100f));
            regions[region] = regions.GetValueOrDefault(region) + 1;
        }
        output.WriteLine($"Irregular, seed {seed}: {stars:N0} stars; {up / middle:P0} as dense 5,000 ly up, {far / middle:P1} 18,000 ly up; patchiness {patchiness:0.00}; "
            + string.Join(", ", regions.Select(r => $"{r.Key} {r.Value / 2000.0:0.0}%")));
        Assert.True(patchiness > 0.3);
        Assert.False(regions.ContainsKey(RegionType.Bulge));
        Assert.True(regions.ContainsKey(RegionType.Nursery));

        // Its nebulae and young clusters are all through it as well.
        var young = new GalaxyGenerator().Generate(p, 256).ClusterMap!.Clusters.Where(c => c.Type != ClusterType.GlobularCluster).ToList();
        Assert.True(young.Count(c => MathF.Abs(c.Position.Y) > 0.02f) > young.Count / 2, $"{young.Count}");
    }

    [Fact]
    public void A_flat_galaxy_keeps_its_stars_near_the_plane()
    {
        var flat = new GalaxyParams { RadiusLightYears = 3000f, DiskThickness = 0.3f, BulgeThickness = 0.1f, HaloStrength = 0f };
        var generator = StarGenerator.For(flat);
        // Every star in a slab through the galaxy, out to 300 ly either side of the plane.
        var heights = new List<float>();
        for (long x = -280; x <= 280; x += 7)
            for (long z = -280; z <= 280; z += 7)
                for (long y = -30; y <= 30; y++)
                    heights.AddRange(generator.Generate(flat, new ChunkCoord(x, y, z)).Stars.Select(s => MathF.Abs(flat.ToLightYears(s.Y))));
        heights.Sort();
        float p99 = heights[(int)(heights.Count * 0.99)], p999 = heights[(int)(heights.Count * 0.999)];
        float extent = flat.ToLightYears(new GalaxySampler(flat).VerticalExtent);
        output.WriteLine($"Flat galaxy: {heights.Count:N0} stars sampled, 99% within {p99:0} ly of the plane, 99.9% within {p999:0}; none beyond {extent:0} ly; ~{Estimate(flat):N0} stars in all");
        // 6,000 ly across and its stars within 3% of its radius of the plane: the thin disk, and the thick disk's tail.
        Assert.True(p99 < 90f, $"{p99} ly");
        Assert.True(p999 < 150f, $"{p999} ly");
        Assert.True(extent < 300f, $"{extent} ly");
    }
}
