using UniverseGen.Generation;

namespace UniverseGen.Models;

/// <summary>
/// Where a <see cref="LandPatch"/> is: one of the squares that a planet divides into. A planet has six faces, as the cells of a
/// <see cref="CubeGrid"/> do, and each face divides into so many squares each way, so squares meet all the way round. As a planet is round,
/// they can't all be the same size: in the middle of a face points are about a tenth further apart than on average, and near its edges up to a quarter
/// closer together one way than that. Near the corners of a face squares lean as well. <see cref="LandPatch.Direction"/> gives exactly where each point is.
/// </summary>
/// <param name="Face">Which face, from 0 to 5.</param>
/// <param name="Column">Which square along the face, from 0.</param>
/// <param name="Row">Which square down the face, from 0.</param>
/// <param name="Across">How many squares there are along each side of a face.</param>
/// <param name="Size">How many points there are along each side of the square: a power of two, at least 128.</param>
public readonly record struct LandSquare(int Face, int Column, int Row, int Across, int Size)
{
    /// The usual steps down from a whole planet: Lands are about 1,000 km across, each of 20 by 20 Grounds, each of 6 by 6 Sites. A small moon has one Land to a face, however small
    /// that is, and as many Grounds in it as there's room for at their usual size.
    public const int GroundsInLand = 20, SitesInGround = 6, LandSize = 2048, GroundSize = 2048, SiteSize = 8192;

    /// The Land in a direction from the planet's centre, with points about 500 m apart.
    public static LandSquare Land(float radiusKm, double x, double y, double z) => At(x, y, z, AcrossFace(radiusKm, LandStep.Land), LandSize);
    /// The Ground there, with points about 25 m apart.
    public static LandSquare Ground(float radiusKm, double x, double y, double z) => At(x, y, z, AcrossFace(radiusKm, LandStep.Ground), GroundSize);
    /// The Site there, with points about a metre apart.
    public static LandSquare Site(float radiusKm, double x, double y, double z) => At(x, y, z, AcrossFace(radiusKm, LandStep.Site), SiteSize);

    /// How many squares there are along each side of a face, at each step.
    public static int AcrossFace(float radiusKm, LandStep step)
    {
        int lands = Math.Max((int)Math.Round(radiusKm * FaceSide / 1024), 1);
        int grounds = lands > 1 ? lands * GroundsInLand : Math.Max((int)Math.Round(radiusKm * FaceSide / 1024 * GroundsInLand), 1);
        return step switch { LandStep.Planet => 1, LandStep.Land => lands, LandStep.Ground => grounds, _ => grounds * SitesInGround };
    }

    /// How long the side of a face is, on average, on a planet with a radius of 1.
    internal const double FaceSide = 1.4472025091165353;

    /// The square in a direction from the planet's centre, of so many along each side of a face.
    public static LandSquare At(double x, double y, double z, int across, int size)
    {
        var (face, column, row) = CubeGrid.Locate(x, y, z);
        return new(face, Math.Clamp((int)(column * across), 0, across - 1), Math.Clamp((int)(row * across), 0, across - 1), across, size);
    }

    /// How many metres apart its points are, on average over the planet.
    public double Metres(float radiusKm) => radiusKm * 1000.0 * FaceSide / ((double)Across * Size);

    /// The square next to it in one of eight ways, as on a <see cref="CubeGrid"/>, over the edge of the face too; or null at the corners, where only three faces meet.
    public LandSquare? Next(int way)
    {
        var (face, column, row) = CubeGrid.Step(Face, Column, Row, way, Across);
        return face < 0 ? null : this with { Face = face, Column = column, Row = row };
    }

    /// <summary>The bigger squares that this one is made from: the one it's in, and any others that it's near the edge of.</summary>
    /// <param name="across">How many of the bigger squares there are along each side of a face.</param>
    /// <param name="size">How many points along each side they have.</param>
    public IReadOnlyList<LandSquare> Needs(int across, int size)
    {
        int near = Math.Min(LandMosaic.Margin, size);
        double cells = (double)across * size / Across;
        int First(int at) => (int)Math.Floor((at * cells - near) / size);
        int Last(int at) => (int)Math.Ceiling(((at + 1) * cells + near) / size) - 1;
        var needs = new List<LandSquare>();
        for (int row = First(Row); row <= Last(Row); row++)
            for (int column = First(Column); column <= Last(Column); column++)
            {
                var (face, c, r) = CubeGrid.Wrap(Face, column, row, across);
                if (face >= 0 && new LandSquare(face, c, r, across, size) is var square && !needs.Contains(square)) needs.Add(square);
            }
        return needs;
    }

    internal bool IsValid => Face is >= 0 and < 6 && Across > 0 && (uint)Column < (uint)Across && (uint)Row < (uint)Across;
}
