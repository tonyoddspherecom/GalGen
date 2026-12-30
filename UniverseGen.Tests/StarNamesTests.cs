using UniverseGen.Generation;
using UniverseGen.Models;

namespace UniverseGen.Tests;

/// <summary>A star's name is the same on every runtime.</summary>
public class StarNamesTests
{
    // Stars on every side of the centre.
    [Theory]
    [InlineData(0.31f, 0.004f, 0.27f, "SAO 464653")]
    [InlineData(-0.25f, -0.01f, -0.3f, "HIP 348863")]
    [InlineData(-0.4f, -0.002f, -0.12f, "HIP 720821")]
    [InlineData(0.5f, -0.003f, -0.2f, "TYC 615112")]
    public void A_star_keeps_its_name_wherever_it_is(float x, float y, float z, string name)
    {
        Assert.Equal(name, StarNames.Designation(new Star(x, y, z, SpectralClass.G, 128, StarFlags.None)));
    }

    [Fact]
    public void Stars_below_and_behind_the_centre_have_names_of_their_own()
    {
        var p = new GalaxyParams { Seed = 12345 };
        StarGenerator generator = StarGenerator.For(p);
        long at = (long)MathF.Floor(-0.3f / generator.ChunkSize);
        string[] names = [.. from x in Enumerable.Range(0, 12) from z in Enumerable.Range(0, 12) from star in generator.Generate(p, new ChunkCoord(at + x, -1, at + z)).Stars select StarNames.Designation(star)];
        Assert.True(names.Length > 50);
        Assert.True(names.Distinct().Count() > names.Length * 0.95);
    }
}
