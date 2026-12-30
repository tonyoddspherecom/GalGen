using UniverseGen.Generation;
using UniverseGen.Models;

namespace UniverseGen.Tests;

/// <summary>The galaxies' maps, and the galaxies and chunks other tests try things on.</summary>
public class MapTests
{
    internal static GalaxyParams Galaxy(string name) => name switch
    {
        "Default" => new GalaxyParams(),
        "BarredYoung" => Make(GalaxyType.Spiral, GalaxyAge.Young, 2, 0.35f, 0.18f, 0.12f, 0.8f, 0.30f, 0.85f, 0.80f, 987654321, 0.6f, 0.45f),
        "Elliptical" => Make(GalaxyType.Elliptical, GalaxyAge.Old, 4, 0.5f, 0.25f, 0.30f, 1.0f, 0.20f, 0.90f, 0.75f, 42, 0f, 0.35f),
        "Lenticular" => Make(GalaxyType.Lenticular, GalaxyAge.Mature, 4, 0.5f, 0.25f, 0.35f, 1.1f, 0.10f, 0.95f, 0.70f, 7, 0f, 0.35f),
        "Irregular" => Make(GalaxyType.Irregular, GalaxyAge.Old, 3, 0.6f, 0.30f, 0.15f, 0.9f, 0.40f, 0.80f, 0.70f, 99, 0f, 0.35f),
        _ => throw new ArgumentException(name),
    };

    private static GalaxyParams Make(GalaxyType type, GalaxyAge age, int arms, float tight, float width, float bulge, float bulgeStrength,
        float dissipation, float core, float armDensity, ulong seed, float bar, float barLength) => new()
    {
        Type = type, Age = age, Arms = arms, ArmTightness = tight, ArmWidth = width, BulgeFactor = bulge, BulgeStrength = bulgeStrength,
        Dissipation = dissipation, CoreDensity = core, ArmDensity = armDensity, Seed = seed, BarStrength = bar, BarLength = barLength,
    };

    /// Chunks of every kind: scattered through the disk, out into the halo, and
    /// two dense blocks (an arm, and the bulge at the centre).
    internal static IEnumerable<ChunkCoord> Chunks()
    {
        ulong s = 0xC0FFEEUL;
        ulong Next()
        {
            s += 0x9e3779b97f4a7c15UL;
            ulong x = s;
            x = (x ^ (x >> 30)) * 0xbf58476d1ce4e5b9UL;
            x = (x ^ (x >> 27)) * 0x94d049bb133111ebUL;
            return x ^ (x >> 31);
        }
        for (int i = 0; i < 1500; i++)
        {
            long x = (long)(Next() % 10001) - 5000, z = (long)(Next() % 10001) - 5000;
            long y = i < 1000 ? (long)(Next() % 41) - 20 : (long)(Next() % 2001) - 1000;
            yield return new ChunkCoord(x, y, z);
        }
        for (long dx = -4; dx < 4; dx++) for (long dy = -1; dy <= 1; dy++) for (long dz = -4; dz < 4; dz++)
            yield return new ChunkCoord(1500 + dx, dy, 600 + dz);
        for (long dx = -3; dx < 3; dx++) for (long dy = -1; dy <= 1; dy++) for (long dz = -3; dz < 3; dz++)
            yield return new ChunkCoord(dx, dy, dz);
    }

    public static TheoryData<string> Galaxies => new() { "Default", "BarredYoung", "Elliptical", "Lenticular", "Irregular" };

    [Theory]
    [MemberData(nameof(Galaxies))]
    public void A_zoomed_map_is_the_whole_map_closer_up(string name)
    {
        // Sizes a power of two and one apart put both maps' samples on exactly the same points.
        GalaxyParams p = Galaxy(name);
        var generator = new GalaxyGenerator();
        float[] whole = generator.Generate(p, 257).DensityMap, zoomed = generator.GenerateZoomedView(p, new RegionF(0.25f, 0.5f, 0.25f, 0.25f), 2, 257).DensityMap;
        for (int y = 0; y <= 64; y++) for (int x = 0; x <= 64; x++)
            Assert.Equal(whole[(128 + y) * 257 + 64 + x], zoomed[y * 4 * 257 + x * 4]);
    }
}
