using UniverseGen.Models;

namespace UniverseGen.Generation;

/// <summary>
/// Makes the land of planets and moons that are partly melted. Like <see cref="AirlessGenerator"/> it takes what's on the bigger land's ground off, and puts it
/// back sharper: flows, rivers and cones of lava, and the crust on its seas (<see cref="Flows"/>). There are no craters, as lava has covered them all.
/// </summary>
public sealed class LavaGenerator
{
    /// <summary>Whether a planet is one of these. For a moon, ask about <see cref="WorldGenerator.AsPlanet"/> of it.</summary>
    public static bool Suits(StarSystemBody planet) => planet.Type == BodyType.Lava;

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
        return AirlessGenerator.Make(world, new Craters(world), from, radiusKm, square, threads, progress, cancellationToken, .009f);
    }

    private static WorldGenerator.World World(StarSystemBody planet, int threads)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(threads, 1);
        return Suits(planet) ? new WorldGenerator.World(planet) : throw new ArgumentException("Only for worlds of lava.", nameof(planet));
    }
}
