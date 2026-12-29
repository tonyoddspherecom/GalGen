using UniverseGen.Models;

namespace UniverseGen.Generation;

/// <summary>
/// Makes the land of planets and moons with a crust of ice frozen too hard to flow as glaciers do. Like <see cref="AirlessGenerator"/> it takes what's on the
/// bigger land's ground off, and puts it back sharper: cracks, ridges and plates (<see cref="Cracks"/>), and craters, which slump in ice, as it slowly gives way.
/// Where fresh ice has welled up there are plains with hardly any craters.
/// </summary>
public sealed class IceGenerator
{
    /// <summary>Whether a planet is one of these. For a moon, ask about <see cref="WorldGenerator.AsPlanet"/> of it.</summary>
    public static bool Suits(StarSystemBody planet) => planet.Type == BodyType.Frozen;

    /// <summary>Makes a whole planet.</summary>
    /// <param name="size">Cells along each side of the cube's six faces: a power of two, at least 64.</param>
    /// <param name="progress">Told how much is done, from 0 to 1.</param>
    public PlanetLand Generate(StarSystemBody planet, int size, int threads = 1, IProgress<float>? progress = null, CancellationToken cancellationToken = default)
    {
        if (size < 64 || !int.IsPow2(size)) throw new ArgumentOutOfRangeException(nameof(size), "Must be a power of two, and at least 64.");
        WorldGenerator.World world = World(planet, threads);
        return AirlessGenerator.Make(world, new Craters(world), size, threads, progress, cancellationToken);
    }

    /// <summary>Makes a square from a whole planet.</summary>
    public LandPatch Generate(StarSystemBody planet, PlanetLand from, LandSquare square, int threads = 1, IProgress<float>? progress = null, CancellationToken cancellationToken = default) =>
        Make(planet, from, from.RadiusKm, square, threads, progress, cancellationToken);

    /// <summary>Makes a square from bigger ones: at least those that <see cref="LandSquare.Needs"/> gives.</summary>
    public LandPatch Generate(StarSystemBody planet, IReadOnlyCollection<LandPatch> from, LandSquare square, int threads = 1, IProgress<float>? progress = null, CancellationToken cancellationToken = default)
    {
        if (from.Count == 0) throw new ArgumentException("There must be land to start from.", nameof(from));
        LandPatch like = from.First();
        PatchGenerator.Check(square, like.Metres, like.RadiusKm);
        return Make(planet, new LandMosaic(square, from), like.RadiusKm, square, threads, progress, cancellationToken);
    }

    private static LandPatch Make(StarSystemBody planet, ILand from, float radiusKm, LandSquare square, int threads, IProgress<float>? progress, CancellationToken cancellationToken)
    {
        WorldGenerator.World world = World(planet, threads);
        return AirlessGenerator.Make(world, new Craters(world), from, radiusKm, square, threads, progress, cancellationToken, .006f);
    }

    private static WorldGenerator.World World(StarSystemBody planet, int threads)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(threads, 1);
        return Suits(planet) ? new WorldGenerator.World(planet) : throw new ArgumentException("Only for worlds of ice.", nameof(planet));
    }
}
