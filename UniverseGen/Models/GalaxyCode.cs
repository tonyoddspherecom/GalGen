namespace UniverseGen.Models;

/// <summary>
/// Encodes a complete GalaxyParams as a compact, pasteable string of 52 characters or 94, the shorter that
/// gives back exactly the same galaxy. Its bytes are Base64URL-encoded, producing an opaque token with no
/// visible structure.
///
/// Both kinds start with (31 bytes):
///   [0]      Kind: 0 short, 1 exact
///   [1]      GalaxyType  (0-3)
///   [2]      GalaxyAge   (0-2)
///   [3-10]   Seed              uint64 little-endian
///   [11-30]  RadiusLightYears, DiskThickness, StarDensity, BulgeThickness, HaloStrength   float32 each
///
/// A short code holds the shape in whole percents, for a galaxy made with sliders (39 bytes):
///   [31]     Arms
///   [32-37]  ArmTightness, ArmWidth, BulgeFactor, Dissipation, BarStrength, BarLength   × 100, a byte each
///   [38]     FeatureDensity
/// with BulgeStrength, CoreDensity and ArmDensity at their defaults. An exact one holds any shape (70 bytes):
///   [31]     Arms
///   [32-67]  ArmTightness, ArmWidth, BulgeFactor, Dissipation, BarStrength, BarLength, BulgeStrength,
///            CoreDensity, ArmDensity   float32 each
///   [68-69]  FeatureDensity    uint16 little-endian
/// </summary>
public static class GalaxyCode
{
    private const int ShapeAt = 32, ShortLength = 39, ExactLength = 70;

    public static string Encode(GalaxyParams p)
    {
        bool isShort = FitsShort(p);
        var d = new byte[isShort ? ShortLength : ExactLength];
        d[0] = (byte)(isShort ? 0 : 1);
        d[1] = (byte)p.Type;
        d[2] = (byte)p.Age;
        BitConverter.TryWriteBytes(d.AsSpan(3), p.Seed);
        float[] scale = [p.RadiusLightYears, p.DiskThickness, p.StarDensity, p.BulgeThickness, p.HaloStrength];
        for (int i = 0; i < scale.Length; i++) BitConverter.TryWriteBytes(d.AsSpan(11 + i * 4), scale[i]);
        d[31] = (byte)Math.Clamp(p.Arms, 0, 255);
        float[] shape = [p.ArmTightness, p.ArmWidth, p.BulgeFactor, p.Dissipation, p.BarStrength, p.BarLength,
                         p.BulgeStrength, p.CoreDensity, p.ArmDensity];
        if (isShort)
        {
            for (int i = 0; i < 6; i++) d[ShapeAt + i] = Percent(shape[i]);
            d[38] = (byte)p.FeatureDensity;
        }
        else
        {
            for (int i = 0; i < shape.Length; i++) BitConverter.TryWriteBytes(d.AsSpan(ShapeAt + i * 4), shape[i]);
            BitConverter.TryWriteBytes(d.AsSpan(68), (ushort)Math.Clamp(p.FeatureDensity, 0, ushort.MaxValue));
        }
        return Convert.ToBase64String(d).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    /// To the nearest percent: truncating would lose one wherever the float falls just short (0.53 × 100 is 52.999…).
    private static byte Percent(float value) => (byte)Math.Clamp((int)MathF.Round(value * 100f), 0, 255);

    /// Whether a short code would give back exactly this galaxy.
    private static bool FitsShort(GalaxyParams p)
    {
        var defaults = new GalaxyParams();
        static bool Fits(float value) => Percent(value) / 100f == value;
        return p.FeatureDensity is >= 0 and <= 255
            && Fits(p.ArmTightness) && Fits(p.ArmWidth) && Fits(p.BulgeFactor)
            && Fits(p.Dissipation) && Fits(p.BarStrength) && Fits(p.BarLength)
            && p.BulgeStrength == defaults.BulgeStrength && p.CoreDensity == defaults.CoreDensity && p.ArmDensity == defaults.ArmDensity;
    }

    public static GalaxyParams Decode(string code)
    {
        if (string.IsNullOrWhiteSpace(code))
            throw new FormatException("Galaxy code is empty.");

        string b64 = code.Trim().Replace('-', '+').Replace('_', '/');
        b64 += new string('=', (4 - b64.Length % 4) % 4);

        byte[] d;
        try   { d = Convert.FromBase64String(b64); }
        catch { throw new FormatException("Not a valid galaxy code."); }

        bool isShort = d.Length == ShortLength && d[0] == 0;
        if (!isShort && !(d.Length == ExactLength && d[0] == 1))
            throw new FormatException("Not a whole galaxy code: part of it is missing or damaged.");

        float Float(int at) => BitConverter.ToSingle(d, at);
        float Shape(int i) => isShort ? d[ShapeAt + i] / 100f : Float(ShapeAt + i * 4);
        var p = new GalaxyParams
        {
            Type             = (GalaxyType)d[1],
            Age              = (GalaxyAge)d[2],
            Seed             = BitConverter.ToUInt64(d, 3),
            RadiusLightYears = Float(11),
            DiskThickness    = Float(15),
            StarDensity      = Float(19),
            BulgeThickness   = Float(23),
            HaloStrength     = Float(27),
            Arms             = d[31],
            ArmTightness     = Shape(0),
            ArmWidth         = Shape(1),
            BulgeFactor      = Shape(2),
            Dissipation      = Shape(3),
            BarStrength      = Shape(4),
            BarLength        = Shape(5),
            FeatureDensity   = isShort ? d[38] : BitConverter.ToUInt16(d, 68),
        };
        if (!isShort)
        {
            p.BulgeStrength = Shape(6);
            p.CoreDensity   = Shape(7);
            p.ArmDensity    = Shape(8);
        }
        try { p.Validate(); }
        catch (ArgumentException e) { throw new FormatException($"Galaxy code has a bad setting: {e.Message}"); }
        return p;
    }
}
