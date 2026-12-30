namespace UniverseGen.Models;

/// <summary>What the ground is at a place on a planet. Sent as a byte, so values never change meaning.</summary>
public enum GroundType : byte
{
    Rock,       // bare: mountains, lava plains, crater floors
    Dust,       // loose fine regolith, or ash
    Sand,       // dunes and dry plains
    Soil,       // earth with nothing growing on it
    Grass,      // only where there's air to breathe and a sea of water, as is Forest
    Forest,
    Snow,
    Ice,        // on land, a sheet of it; below sea level, a frozen sea
    Water,      // sea: the height there is the sea bed's
    Lava,       // molten: below sea level it's a sea, as water is

    // The cloud tops of giants, which have no ground.
    AmmoniaCloud,   // pale: the upper clouds of a cold gas giant
    SulphideCloud,  // brown: what shows between them
    WaterCloud,     // white, on a giant about as warm as the Earth
    MethaneCloud,   // white, on a cold ice giant
    MineralCloud,   // fine rock and iron, on a giant close to its star
    HotGas,         // glowing dull red between those
    Haze,           // thin and pale, on a giant too warm for clouds of water and too cold for clouds of rock
    ClearGas,       // no cloud, and a long way down: blue, as the sky is
    StormCloud,     // a great storm, stained red by sunlight
}

/// <summary>What a planet's seas are of.</summary>
public enum SeaType : byte { None, Water, Lava }

/// <summary>What a planet's rock, dust and sand are mostly made of, which gives them their colour.</summary>
public enum RockType : byte
{
    Silicate,   // greys and tans, like most of the Earth and Moon
    Basalt,     // dark grey
    IronOxide,  // rust red, like Mars
    Carbon,     // nearly black
    Sulphur,    // yellows, like Io
    Tholins,    // red-brown tar on ice, like Pluto
    None,       // a giant, which has none to see
}

/// <summary>
/// The surface of a whole planet or moon: heights and what the ground is, or a giant's cloud tops, on the six faces of a cube put round it.
///
/// Each face is a square of <see cref="Size"/> by <see cref="Size"/> samples, in the order +X, -X, +Y, -Y, +Z, -Z,
/// with +Y the north pole. <see cref="Direction"/> gives the way from the planet's centre to a sample. The outer
/// samples lie on a face's edge, so neighbouring faces have those in common.
///
/// The same planet has the same surface at any size: a bigger one has finer detail.
/// </summary>
public sealed class PlanetSurface
{
    public const int Faces = 6;

    /// Samples along each side of a face.
    public int Size { get; }
    public SeaType Sea { get; }
    public RockType Rock { get; }
    /// How much of the planet its seas cover, frozen or not, from 0 to 1.
    public float SeaCover { get; }
    /// Metres above sea level; or above the middle height of a planet with no sea; or on a giant, above where its upper
    /// clouds give way to what's under them. Face by face, row by row.
    public short[] Heights { get; }
    /// What the ground is, in the same order.
    public GroundType[] Ground { get; }

    public PlanetSurface(int size, SeaType sea, RockType rock, float seaCover, short[] heights, GroundType[] ground)
    {
        if (size < 2) throw new ArgumentOutOfRangeException(nameof(size), "A face needs at least 2 samples a side.");
        if (heights.Length != Faces * (long)size * size || ground.Length != heights.Length)
            throw new ArgumentException($"A surface of size {size} has {Faces * (long)size * size} samples.");
        (Size, Sea, Rock, SeaCover, Heights, Ground) = (size, sea, rock, seaCover, heights, ground);
    }

    /// Which sample is at a face's column and row.
    public int Index(int face, int column, int row) => (face * Size + row) * Size + column;

    /// The direction from the planet's centre to a sample, one unit long.
    public (float X, float Y, float Z) Direction(int face, int column, int row)
    {
        var (x, y, z) = OnCube(face, 2f * column / (Size - 1) - 1f, 2f * row / (Size - 1) - 1f);
        float length = MathF.Sqrt(x * x + y * y + z * z);
        return (x / length, y / length, z / length);
    }

    /// The nearest sample to a direction from the planet's centre, of any length above 0.
    public int IndexAt(float x, float y, float z)
    {
        var (face, a, b) = Locate(x, y, z);
        int Sample(float v) => Math.Clamp((int)MathF.Round((v + 1f) / 2f * (Size - 1)), 0, Size - 1);
        return Index(face, Sample(a), Sample(b));
    }

    /// Faces are laid out as graphics cards lay out cube maps: a runs along a row, and b down the rows, from -1 to 1.
    internal static (float X, float Y, float Z) OnCube(int face, float a, float b) => face switch
    {
        0 => (1f, -b, -a),
        1 => (-1f, -b, a),
        2 => (a, 1f, b),
        3 => (a, -1f, -b),
        4 => (a, -b, 1f),
        _ => (-a, -b, -1f),
    };

    internal static (int Face, float A, float B) Locate(float x, float y, float z)
    {
        float ax = MathF.Abs(x), ay = MathF.Abs(y), az = MathF.Abs(z);
        if (ax >= ay && ax >= az) return x > 0f ? (0, -z / ax, -y / ax) : (1, z / ax, -y / ax);
        if (ay >= az) return y > 0f ? (2, x / ay, z / ay) : (3, x / ay, -z / ay);
        return z > 0f ? (4, x / az, -y / az) : (5, -x / az, -y / az);
    }
}
