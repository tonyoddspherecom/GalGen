using UniverseGen.Generation;

namespace UniverseGen.Models;

/// <summary>
/// The land of a whole planet with its water worked out: where every drop that falls runs to, the valleys that has worn,
/// and the lakes and ice sheets lying on it. The same planet as its <see cref="PlanetSurface"/>, but made slowly.
///
/// Everything is by cell of <see cref="Grid"/>.
/// </summary>
public sealed class PlanetLand(CubeGrid grid, SeaType sea, RockType rock, float radiusKm, short[] heights, ushort[] cover, byte[] flow, byte[] downstream, GroundType[] ground) : ILand
{
    /// Sea, where water stops; and everywhere on a planet without any.
    public const byte Nowhere = 255;

    public CubeGrid Grid { get; } = grid;
    public SeaType Sea { get; } = sea;
    public RockType Rock { get; } = rock;
    public float RadiusKm { get; } = radiusKm;
    /// Metres above sea level of the solid ground: under any water, ice or lava.
    public short[] Heights { get; } = heights;
    /// Metres of water, ice or lava lying on it, with any crust that's on that; <see cref="Ground"/> says which.
    public ushort[] Cover { get; } = cover;
    /// How much water runs through, as <see cref="FlowToByte"/> gives it.
    public byte[] Flow { get; } = flow;
    /// Which of the grid's eight ways it runs on, or <see cref="Nowhere"/>. Where a lake dries up before it overflows this is the
    /// way it would, but its <see cref="Flow"/> is 0.
    public byte[] Downstream { get; } = downstream;
    /// What's on top.
    public GroundType[] Ground { get; } = ground;

    /// On a dry world, the land as it was before it dried up, which is what squares are made from; or null.
    internal PlanetLand? Past { get; init; }
    /// How much sand has blown there, from 0 to 255, for a dry world's past; or null.
    internal byte[]? Sand { get; init; }

    /// Lava has no rivers worked out: anything below its level is sea.
    internal bool InSea(int cell) => Sea == SeaType.Lava ? Heights[cell] < 0 : Sea != SeaType.None && Downstream[cell] == Nowhere;

    double ILand.Metres => RadiusKm * 1000.0 * Math.Sqrt(4 * Math.PI / Grid.Count);
    int ILand.Total => Grid.Size;
    float ILand.Lake(int cell) => Ground[cell] == GroundType.Water && Heights[cell] + Cover[cell] > 0 && Cover[cell] > 0 && !((ILand)this).Sea(cell) ? Heights[cell] + Cover[cell] : float.NaN;
    (int Cell, float Right, float Down) ILand.Find(int face, double column, double row) => Grid.Find(face, column, row);
    int ILand.Next(int cell, int way) => Grid.Next(cell, way);
    (double X, double Y, double Z) ILand.Where(int cell) => Grid.Direction(cell);
    float ILand.Height(int cell) => Heights[cell];
    float ILand.Ice(int cell) => Ground[cell] == GroundType.Ice && Downstream[cell] != Nowhere ? Cover[cell] : 0f;
    bool ILand.Sea(int cell) => InSea(cell);
    float ILand.Flow(int cell) => ByteToFlow(Flow[cell]);
    int ILand.Onward(int cell) => Downstream[cell] == Nowhere ? -1 : Grid.Next(cell, Downstream[cell]);
    GroundType ILand.Ground(int cell) => Ground[cell];
    float ILand.Sand(int cell) => Sand == null ? 0f : Sand[cell] / 255f;

    /// <summary>Cubic metres a second, in steps of about a tenth, from .01 to a hundred times the Amazon.</summary>
    public static byte FlowToByte(float flow) => flow < .01f ? (byte)0 : (byte)Math.Min(1 + (int)(MathF.Log2(flow * 100f) * 7f), 255);
    public static float ByteToFlow(byte flow) => flow == 0 ? 0f : MathF.Pow(2f, (flow - .5f) / 7f) / 100f;
}
