namespace UniverseGen.Models;

/// <summary>How close a piece of land is looked at. Each is made from the one before. Sent as a byte, so values never change meaning.</summary>
public enum LandStep : byte
{
    /// All of a planet, with points a few kilometres apart.
    Planet,
    /// About 1,000 km across, with points about 500 m apart.
    Land,
    /// About 50 km across, with points about 25 m apart.
    Ground,
    /// About 8 km across, with points about a metre apart.
    Site,
}
