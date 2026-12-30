using UniverseGen.Generation;

namespace UniverseGen.Models;

/// <summary>
/// A square of a planet's land, in more detail than the land it was made from: a <see cref="PlanetLand"/>, or bigger patches.
/// Points are by row from the top, and along each row. The first point of one patch comes right after the last one of the patch before it.
/// </summary>
public sealed class LandPatch
{
    /// Which square of the planet it is.
    public LandSquare Square { get; }
    /// Points along each side.
    public int Size { get; }
    /// Between one point and the next, on average over the planet.
    public float Metres { get; }
    public float RadiusKm { get; }
    /// Metres above sea level of the solid ground, under any water, ice or lava.
    public float[] Heights { get; }
    /// Metres of water, ice or lava lying on it, with any crust that's on that; <see cref="Ground"/> says which.
    public float[] Cover { get; }
    /// How much water runs through, as <see cref="PlanetLand.FlowToByte"/> gives it.
    public byte[] Flow { get; }
    /// Which of eight ways it runs on, as on a <see cref="CubeGrid"/>, which at the edges can be off the patch; or <see cref="PlanetLand.Nowhere"/> for sea, where a trickle sinks into a hollow on the edge, and where water dries up: lakes that nothing runs out of, and the lowest places of dry hollows.
    public byte[] Downstream { get; }
    public GroundType[] Ground { get; }
    public bool[] Sea { get; }
    /// The land before river beds were cut in it, which is what a smaller patch starts from: it cuts its own.
    internal float[] Uncut { get; }
    /// On a dry world, the land as it was before it dried up, which is what a smaller patch starts from; or null.
    internal LandPatch? Past { get; init; }
    /// How much sand has blown there, from 0 to 255, for a dry world's past; or null.
    internal byte[]? Sand { get; init; }
    internal PatchFrame Frame => _frame;
    private readonly PatchFrame _frame;

    internal LandPatch(PatchFrame frame, float[] heights, float[] cover, byte[] flow, byte[] downstream, GroundType[] ground, bool[] sea, float[] uncut)
    {
        (_frame, Square, Size, Metres, RadiusKm) = (frame, frame.Square, frame.Size, (float)frame.Metres, (float)(frame.Radius / 1000));
        (Heights, Cover, Flow, Downstream, Ground, Sea, Uncut) = (heights, cover, flow, downstream, ground, sea, uncut);
    }

    /// The direction of a point from the planet's centre, one unit long.
    public (double X, double Y, double Z) Direction(int point) => _frame.Direction(point % Size, point / Size);
}

/// Land that more detailed land can be made from. Its cells are those of a <see cref="CubeGrid"/>, or some of them.
internal interface ILand
{
    double Metres { get; }
    /// Cells along each side of a face.
    int Total { get; }
    /// The cell at a place on a face, counted in cells from its corner, and how far from the cell's middle the place is: along the row and down, from -½ to ½.
    (int Cell, float Right, float Down) Find(int face, double column, double row);
    /// The next cell in one of eight ways, or -1.
    int Next(int cell, int way);
    /// The cell that water runs on to, or -1.
    int Onward(int cell);
    (double X, double Y, double Z) Where(int cell);
    float Height(int cell);
    float Ice(int cell);
    /// Metres above sea level of the top of the lake a cell is in, or NaN.
    float Lake(int cell);
    bool Sea(int cell);
    float Flow(int cell);
    GroundType Ground(int cell);
    /// How much sand has blown there, from 0 to 1.
    float Sand(int cell);
}

/// <summary>Where the points of a patch are. Places are in columns and rows of it, with fractions, and can be some way outside it, even past the edge of the face.</summary>
internal sealed class PatchFrame
{
    public LandSquare Square { get; }
    public int Size { get; }
    public double Metres { get; }
    /// The planet's, in metres.
    public double Radius { get; }
    /// Points along each side of the face, and how many come before this square's first column and row.
    public double Total { get; }
    public double Left { get; }
    public double Top { get; }

    public PatchFrame(LandSquare square, float radiusKm) : this(square, square.Size, radiusKm * 1000.0) { }

    private PatchFrame(LandSquare square, int size, double radius)
    {
        (Square, Size, Radius, Total, Left, Top) = (square, size, radius, (double)square.Across * size, (double)square.Column * size, (double)square.Row * size);
        Metres = radius * LandSquare.FaceSide / Total;
    }

    /// The same square with a different number of points.
    public PatchFrame With(int size) => new(Square, size, Radius);

    public (double X, double Y, double Z) Direction(double column, double row) =>
        CubeGrid.Direction(Square.Face, (Left + column + .5) / Total, (Top + row + .5) / Total);

    /// Metres from the planet's centre to a place at sea level.
    public (double X, double Y, double Z) Place(double column, double row)
    {
        var (x, y, z) = Direction(column, row);
        return (x * Radius, y * Radius, z * Radius);
    }

    /// The column and row a direction goes through, whether or not they're on the patch.
    public (double Column, double Row) Find(double x, double y, double z)
    {
        var (column, row) = CubeGrid.OnFace(Square.Face, x, y, z);
        return (column * Total - Left - .5, row * Total - Top - .5);
    }

    public bool Holds(double column, double row) => column > -.5 && row > -.5 && column < Size - .5 && row < Size - .5;

    /// How much ground a point stands for, next to the average.
    public float Area(double column, double row)
    {
        var (o, c, r) = (Place(column, row), Place(column + 1, row), Place(column, row + 1));
        double cx = c.X - o.X, cy = c.Y - o.Y, cz = c.Z - o.Z, rx = r.X - o.X, ry = r.Y - o.Y, rz = r.Z - o.Z;
        double x = cy * rz - cz * ry, y = cz * rx - cx * rz, z = cx * ry - cy * rx;
        return (float)(Math.Sqrt(x * x + y * y + z * z) / (Metres * Metres));
    }

    /// What turns columns and rows into distances on the ground, near the middle of the square: a distance across and one down, in average steps between points.
    public (float Across, float Lean, float Down) Shape()
    {
        double at = Size / 2.0 - .5;
        var (o, c, r) = (Place(at, at), Place(at + 1, at), Place(at, at + 1));
        double cx = c.X - o.X, cy = c.Y - o.Y, cz = c.Z - o.Z, rx = r.X - o.X, ry = r.Y - o.Y, rz = r.Z - o.Z;
        double across = Math.Sqrt(cx * cx + cy * cy + cz * cz), lean = (cx * rx + cy * ry + cz * rz) / across;
        return ((float)(across / Metres), (float)(lean / Metres), (float)(Math.Sqrt(rx * rx + ry * ry + rz * rz - lean * lean) / Metres));
    }

    /// What turns metres in any direction into columns and rows, near a place.
    public ((double X, double Y, double Z) Column, (double X, double Y, double Z) Row) Turner(double column, double row)
    {
        var (o, c, r) = (Place(column, row), Place(column + 1, row), Place(column, row + 1));
        double cx = c.X - o.X, cy = c.Y - o.Y, cz = c.Z - o.Z, rx = r.X - o.X, ry = r.Y - o.Y, rz = r.Z - o.Z;
        double cc = cx * cx + cy * cy + cz * cz, rr = rx * rx + ry * ry + rz * rz, cr = cx * rx + cy * ry + cz * rz, d = cc * rr - cr * cr;
        return (((cx * rr - rx * cr) / d, (cy * rr - ry * cr) / d, (cz * rr - rz * cr) / d), ((rx * cc - cx * cr) / d, (ry * cc - cy * cr) / d, (rz * cc - cz * cr) / d));
    }
}
