using UniverseGen.Models;

namespace UniverseGen.Generation;

/// Squares of land side by side, as one piece of land for smaller squares to be made from. Cells are numbered by square, then as in the square.
internal sealed class LandMosaic : ILand
{
    /// How many cells of bigger land around a square can make a difference to it.
    public const int Margin = 24;

    private readonly LandPatch[] _patches;
    private readonly int _size, _bits, _mask;

    /// Takes just those of the patches that a square needs, so that it comes out the same whatever others there are.
    public LandMosaic(LandSquare square, IReadOnlyCollection<LandPatch> patches)
    {
        LandSquare like = patches.FirstOrDefault()?.Square ?? throw new ArgumentException("There must be land to start from.", nameof(patches));
        (_size, _bits, _mask) = (like.Size, 2 * int.Log2(like.Size), like.Size * like.Size - 1);
        Total = like.Across * like.Size;
        Metres = patches.First().Metres;
        _patches = [.. square.Needs(like.Across, like.Size).Select(need => patches.FirstOrDefault(p => p.Square == need)
            ?? throw new ArgumentException($"This square is also made from {need}: see LandSquare.Needs.", nameof(patches)))];
    }

    public double Metres { get; }
    public int Total { get; }

    private LandPatch Patch(int cell) => _patches[cell >> _bits];

    private int Cell(int face, int column, int row)
    {
        int c = column / _size, r = row / _size;
        for (int i = 0; i < _patches.Length; i++)
            if (_patches[i].Square is var s && s.Column == c && s.Row == r && s.Face == face) return i << _bits | (row - r * _size) * _size + column - c * _size;
        return -1;
    }

    public (int Cell, float Right, float Down) Find(int face, double column, double row)
    {
        int c = Math.Clamp((int)column, 0, Total - 1), r = Math.Clamp((int)row, 0, Total - 1), cell = Cell(face, c, r);
        if (cell < 0) throw new InvalidOperationException("Looked outside the bigger land.");
        return (cell, (float)Math.Clamp(column - c - .5, -.5, .5), (float)Math.Clamp(row - r - .5, -.5, .5));
    }

    public int Next(int cell, int way)
    {
        int at = cell & _mask, column = at % _size + CubeGrid.Across[way], row = at / _size + CubeGrid.Down[way];
        if ((uint)column < (uint)_size && (uint)row < (uint)_size) return cell - at + row * _size + column;
        LandSquare square = Patch(cell).Square;
        var (face, c, r) = CubeGrid.Wrap(square.Face, square.Column * _size + column, square.Row * _size + row, Total);
        return face < 0 ? -1 : Cell(face, c, r);
    }

    public int Onward(int cell)
    {
        int way = Downstream(cell);
        if (way == PlanetLand.Nowhere) return -1;
        int next = Next(cell, way);
        if (next < 0 || next >> _bits == cell >> _bits) return next;
        // From one square to another, a river can come in a point to one side of where it went out.
        float flow = Flow(cell), most = next < 0 ? 0f : Flow(next);
        foreach (int side in new[] { way + 1 & 7, way + 7 & 7 })
            if (Next(cell, side) is var n && n >= 0 && n >> _bits != cell >> _bits && Flow(n) > most && Flow(n) > flow * .4f) (next, most) = (n, Flow(n));
        return next;
    }

    public (double X, double Y, double Z) Where(int cell) => Patch(cell).Direction(cell & _mask);
    public float Height(int cell) => Patch(cell).Uncut[cell & _mask];
    public float Ice(int cell) => Patch(cell) is var p && p.Ground[cell & _mask] == GroundType.Ice && !p.Sea[cell & _mask] ? Math.Max(p.Heights[cell & _mask] + p.Cover[cell & _mask] - p.Uncut[cell & _mask], .01f) : 0f;
    /// Rivers are water too, but they lie in beds cut below the land.
    public float Lake(int cell)
    {
        LandPatch patch = Patch(cell);
        int at = cell & _mask;
        if (patch.Ground[at] != GroundType.Water || patch.Sea[at]) return float.NaN;
        float top = patch.Heights[at] + patch.Cover[at];
        return top > patch.Uncut[at] + .35f ? top : float.NaN;
    }

    public bool Sea(int cell) => Patch(cell).Sea[cell & _mask];
    public float Flow(int cell) => PlanetLand.ByteToFlow(Patch(cell).Flow[cell & _mask]);
    public int Downstream(int cell) => Patch(cell).Downstream[cell & _mask];
    public GroundType Ground(int cell) => Patch(cell).Ground[cell & _mask];
    public float Sand(int cell) => Patch(cell).Sand is { } sand ? sand[cell & _mask] / 255f : 0f;
}
