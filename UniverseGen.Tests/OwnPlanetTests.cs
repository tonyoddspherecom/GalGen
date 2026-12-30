using System.Security.Cryptography;
using System.Runtime.InteropServices;
using System.Text;
using UniverseGen.Generation;
using UniverseGen.Models;

namespace UniverseGen.Tests;

/// <summary>Planets of people's own: their settings and codes, and that the same code is always the same planet.</summary>
public class OwnPlanetTests
{
    /// Much like the Earth, but for its seed.
    private static readonly PlanetParams Blue = new()
    {
        Type = BodyType.Terrestrial, Atmosphere = AtmosphereType.Breathable, RadiusKm = 6000f, Gravity = .95f, TemperatureK = 288f,
        Sea = .6f, Mountains = .5f, Craters = .05f, Rock = RockType.Silicate, Seed = 20_26,
    };

    private static void Same(PlanetSurface a, PlanetSurface b)
    {
        Assert.Equal((a.Size, a.Sea, a.Rock, a.SeaCover), (b.Size, b.Sea, b.Rock, b.SeaCover));
        Assert.True(a.Heights.AsSpan().SequenceEqual(b.Heights) && a.Ground.AsSpan().SequenceEqual(b.Ground), "It's another planet.");
    }

    // ── settings and codes ──────────────────────────────────────────────────

    [Fact]
    public void A_code_is_all_of_a_planet()
    {
        for (ulong seed = 0; seed < 2000; seed++)
        {
            PlanetParams p = new PlanetChoices { Seed = seed * 0x9E3779B97F4A7C15UL }.Fill();
            string code = PlanetCode.Encode(p);
            Assert.Equal(PlanetCode.Length, code.Length);
            Assert.Equal(code, Uri.EscapeDataString(code));
            Assert.Equal(p, PlanetCode.Decode(code));
            Assert.Equal(p, PlanetParams.Of(p.ToBody()));
        }
        // The two kinds of nought are the same planet.
        Assert.Equal(PlanetCode.Encode(Blue with { Craters = 0f }), PlanetCode.Encode(Blue with { Craters = -0f }));
        Assert.Equal(Blue.Name(), PlanetCode.Decode(PlanetCode.Encode(Blue)).Name());
        Assert.NotEqual(Blue.Fingerprint(), (Blue with { Seed = 1 }).Fingerprint());
    }

    [Fact]
    public void Text_that_is_not_a_code_is_refused()
    {
        string code = PlanetCode.Encode(Blue);
        byte[] big = Convert.FromBase64String(code.Replace('-', '+').Replace('_', '/'));
        BitConverter.TryWriteBytes(big.AsSpan(12), 1e9f);
        byte[] none = [.. big];
        BitConverter.TryWriteBytes(none.AsSpan(12), float.NaN);
        foreach (string bad in new[] { "", "x", code[1..], code + "A", "A" + code[..^1], code[..^1] + "!", new string('_', 48), Convert.ToBase64String(big), Convert.ToBase64String(none) })
            Assert.Throws<FormatException>(() => PlanetCode.Decode(bad.Replace('+', '-').Replace('/', '_')));
    }

    [Fact]
    public void Settings_out_of_their_limits_or_that_do_not_go_together_say_what_is_wrong()
    {
        Blue.Validate();
        foreach (var (bad, says) in new[]
        {
            (Blue with { Type = BodyType.GasGiant }, "solid"), (Blue with { Type = (BodyType)99 }, "Type"), (Blue with { Atmosphere = (AtmosphereType)99 }, "Atmosphere"),
            (Blue with { Rock = RockType.None }, "Rock"), (Blue with { RadiusKm = 199f }, "RadiusKm must be 200 to 15927"), (Blue with { RadiusKm = 16_000f }, "RadiusKm"),
            (Blue with { Gravity = 0f }, "Gravity"), (Blue with { Gravity = 6f }, "Gravity"), (Blue with { TemperatureK = 5f }, "TemperatureK"), (Blue with { TemperatureK = float.NaN }, "TemperatureK"),
            (Blue with { Mountains = 1.1f }, "Mountains"), (Blue with { Craters = -.1f }, "Craters"), (Blue with { Sea = 1f }, "Sea"), (Blue with { Sea = .01f }, "Sea"),
            (Blue with { Type = BodyType.Airless, Sea = 0f }, "atmosphere"), (Blue with { Type = BodyType.OceanWorld, Sea = 0f }, "OceanWorld"),
            (Blue with { Type = BodyType.Frozen }, "no sea"), (Blue with { Atmosphere = AtmosphereType.None }, "air"),
            (Blue with { TemperatureK = 200f }, "235 to 390"), (Blue with { TemperatureK = 500f }, "Thick"),
        })
            Assert.Contains(says, Assert.Throws<ArgumentException>(bad.Validate).Message);
        (Blue with { TemperatureK = 500f, Atmosphere = AtmosphereType.Thick }).Validate();
        (Blue with { Type = BodyType.Lava, Atmosphere = AtmosphereType.None, TemperatureK = 1500f }).Validate();
    }

    [Fact]
    public void What_nobody_chose_is_picked_from_the_seed_and_choosing_one_thing_leaves_the_rest()
    {
        PlanetParams plain = new PlanetChoices { Seed = 5 }.Fill();
        Assert.Equal(plain, new PlanetChoices { Seed = 5 }.Fill());
        Assert.NotEqual(new PlanetChoices().Fill().Seed, new PlanetChoices().Fill().Seed);
        for (ulong seed = 0; seed < 500; seed++)
        {
            plain = new PlanetChoices { Seed = seed }.Fill();
            Assert.Equal(plain with { Craters = .25f }, new PlanetChoices { Seed = seed, Craters = .25f }.Fill());
            Assert.Equal(plain with { Mountains = .75f }, new PlanetChoices { Seed = seed, Mountains = .75f }.Fill());
            Assert.Equal(plain with { Rock = RockType.Sulphur }, new PlanetChoices { Seed = seed, Rock = RockType.Sulphur }.Fill());

            PlanetParams wet = new PlanetChoices { Seed = seed, Sea = .7f }.Fill(), cold = new PlanetChoices { Seed = seed, TemperatureK = 60f }.Fill();
            Assert.Equal((.7f, 60f, 0f), (wet.Sea, cold.TemperatureK, cold.Sea));
            Assert.InRange(new PlanetChoices { Seed = seed, Type = BodyType.Desert, Sea = 0f }.Fill().TemperatureK, 255f, 335f);
        }
        // Every kind there is comes up.
        Assert.Equal(6, Enumerable.Range(0, 500).Select(s => new PlanetChoices { Seed = (ulong)s }.Fill().Type).Distinct().Count());
        Assert.Throws<ArgumentException>(new PlanetChoices { Type = BodyType.Frozen, Sea = .5f }.Fill);
    }

    [Fact]
    public void One_that_starts_from_another_changes_only_what_was_chosen()
    {
        string code = PlanetCode.Encode(Blue);
        Assert.Equal(Blue, new PlanetChoices { From = code }.Fill());
        Assert.Equal(Blue with { Sea = .3f, Seed = 7 }, new PlanetChoices { From = code, Sea = .3f, Seed = 7 }.Fill());
        Assert.Contains("235", Assert.Throws<ArgumentException>(new PlanetChoices { From = code, TemperatureK = 100f }.Fill).Message);
        Assert.Throws<FormatException>(new PlanetChoices { From = "nonsense" }.Fill);
    }

    // ── the planets themselves ──────────────────────────────────────────────

    [Fact]
    public void Each_setting_does_what_it_says()
    {
        static PlanetSurface Made(PlanetParams p) => new WorldGenerator().Generate(p.ToBody(), 64)!;
        static double Spread(PlanetSurface s)
        {
            double mean = s.Heights.Average(h => (double)h);
            return Math.Sqrt(s.Heights.Average(h => (h - mean) * (h - mean)));
        }
        PlanetSurface blue = Made(Blue);
        Same(blue, Made(Blue));
        Assert.InRange(blue.SeaCover, .57f, .63f);
        Assert.InRange(Made(Blue with { Sea = .2f }).SeaCover, .17f, .23f);
        Assert.Equal(SeaType.None, Made(Blue with { Sea = 0f }).Sea);
        Assert.Equal(RockType.Carbon, Made(Blue with { Rock = RockType.Carbon }).Rock);
        Assert.False(blue.Heights.AsSpan().SequenceEqual(Made(Blue with { Seed = 1 }).Heights));
        Assert.True(Spread(Made(Blue with { Gravity = .3f })) > 1.3 * Spread(blue), "Mountains should stand higher where there's less gravity.");
        PlanetParams bare = Blue with { Type = BodyType.Airless, Atmosphere = AtmosphereType.None, Sea = 0f, Craters = 0f };
        Assert.True(Spread(Made(bare with { Mountains = 1f })) > 1.3 * Spread(Made(bare with { Mountains = 0f })), "More mountains should make it rougher.");
        Assert.True(blue.Ground.Contains(GroundType.Grass));
        Assert.DoesNotContain(GroundType.Grass, Made(Blue with { Sea = 0f }).Ground);   // nothing grows without water
        Assert.True(Made(Blue with { TemperatureK = 250f }).Ground.Count(g => g == GroundType.Ice) > blue.Ground.Count(g => g == GroundType.Ice));
    }

    [Fact]
    public void Mountains_are_never_too_high_to_write_down()
    {
        foreach (float gravity in new[] { .01f, .03f, .1f })
            foreach (float radius in new[] { 200f, 1500f, 15_000f })
                foreach (BodyType type in new[] { BodyType.Airless, BodyType.Lava, BodyType.Frozen, BodyType.Desert })
                {
                    PlanetSurface s = new WorldGenerator().Generate((Blue with { Type = type, Atmosphere = AtmosphereType.None, Sea = 0f, Gravity = gravity, RadiusKm = radius, Mountains = 1f, Craters = .5f }).ToBody(), 32)!;
                    // Any at the limit would have had their tops cut off flat.
                    Assert.InRange(s.Heights.Max(h => Math.Abs((int)h)), 1, short.MaxValue - 1);
                }
    }

    /// If this fails on purpose, raise GalaxyMath.AlgorithmVersion: everyone's saved codes make other planets now, and they were promised notice of that.
    [Fact]
    public void The_same_code_does_not_make_another_planet_by_accident()
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (PlanetParams p in new[] { Blue, new PlanetChoices { Seed = 1, Type = BodyType.Airless }.Fill(), new PlanetChoices { Seed = 2, Type = BodyType.Frozen }.Fill(), new PlanetChoices { Seed = 3, Type = BodyType.Lava }.Fill() })
        {
            hash.AppendData(Encoding.ASCII.GetBytes(PlanetCode.Encode(p)));
            PlanetSurface s = new WorldGenerator().Generate(p.ToBody(), 64)!;
            hash.AppendData(MemoryMarshal.AsBytes(s.Heights.AsSpan()));
            hash.AppendData(MemoryMarshal.AsBytes(s.Ground.AsSpan()));
        }
        Assert.Equal("AA540D6C2B902BA9DA1F14801DFD2A16", Convert.ToHexString(hash.GetHashAndReset())[..32]);
    }
}
