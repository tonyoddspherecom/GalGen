using UniverseGen.Generation;

namespace UniverseGen.Models;

/// <summary>
/// The land of a whole planet with its water worked out: where every drop that falls runs to, the valleys that has worn,
/// and the lakes and ice sheets lying on it. The same planet as its <see cref="PlanetSurface"/>, but made slowly.
///
/// Everything is by cell of <see cref="Grid"/>.
/// </summary>
public sealed class PlanetLand(CubeGrid grid, SeaType sea, RockType rock, float radiusKm, short[] heights, ushort[] cover, byte[] flow, byte[] downstream, GroundType[] ground)
{
    /// Sea, where water stops.
    public const byte Nowhere = 255;

    public CubeGrid Grid { get; } = grid;
    public SeaType Sea { get; } = sea;
    public RockType Rock { get; } = rock;
    public float RadiusKm { get; } = radiusKm;
    /// Metres above sea level of the solid ground: under the water, and under the ice.
    public short[] Heights { get; } = heights;
    /// Metres of water or ice lying on it; <see cref="Ground"/> says which.
    public ushort[] Cover { get; } = cover;
    /// How much water runs through, as <see cref="FlowToByte"/> gives it.
    public byte[] Flow { get; } = flow;
    /// Which of the grid's eight ways it runs on, or <see cref="Nowhere"/>. Where a lake dries up before it overflows this is the
    /// way it would, but its <see cref="Flow"/> is 0.
    public byte[] Downstream { get; } = downstream;
    /// What's on top.
    public GroundType[] Ground { get; } = ground;

    /// <summary>Cubic metres a second, in steps of about a tenth, from .01 to a hundred times the Amazon.</summary>
    public static byte FlowToByte(float flow) => flow < .01f ? (byte)0 : (byte)Math.Min(1 + (int)(MathF.Log2(flow * 100f) * 7f), 255);
    public static float ByteToFlow(byte flow) => flow == 0 ? 0f : MathF.Pow(2f, (flow - .5f) / 7f) / 100f;
}
