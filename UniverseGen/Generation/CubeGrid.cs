using UniverseGen.Models;

namespace UniverseGen.Generation;

/// <summary>
/// The cells of a planet's six faces, and which are next to which, over the faces' edges too. Unlike the samples of a
/// <see cref="PlanetSurface"/>, each cell is a patch of ground of its own, that no other face has as well, so water can
/// run from one to the next and none is counted twice. Cells are nearly the same size everywhere.
/// </summary>
public sealed class CubeGrid
{
    /// The ways out of a cell: along the row and across the rows. The odd ones are diagonal.
    internal static readonly int[] Across = [1, 1, 0, -1, -1, -1, 0, 1], Down = [0, 1, 1, 1, 0, -1, -1, -1];
    public const int Ways = 8;

    /// Cells along each side of a face: a power of two.
    public int Size { get; }
    public int Count { get; }
    private readonly int _bits;
    private readonly int[] _offsets = new int[Ways];
    /// The cell over the edge from each one on the edge, by face, side (left, right, top, bottom) and place along it.
    private readonly int[] _over;
    /// Where the middle of each column (or row) is on a face, from -1 to 1, and how wide it is.
    private readonly float[] _place, _width;

    public CubeGrid(int size)
    {
        if (size < 4 || size > 16384 || !int.IsPow2(size)) throw new ArgumentOutOfRangeException(nameof(size), "Must be a power of two, from 4 to 16384.");
        Size = size;
        Count = checked(PlanetSurface.Faces * size * size);
        _bits = int.Log2(size);
        for (int way = 0; way < Ways; way++) _offsets[way] = Down[way] * size + Across[way];
        _place = new float[size];
        _width = new float[size];
        for (int i = 0; i < size; i++)
        {
            _place[i] = (float)Bend((2 * i + 1.0) / size - 1);
            _width[i] = (float)(Bend((2 * i + 2.0) / size - 1) - Bend(2.0 * i / size - 1));
        }

        _over = new int[PlanetSurface.Faces * 4 * size];
        const float beyond = 1.00001f;      // just over the edge
        for (int face = 0; face < PlanetSurface.Faces; face++)
            for (int i = 0; i < size; i++)
            {
                float p = _place[i];
                Span<(float A, float B)> sides = [(-beyond, p), (beyond, p), (p, -beyond), (p, beyond)];
                for (int side = 0; side < 4; side++)
                {
                    var (x, y, z) = PlanetSurface.OnCube(face, sides[side].A, sides[side].B);
                    _over[(face * 4 + side) * size + i] = At(x, y, z);
                }
            }
    }

    /// Makes cells near the corners of a face about as big as those in its middle. Close to tan(πu/4), but only adds and
    /// multiplies, which come out the same on every processor.
    private static double Bend(double u) => u * (.7854 + .2146 * u * u);

    public int Index(int face, int column, int row) => (((face << _bits) | row) << _bits) | column;
    public (int Face, int Column, int Row) Split(int cell) => (cell >> (2 * _bits), cell & (Size - 1), (cell >> _bits) & (Size - 1));

    /// Where a cell's column and row are on its face, from -1 to 1.
    public float Place(int columnOrRow) => _place[columnOrRow];

    /// The cell a direction from the planet's centre goes through.
    public int At(float x, float y, float z)
    {
        var (face, a, b) = PlanetSurface.Locate(x, y, z);
        return Index(face, Along(a), Along(b));
    }

    private int Along(double v) => Math.Clamp((int)Exactly(v), 0, Size - 1);

    /// How many cells along a face a place on it is, with a fraction.
    private double Exactly(double v)
    {
        // Undoes Bend, by closing in on it.
        double u = v;
        for (int i = 0; i < 6; i++) u -= (Bend(u) - v) / (.7854 + .6438 * u * u);
        return (u + 1) / 2 * Size;
    }

    /// The cell a direction goes through, and how far from its middle, in cells: along the row and down, from -½ to ½.
    internal (int Cell, float Right, float Down) Find(double x, double y, double z)
    {
        double ax = Math.Abs(x), ay = Math.Abs(y), az = Math.Abs(z);
        var (face, a, b) = ax >= ay && ax >= az ? x > 0 ? (0, -z / ax, -y / ax) : (1, z / ax, -y / ax)
            : ay >= az ? y > 0 ? (2, x / ay, z / ay) : (3, x / ay, -z / ay)
            : z > 0 ? (4, x / az, -y / az) : (5, -x / az, -y / az);
        double column = Exactly(a), row = Exactly(b);
        int c = Math.Clamp((int)column, 0, Size - 1), r = Math.Clamp((int)row, 0, Size - 1);
        return (Index(face, c, r), (float)Math.Clamp(column - c - .5, -.5, .5), (float)Math.Clamp(row - r - .5, -.5, .5));
    }

    /// The direction from the planet's centre to the middle of a cell, one unit long.
    public (float X, float Y, float Z) Direction(int cell)
    {
        var (face, column, row) = Split(cell);
        var (x, y, z) = PlanetSurface.OnCube(face, _place[column], _place[row]);
        float length = MathF.Sqrt(x * x + y * y + z * z);
        return (x / length, y / length, z / length);
    }

    /// How much of a planet with a radius of 1 a cell covers.
    public float Area(int cell)
    {
        var (_, column, row) = Split(cell);
        float a = _place[column], b = _place[row], d = 1f + a * a + b * b;
        return _width[column] * _width[row] / (d * MathF.Sqrt(d));
    }

    /// The next cell in one of the eight ways, or -1: at the corners of the cube only three faces meet, so there one way leads nowhere.
    public int Next(int cell, int way)
    {
        int column = cell & (Size - 1), row = (cell >> _bits) & (Size - 1), last = Size - 1;
        if (column > 0 && column < last && row > 0 && row < last) return cell + _offsets[way];
        column += Across[way];
        row += Down[way];
        bool offColumn = (uint)column > (uint)last, offRow = (uint)row > (uint)last;
        if (!offColumn && !offRow) return cell + _offsets[way];
        if (offColumn && offRow) return -1;
        int face = cell >> (2 * _bits);
        return offColumn ? _over[(face * 4 + (column < 0 ? 0 : 1)) * Size + row] : _over[(face * 4 + (row < 0 ? 2 : 3)) * Size + column];
    }
}
