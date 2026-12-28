using UniverseGen.Models;

namespace UniverseGen.Generation;

/// <summary>
/// Finds a planet's great rivers quickly, for drawing on its <see cref="PlanetSurface"/>. It runs only the first sizes of
/// <see cref="LandGenerator"/>, which settle where the great rivers go, so they're nearly the ones that the detailed land has.
/// </summary>
public static class RiverMap
{
    public const int Size = 128;
    public const int Passes = 5;
    /// Rivers smaller than this are left out, in cubic metres a second: the Thames is about 65, and the Rhine 2,900.
    public const float Least = 100f;

    /// <returns>Null for a planet without rivers.</returns>
    public static PlanetRiver[]? Generate(StarSystemBody planet) =>
        new LandGenerator().Generate(planet, Size, Passes) is { } land ? Trace(land, Least) : null;

    internal static PlanetRiver[] Trace(PlanetLand land, float least)
    {
        CubeGrid grid = land.Grid;
        int count = grid.Count;
        const int none = -1;
        var flow = new float[count];        // 0 where there's no river to draw
        var onward = new int[count];
        var from = new int[count];          // the biggest river that runs into each
        Array.Fill(from, none);
        for (int cell = 0; cell < count; cell++)
        {
            bool sea = land.Downstream[cell] == PlanetLand.Nowhere;
            onward[cell] = sea ? none : grid.Next(cell, land.Downstream[cell]);
            float runs = PlanetLand.ByteToFlow(land.Flow[cell]);
            if (!sea && land.Ground[cell] != GroundType.Ice && runs >= least) flow[cell] = runs;
        }
        for (int cell = 0; cell < count; cell++)
            if (flow[cell] > 0f && onward[cell] is var to && (from[to] == none || flow[cell] > flow[from[to]])) from[to] = cell;

        // Evened out and moved about a little, or they'd run in only eight directions.
        float cellSize = MathF.Sqrt(4f * MathF.PI / count);
        RiverPoint Place(int cell, float runs)
        {
            var (x, y, z) = grid.Direction(cell);
            if (onward[cell] != none && from[cell] != none)
            {
                var (ax, ay, az) = grid.Direction(from[cell]);
                var (bx, by, bz) = grid.Direction(onward[cell]);
                (x, y, z) = (x * .5f + (ax + bx) * .25f, y * .5f + (ay + by) * .25f, z * .5f + (az + bz) * .25f);
            }
            uint chance = (uint)cell * 2654435761u;
            chance = (chance ^ chance >> 15) * 0x2c1b3c6du;
            float Off(int shift) => ((chance >> shift & 255) / 255f - .5f) * .6f * cellSize;
            (x, y, z) = (x + Off(0), y + Off(8), z + Off(16));
            float length = MathF.Sqrt(x * x + y * y + z * z);
            return new RiverPoint(x / length, y / length, z / length, runs);
        }

        var rivers = new List<PlanetRiver>();
        var points = new List<RiverPoint>();
        for (int mouth = 0; mouth < count; mouth++)
        {
            // Each river is followed up from its end: the sea, or a bigger river that it isn't the main branch of.
            if (flow[mouth] <= 0f) continue;
            int to = onward[mouth];
            if (flow[to] > 0f && from[to] == mouth) continue;
            points.Clear();
            points.Add(Place(to, flow[mouth]));
            for (int cell = mouth; cell != none; cell = from[cell]) points.Add(Place(cell, flow[cell]));
            if (points.Count < 3) continue;     // only a stub
            points.Reverse();
            rivers.Add(new PlanetRiver([.. points]));
        }
        return [.. rivers];
    }
}
