namespace UniverseGen.Models;

/// <summary>
/// All of <see cref="PlanetParams"/> as 48 characters that are safe in an address: the planet itself, as far as anyone needs to keep it.
///
/// It's these 36 bytes, in Base64URL:
///   [0]      0, for this kind of code
///   [1]      BodyType
///   [2]      AtmosphereType
///   [3]      RockType
///   [4-11]   Seed   uint64 little-endian
///   [12-35]  RadiusKm, Gravity, TemperatureK, Sea, Mountains, Craters   float32 each
/// </summary>
public static class PlanetCode
{
    private const int Bytes = 36;
    public const int Length = 48;

    public static string Encode(PlanetParams p)
    {
        p.Validate();
        var d = new byte[Bytes];
        (d[1], d[2], d[3]) = ((byte)p.Type, (byte)p.Atmosphere, (byte)p.Rock);
        BitConverter.TryWriteBytes(d.AsSpan(4), p.Seed);
        float[] numbers = [p.RadiusKm, p.Gravity, p.TemperatureK, p.Sea, p.Mountains, p.Craters];
        // There are two noughts, and the same planet must always have the same code.
        for (int i = 0; i < numbers.Length; i++) BitConverter.TryWriteBytes(d.AsSpan(12 + i * 4), numbers[i] + 0f);
        return Convert.ToBase64String(d).Replace('+', '-').Replace('/', '_');
    }

    /// Throws <see cref="FormatException"/> if it isn't one.
    public static PlanetParams Decode(string code)
    {
        var d = new byte[Bytes];
        if (code.Length != Length || !Convert.TryFromBase64String(code.Replace('-', '+').Replace('_', '/'), d, out int read) || read != Bytes || d[0] != 0)
            throw new FormatException("That isn't a whole planet code: part of it is missing or damaged.");
        float Number(int i) => BitConverter.ToSingle(d, 12 + i * 4) + 0f;
        var p = new PlanetParams
        {
            Type = (BodyType)d[1], Atmosphere = (AtmosphereType)d[2], Rock = (RockType)d[3], Seed = BitConverter.ToUInt64(d, 4),
            RadiusKm = Number(0), Gravity = Number(1), TemperatureK = Number(2), Sea = Number(3), Mountains = Number(4), Craters = Number(5),
        };
        try { p.Validate(); }
        catch (ArgumentException e) { throw new FormatException($"That planet code has a bad setting: {e.Message}."); }
        return p;
    }
}
