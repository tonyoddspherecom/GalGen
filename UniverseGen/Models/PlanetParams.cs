using System.Security.Cryptography;
using System.Text;
using UniverseGen.Generation;

namespace UniverseGen.Models;

/// <summary>
/// Everything that makes a solid planet or moon of someone's own what it is. The same settings always make the same planet, down to its smallest streams, so they
/// (or <see cref="PlanetCode"/>, which is all of them in a short piece of text) are all that anyone has to keep of it.
/// <see cref="Of"/> has those of a planet or moon that's in a galaxy, and <see cref="PlanetChoices"/> makes up whatever nobody chose.
/// </summary>
public sealed record PlanetParams
{
    /// Any smaller, and it wouldn't have pulled itself round.
    public const float SmallestKm = WorldGenerator.SmallestRoundMoonKm;
    /// Two and a half Earths. Bigger ones are giants, with no ground.
    public const float LargestKm = 2.5f * WorldGenerator.EarthRadiusKm;
    public const float SmallestGravity = .01f, LargestGravity = 5f;
    /// A planet has at least this much sea, or none.
    public const float SmallestSea = WorldGenerator.Traits.SmallestSea;
    public const float LargestSea = .99f;

    /// Terrestrial, OceanWorld, Desert, Lava, Frozen or Airless.
    public BodyType Type { get; init; }
    public AtmosphereType Atmosphere { get; init; }
    public float RadiusKm { get; init; }
    /// Where 1 is the Earth's. Mountains stand higher where there's less.
    public float Gravity { get; init; }
    /// On average. It's colder at the poles and up mountains.
    public float TemperatureK { get; init; }
    /// How much of it is under the sea, from 0 to 1: of lava on a planet of lava, and water on any other.
    public float Sea { get; init; }
    /// How strongly mountains are pushed up, from 0 to 1. It's still gravity that says how high they can stand.
    public float Mountains { get; init; }
    /// How thick with craters it is, from 0 to 1.
    public float Craters { get; init; }
    /// What it's mostly made of, which gives it its colour.
    public RockType Rock { get; init; }
    /// Where everything is on it.
    public ulong Seed { get; init; }

    /// Whether there can be water on the ground: neither frozen all through, nor boiled away. Heavy air keeps it from boiling for longer.
    internal static bool CanBeWet(AtmosphereType air, float temperature) =>
        air != AtmosphereType.None && temperature >= 235f && temperature <= (air == AtmosphereType.Thick ? 700f : 390f);

    /// <summary>Throws <see cref="ArgumentException"/> saying what's wrong with the first setting that's out of its limits, or doesn't go with another.</summary>
    public void Validate()
    {
        static void Require(bool ok, string what)
        {
            if (!ok) throw new ArgumentException(what);
        }
        Require(Type is BodyType.Terrestrial or BodyType.OceanWorld or BodyType.Desert or BodyType.Lava or BodyType.Frozen or BodyType.Airless,
            $"{nameof(Type)} must be Terrestrial, OceanWorld, Desert, Lava, Frozen or Airless: a planet of your own has to be solid");
        Require(Enum.IsDefined(Atmosphere), $"{nameof(Atmosphere)} must be None, Thin, Thick, Toxic or Breathable");
        Require(Rock < RockType.None, $"{nameof(Rock)} must be Silicate, Basalt, IronOxide, Carbon, Sulphur or Tholins");
        Require(RadiusKm is >= SmallestKm and <= LargestKm, FormattableString.Invariant($"{nameof(RadiusKm)} must be {SmallestKm} to {MathF.Floor(LargestKm)}"));
        Require(Gravity is >= SmallestGravity and <= LargestGravity, $"{nameof(Gravity)} must be 0.01 to 5, where 1 is the Earth's");
        Require(TemperatureK is >= 10f and <= 10_000f, $"{nameof(TemperatureK)} must be 10 to 10,000");
        Require(Mountains is >= 0f and <= 1f, $"{nameof(Mountains)} must be 0 to 1");
        Require(Craters is >= 0f and <= 1f, $"{nameof(Craters)} must be 0 to 1");
        Require(Sea is 0f or >= SmallestSea and <= LargestSea, "Sea must be 0, or 0.02 to 0.99");

        Require(Type != BodyType.Airless || Atmosphere == AtmosphereType.None, "An Airless planet can't have an atmosphere: make it Terrestrial or Desert, or its atmosphere None");
        Require(Type != BodyType.OceanWorld || Sea > 0f, "An OceanWorld has to have some sea: make it Terrestrial or Desert, or give it some");
        if (Sea == 0f || Type == BodyType.Lava) return;
        Require(Type is not (BodyType.Airless or BodyType.Frozen), $"{(Type == BodyType.Frozen ? "A Frozen" : "An Airless")} planet has no sea: make it Terrestrial or an OceanWorld, or its sea 0");
        Require(Atmosphere != AtmosphereType.None, "A sea needs air over it: give it an atmosphere, or make its sea 0");
        Require(CanBeWet(Atmosphere, TemperatureK), "A sea needs a temperature of 235 to 390 K, or up to 700 K under a Thick atmosphere: change that, or make its sea 0");
    }

    /// The settings of a planet that's in a galaxy, or of a moon by way of <see cref="WorldGenerator.AsPlanet"/>. They make it again exactly. Null if it isn't solid.
    public static PlanetParams? Of(StarSystemBody planet)
    {
        if (planet.Own != null) return planet.Own;
        if (planet.Type is BodyType.AsteroidBelt or BodyType.GasGiant or BodyType.IceGiant) return null;
        var traits = WorldGenerator.Traits.Of(planet);
        return new PlanetParams
        {
            Type = planet.Type, Atmosphere = planet.Atmosphere, RadiusKm = planet.RadiusEarth * WorldGenerator.EarthRadiusKm, Gravity = planet.GravitySurface,
            TemperatureK = planet.TemperatureK, Sea = traits.Sea, Mountains = traits.Mountains, Craters = traits.Craters, Rock = traits.Rock, Seed = WorldGenerator.Seed(planet),
        };
    }

    /// Something to tell one from another by, as nobody has named it.
    public string Name() => "Planet " + Fingerprint()[..6].ToUpperInvariant();

    /// A short name for exactly this planet, for keeping what's made of it under.
    public string Fingerprint() => Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(PlanetCode.Encode(this))))[..32];

    /// The planet, as if it were in a system. It's by itself, so there's nothing to know about its orbit.
    public StarSystemBody ToBody()
    {
        Validate();
        float radius = RadiusKm / WorldGenerator.EarthRadiusKm;
        SurfaceType surface = Type switch
        {
            BodyType.Lava => SurfaceType.Volcanic,
            BodyType.Frozen => SurfaceType.Icy,
            _ => Sea >= .5f ? SurfaceType.Oceanic : Craters >= .5f ? SurfaceType.Cratered : Mountains > .5f ? SurfaceType.Mountainous : SurfaceType.Flat,
        };
        return new StarSystemBody(Name(), Type, Atmosphere, surface, 1f, Gravity * radius * radius, radius, TemperatureK, Gravity, 0, false, CanBeWet(Atmosphere, TemperatureK)) { Own = this };
    }
}
