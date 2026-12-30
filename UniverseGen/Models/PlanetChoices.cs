using System.Security.Cryptography;
using UniverseGen.Generation;

namespace UniverseGen.Models;

/// <summary>
/// What someone wants a planet of their own to be like: any of <see cref="PlanetParams"/>, and null for whatever they don't mind about.
/// <see cref="Fill"/> picks the rest to go with it. That's all from the seed, and choosing one thing leaves the others as they were, as far as they still go together.
/// Or it takes the rest from another planet (<see cref="From"/>), for changing one that's nearly right.
/// </summary>
public sealed record PlanetChoices
{
    /// The code of a planet to start from: this one is the same but for what's chosen, even if that no longer goes together.
    public string? From { get; init; }
    public BodyType? Type { get; init; }
    public AtmosphereType? Atmosphere { get; init; }
    public float? RadiusKm { get; init; }
    public float? Gravity { get; init; }
    public float? TemperatureK { get; init; }
    public float? Sea { get; init; }
    public float? Mountains { get; init; }
    public float? Craters { get; init; }
    public RockType? Rock { get; init; }
    /// Null is a different planet every time, unless it starts from another.
    public ulong? Seed { get; init; }

    /// <summary>
    /// A whole planet's settings. Throws <see cref="ArgumentException"/> if what was chosen doesn't go together, or is out of its limits, and
    /// <see cref="FormatException"/> if what it starts from isn't a planet's code.
    /// </summary>
    public PlanetParams Fill()
    {
        PlanetParams p = From != null ? On(PlanetCode.Decode(From)) : Pick();
        p.Validate();
        return p;
    }

    private PlanetParams On(PlanetParams from) => new()
    {
        Type = Type ?? from.Type, Atmosphere = Atmosphere ?? from.Atmosphere, RadiusKm = RadiusKm ?? from.RadiusKm, Gravity = Gravity ?? from.Gravity,
        TemperatureK = TemperatureK ?? from.TemperatureK, Sea = Sea ?? from.Sea, Mountains = Mountains ?? from.Mountains, Craters = Craters ?? from.Craters,
        Rock = Rock ?? from.Rock, Seed = Seed ?? from.Seed,
    };

    private PlanetParams Pick()
    {
        ulong seed = Seed ?? BitConverter.ToUInt64(RandomNumberGenerator.GetBytes(8));
        // Not in step with what the planet itself is made from.
        ulong rng = seed ^ 0x6f776e706c616e65UL;
        float Roll() => (WorldGenerator.Next(ref rng) >> 40) / (float)(1 << 24);
        // All of them, whichever are needed, so that the rest stay the same.
        float kind = Roll(), air = Roll(), heat = Roll(), size = Roll(), density = Roll(), face = Roll();
        float Between(float low, float high, float part) => low + (high - low) * part;

        BodyType type = Type ?? PickType(kind);
        bool sea = Sea > 0f && type != BodyType.Lava || type == BodyType.OceanWorld;
        AtmosphereType atmosphere = Atmosphere ?? type switch
        {
            BodyType.Lava or BodyType.Airless => AtmosphereType.None,
            BodyType.Frozen => air < .7f ? AtmosphereType.None : AtmosphereType.Thin,
            _ when sea && TemperatureK > 390f => AtmosphereType.Thick,
            BodyType.OceanWorld => air < .85f ? AtmosphereType.Breathable : AtmosphereType.Thick,
            BodyType.Terrestrial => air < .7f ? AtmosphereType.Breathable : air < .85f ? AtmosphereType.Thin : AtmosphereType.Toxic,
            _ => air < .3f ? AtmosphereType.Breathable : air < .75f || sea ? AtmosphereType.Thin : air < .85f ? AtmosphereType.Toxic : AtmosphereType.None,
        };
        float temperature = TemperatureK ?? type switch
        {
            BodyType.Lava => Between(700f, 1800f, heat),
            BodyType.Frozen => Between(40f, 170f, heat),
            BodyType.Airless => Between(120f, 420f, heat),
            BodyType.Desert => Between(255f, 335f, heat),
            _ => Between(274f, 306f, heat),
        };
        // Bigger planets press themselves denser, and ice is lighter than rock. Either of size and gravity says about what the other is.
        float heavy = type == BodyType.Frozen ? Between(.34f, .5f, density) : type == BodyType.Airless ? Between(.55f, .75f, density) : Between(.8f, 1.15f, density);
        float radius = RadiusKm ?? (Gravity is { } g ? Math.Clamp(g / heavy * WorldGenerator.EarthRadiusKm, PlanetParams.SmallestKm, PlanetParams.LargestKm) : type switch
        {
            BodyType.Frozen => Between(700f, 3200f, size),
            BodyType.Airless => Between(900f, 4500f, size),
            _ => Between(4200f, 8600f, size),
        });
        float gravity = Gravity ?? Math.Clamp(radius / WorldGenerator.EarthRadiusKm * heavy, PlanetParams.SmallestGravity, PlanetParams.LargestGravity);

        SurfaceType surface = face < .4f ? SurfaceType.Mountainous : face < .7f ? SurfaceType.Flat : face < .85f && !sea ? SurfaceType.Cratered : SurfaceType.Oceanic;
        var like = new StarSystemBody("", type, atmosphere, surface, 1f, 1f, radius / WorldGenerator.EarthRadiusKm, temperature, gravity, 0, false, false);
        var traits = WorldGenerator.Traits.Of(like, seed);
        return new PlanetParams
        {
            Type = type, Atmosphere = atmosphere, RadiusKm = radius, Gravity = gravity, TemperatureK = temperature,
            Sea = Sea ?? traits.Sea, Mountains = Mountains ?? traits.Mountains, Craters = Craters ?? traits.Craters, Rock = Rock ?? traits.Rock, Seed = seed,
        };
    }

    /// One of the types that what they chose could be, by chance. If it couldn't be any, whichever it is says why.
    private BodyType PickType(float roll)
    {
        bool wet = Sea > 0f, dry = Sea == 0f;
        bool Between(float low, float high) => TemperatureK is not { } t || t >= low && t <= high;
        bool water = Atmosphere != AtmosphereType.None && Between(235f, Atmosphere is null or AtmosphereType.Thick ? 700f : 390f);
        (BodyType Type, float Often, bool Could)[] all =
        [
            (BodyType.Terrestrial, .4f, wet ? water : Between(180f, 500f)),
            (BodyType.OceanWorld, .15f, !dry && !(Sea < .5f) && water),
            (BodyType.Desert, .15f, wet ? water && Sea < .3f : Between(220f, 700f)),
            (BodyType.Frozen, .1f, !wet && Between(0f, 235f)),
            (BodyType.Airless, .1f, !wet && Atmosphere is null or AtmosphereType.None),
            (BodyType.Lava, .1f, Between(500f, float.MaxValue) && (!wet || !water || Sea < .5f)),
        ];
        float part = roll * all.Sum(t => t.Could ? t.Often : 0f);
        BodyType last = BodyType.Terrestrial;
        foreach (var t in all)
        {
            if (!t.Could) continue;
            last = t.Type;
            if ((part -= t.Often) < 0f) break;
        }
        return last;
    }
}
