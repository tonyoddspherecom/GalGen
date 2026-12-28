namespace UniverseGen.Models;

/// <summary>One of a planet's great rivers, for drawing as a line on its <see cref="PlanetSurface"/>.</summary>
/// <param name="Points">
/// The places it runs through, from where it's big enough to count to where it ends: just out to sea, on the river it joins (which has
/// the same point), or at the edge of the ice.
/// </param>
public sealed record PlanetRiver(RiverPoint[] Points);

/// <summary>A place on a river.</summary>
/// <param name="X">With Y and Z, the direction from the planet's centre, one unit long.</param>
/// <param name="Y">North is up, as it is for <see cref="PlanetSurface"/>.</param>
/// <param name="Z">See X.</param>
/// <param name="Flow">Cubic metres a second.</param>
public readonly record struct RiverPoint(float X, float Y, float Z, float Flow);
