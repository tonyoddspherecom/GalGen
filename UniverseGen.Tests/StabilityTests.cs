using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using UniverseGen.Generation;
using UniverseGen.Models;

namespace UniverseGen.Tests;

/// <summary>The same settings make the same galaxy, from one version of GalGen (and of .NET) to the next: games that keep only a seed, or a star's place, count on it.</summary>
public class StabilityTests
{
    /// If one of these fails and you meant to change what's generated, raise GalaxyMath.AlgorithmVersion and put the new hash here. If you didn't mean to,
    /// something has moved every star. They were made on Windows x64; other systems' maths libraries may differ.
    [Theory]
    [InlineData(GalaxyType.Spiral, "867B7AF7BCF36872EF13463D06B691B0")]
    [InlineData(GalaxyType.Elliptical, "0A961D0F2CBB94D33B4CFFBF7CE710A4")]
    [InlineData(GalaxyType.Lenticular, "7861C75975FDFC485A70246A67E148B1")]
    [InlineData(GalaxyType.Irregular, "6F6C296FFB8D0BF9B5B1338F4B749EAF")]
    public void Galaxies_do_not_change_by_accident(GalaxyType type, string expected)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void Add(object made) => hash.AppendData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(made, made.GetType(), new JsonSerializerOptions { IncludeFields = true })));
        var p = new GalaxyParams { Type = type, Seed = 12345, BarStrength = 0.4f };
        Galaxy map = new GalaxyGenerator().Generate(p, 128);
        hash.AppendData(MemoryMarshal.AsBytes(map.DensityMap.AsSpan()));
        foreach (GalaxyCluster cluster in map.ClusterMap!.Clusters) Add(cluster);
        StarGenerator stars = StarGenerator.For(p);
        foreach (int x in new[] { 0, 250, 1500, 3000 })
            for (int i = 0; i < 64; i++)
            {
                StarChunk chunk = stars.Generate(p, new ChunkCoord(x + i % 8, i % 5 - 2, i / 8));
                foreach (Star star in chunk.Stars) Add(star);
                if (chunk.Stars.Length == 0) continue;
                StarSystem system = new StarSystemGenerator().Generate(chunk.Stars[0], p.Age, p.Seed, StarNames.Designation(chunk.Stars[0]));
                Add(system);
                foreach (StarSystemBody body in system.Bodies)
                    foreach (Moon moon in new MoonGenerator().Generate(body, body.Name, system.MassSolar)) Add(moon);
            }
        Assert.Equal(expected, Convert.ToHexString(hash.GetHashAndReset())[..32]);
    }
}
