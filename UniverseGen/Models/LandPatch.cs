using UniverseGen.Generation;

namespace UniverseGen.Models;

/// <summary>
/// A square of a planet's land, in more detail than the land it was made from: a <see cref="PlanetLand"/>, or a bigger patch.
/// Points are by row from the north, and along each row from the west.
/// </summary>
public sealed class LandPatch : ILand
{
    /// Points along each side.
    public int Size { get; }
    /// Between one point and the next.
    public float Metres { get; }
    public float RadiusKm { get; }
    /// Metres above sea level of the solid ground, under any water or ice.
    public float[] Heights { get; }
    /// Metres of water or ice lying on it; <see cref="Ground"/> says which.
    public float[] Cover { get; }
    /// How much water runs through, as <see cref="PlanetLand.FlowToByte"/> gives it.
    public byte[] Flow { get; }
    /// Which of eight ways it runs on, as on a <see cref="CubeGrid"/>; or <see cref="PlanetLand.Nowhere"/> for sea, and where it leaves the patch.
    public byte[] Downstream { get; }
    public GroundType[] Ground { get; }
    public bool[] Sea { get; }
    /// The land before river beds were cut in it, which is what a smaller patch starts from: it cuts its own.
    internal float[] Uncut { get; }
    internal PatchFrame Frame { get; }

    internal LandPatch(PatchFrame frame, float[] heights, float[] cover, byte[] flow, byte[] downstream, GroundType[] ground, bool[] sea, float[] uncut)
    {
        (Frame, Size, Metres, RadiusKm) = (frame, frame.Size, (float)frame.Metres, (float)(frame.Radius / 1000));
        (Heights, Cover, Flow, Downstream, Ground, Sea, Uncut) = (heights, cover, flow, downstream, ground, sea, uncut);
    }

    /// The direction of a point from the planet's centre, one unit long.
    public (double X, double Y, double Z) Direction(int point) => Frame.Direction(point % Size, point / Size);

    /// How many tiles of a size this divides into each way, leaving a margin where they'd need to know what's past its edges.
    public int Tiles(int size, double metres) => (int)((Size - 10) * Frame.Metres / (size * metres));

    double ILand.Metres => Metres;

    (int Cell, float Right, float Down) ILand.Find(double x, double y, double z)
    {
        var (column, row) = Frame.Find(x, y, z);
        int c = Math.Clamp((int)Math.Round(column), 0, Size - 1), r = Math.Clamp((int)Math.Round(row), 0, Size - 1);
        return (r * Size + c, (float)Math.Clamp(column - c, -.5, .5), (float)Math.Clamp(row - r, -.5, .5));
    }

    int ILand.Next(int cell, int way)
    {
        int column = cell % Size + CubeGrid.Across[way], row = cell / Size + CubeGrid.Down[way];
        return (uint)column < (uint)Size && (uint)row < (uint)Size ? row * Size + column : -1;
    }

    (double X, double Y, double Z) ILand.Where(int cell) => Direction(cell);
    float ILand.Height(int cell) => Uncut[cell];
    float ILand.Ice(int cell) => Ground[cell] == GroundType.Ice && !Sea[cell] ? Cover[cell] : 0f;
    bool ILand.Sea(int cell) => Sea[cell];
    float ILand.Flow(int cell) => PlanetLand.ByteToFlow(Flow[cell]);
    int ILand.Downstream(int cell) => Downstream[cell];
    GroundType ILand.Ground(int cell) => Ground[cell];
}

/// Land that more detailed land can be made from.
internal interface ILand
{
    double Metres { get; }
    /// The cell a direction goes through, and how far from its middle, in cells: along the row and down, from -½ to ½.
    (int Cell, float Right, float Down) Find(double x, double y, double z);
    /// The next cell in one of eight ways, or -1.
    int Next(int cell, int way);
    (double X, double Y, double Z) Where(int cell);
    float Height(int cell);
    float Ice(int cell);
    bool Sea(int cell);
    float Flow(int cell);
    int Downstream(int cell);
    GroundType Ground(int cell);
}

/// <summary>Where a patch is: a square on a flat sheet laid against the planet. The biggest touches it in the middle, with north up, and its parts lie on the same sheet.</summary>
internal sealed class PatchFrame
{
    public int Size { get; }
    public double Metres { get; }
    /// How far east and north the square's middle is of where the sheet touches, in metres.
    private readonly double _right, _up;
    /// The planet's, in metres.
    public double Radius { get; }
    public (double X, double Y, double Z) Centre { get; }
    public (double X, double Y, double Z) East { get; }
    public (double X, double Y, double Z) North { get; }

    public PatchFrame((double X, double Y, double Z) centre, double radius, int size, double metres)
    {
        (Size, Metres, Radius) = (size, metres, radius);
        double l = Math.Sqrt(centre.X * centre.X + centre.Y * centre.Y + centre.Z * centre.Z);
        var (x, y, z) = Centre = (centre.X / l, centre.Y / l, centre.Z / l);
        double flat = Math.Sqrt(x * x + z * z);
        East = flat < 1e-9 ? (1, 0, 0) : (z / flat, 0, -x / flat);
        // The centre crossed with east.
        North = (y * East.Z - z * East.Y, z * East.X - x * East.Z, x * East.Y - y * East.X);
    }

    private PatchFrame(PatchFrame sheet, int size, double metres, double right, double up)
    {
        (Size, Metres, Radius, Centre, East, North) = (size, metres, sheet.Radius, sheet.Centre, sheet.East, sheet.North);
        (_right, _up) = (sheet._right + right, sheet._up + up);
    }

    /// The same square with a different number of points.
    public PatchFrame With(int size) => new(this, size, Metres * Size / size, 0, 0);
    /// Another square on the same sheet, so far east and north of this one's middle, in metres.
    public PatchFrame Part(int size, double metres, double right, double up) => new(this, size, metres, right, up);

    /// How far east and north of where the sheet touches a column and a row are, in metres.
    public double Right(double column) => (column + .5 - Size / 2.0) * Metres + _right;
    public double Up(double row) => (Size / 2.0 - row - .5) * Metres + _up;

    /// Metres from the planet's centre to a place on the square, which is flat.
    public (double X, double Y, double Z) Flat(double column, double row)
    {
        double e = Right(column), n = Up(row);
        return (Centre.X * Radius + East.X * e + North.X * n, Centre.Y * Radius + East.Y * e + North.Y * n, Centre.Z * Radius + East.Z * e + North.Z * n);
    }

    public (double X, double Y, double Z) Direction(double column, double row)
    {
        double e = Right(column) / Radius, n = Up(row) / Radius;
        double x = Centre.X + East.X * e + North.X * n, y = Centre.Y + East.Y * e + North.Y * n, z = Centre.Z + East.Z * e + North.Z * n;
        double l = Math.Sqrt(x * x + y * y + z * z);
        return (x / l, y / l, z / l);
    }

    /// The column and row a direction goes through, with fractions, whether or not they're on the patch.
    public (double Column, double Row) Find(double x, double y, double z)
    {
        double l = x * Centre.X + y * Centre.Y + z * Centre.Z;
        if (l < .1) return (-1e9, -1e9);
        double e = (x * East.X + y * East.Y + z * East.Z) / l * Radius, n = (x * North.X + y * North.Y + z * North.Z) / l * Radius;
        return ((e - _right) / Metres + Size / 2.0 - .5, Size / 2.0 - .5 - (n - _up) / Metres);
    }

    public bool Holds(double column, double row) => column > -.5 && row > -.5 && column < Size - .5 && row < Size - .5;
}
