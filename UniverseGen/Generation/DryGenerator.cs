using System.Runtime.Intrinsics;
using UniverseGen.Models;

namespace UniverseGen.Generation;

/// <summary>
/// Makes the land of dry worlds that have air: what <see cref="LandGenerator"/> and <see cref="PatchGenerator"/> do where there are seas.
///
/// About half of them had seas once, and their rivers have left valleys, deltas and the flat beds of lakes. Those are made by the same work as rivers that still
/// run, on the planet as it was then. Then the water is taken away, craters land on it, which the wind wears down, and sand blows into dunes.
/// Every step is made from the land as it was before all that (<see cref="LandPatch.Past"/>), so old rivers go on from one square to the next as real ones do.
/// </summary>
public sealed class DryGenerator
{
    /// <summary>Whether a planet is one of these: rock and sand, with air, but no seas.</summary>
    public static bool Suits(StarSystemBody planet) => Dry(planet) != null;

    private static WorldGenerator.World? Dry(StarSystemBody planet) =>
        planet.Atmosphere != AtmosphereType.None && planet.Type is BodyType.Terrestrial or BodyType.Desert && new WorldGenerator.World(planet) is { Sea: SeaType.None } world ? world : null;

    /// Hotter than this, in kelvin, and there never was any water.
    private const float TooHot = 480f;

    /// <summary>Whether rivers ever ran on one of them.</summary>
    public static bool HadRivers(StarSystemBody planet) => planet.TemperatureK <= TooHot && Dry(planet) is { } world && HadRivers(planet, world);

    private static bool HadRivers(StarSystemBody planet, WorldGenerator.World world)
    {
        if (planet.TemperatureK > TooHot) return false;
        uint chance = (uint)world.Seed * 2654435761u;
        chance = (chance ^ chance >> 15) * 0x2c1b3c6du;
        return (chance >> 24) < 160;
    }

    /// Points closer than this, in metres, are at the last step: nothing is made from them, so their past isn't kept.
    private const double Last = 5;

    /// <summary>Makes a whole planet.</summary>
    /// <param name="size">Cells along each side of the cube's six faces: a power of two, at least 64.</param>
    /// <param name="passes">How many times its rivers wore the land down at each size, if it had any.</param>
    /// <param name="progress">Told how much is done, from 0 to 1.</param>
    public PlanetLand Generate(StarSystemBody planet, int size, int passes = 5, int threads = 1, IProgress<float>? progress = null, CancellationToken cancellationToken = default)
    {
        if (size < 64 || !int.IsPow2(size)) throw new ArgumentOutOfRangeException(nameof(size), "Must be a power of two, and at least 64.");
        var (world, was) = Worlds(planet, passes, threads);
        PlanetLand past = was != null ? LandGenerator.Make(was, size, passes, threads, Part(progress, .85f), cancellationToken)
            : AirlessGenerator.Make(world, new Craters(world, 0f), size, threads, Part(progress, .7f), cancellationToken);
        CubeGrid grid = past.Grid;
        int count = grid.Count;
        float metres = (float)((ILand)past).Metres, up = was == null ? 0f : was.Level - world.Level;
        var land = new float[count];
        var limit = new ParallelOptions { MaxDegreeOfParallelism = threads, CancellationToken = cancellationToken };
        for (int cell = 0; cell < count; cell++)
        {
            float lake = ((ILand)past).Lake(cell);
            land[cell] = past.Heights[cell] + up + (float.IsNaN(lake) ? 0f : Mud(lake - past.Heights[cell]));
        }
        var craters = new Craters(world, was == null ? 1f : 1f - WorldGenerator.World.OldCraters);
        int across = size / Craters.Side;
        Parallel.For(0, PlanetSurface.Faces * across * across, limit, () => new Craters.Tile(), (number, _, tile) =>
        {
            int face = number / (across * across), left = number % across * Craters.Side, top = number / across % across * Craters.Side;
            tile.Place((column, row) => CubeGrid.Direction(face, (left + column + .5) / size, (top + row + .5) / size), world.RadiusKm * 1000.0);
            craters.Dig(tile, metres, false);
            for (int i = 0; i < Craters.Points; i++) land[grid.Index(face, left + i % Craters.Side, top + i / Craters.Side)] += tile.Height[i];
            return tile;
        }, _ => { });

        byte[] mountains = new byte[count], edges = new byte[count], sand = new byte[count];
        var bare = new float[count];
        Parallel.For(0, PlanetSurface.Faces * size, limit, row => world.RowUnderCraters(grid, row, bare, mountains, edges));
        var ground = new GroundType[count];
        var kinds = (GroundType[])past.Ground.Clone();
        Parallel.For(0, PlanetSurface.Faces * size, limit, row =>
        {
            world.RowGround(grid, row, land, mountains, edges, null, null, ground);
            float[] x = new float[size], y = new float[size], z = new float[size];
            for (int i = 0; i < size; i++) (x[i], y[i], z[i]) = grid.Direction(row * size + i);
            Span<GroundType> loose = stackalloc GroundType[8];
            Span<float> blown = stackalloc float[8];
            for (int i = 0; i < size; i += 8)
            {
                int at = row * size + i;
                world.Loose(Vector256.Create(x, i), Vector256.Create(y, i), Vector256.Create(z, i), size / MathF.PI, land.AsSpan(at, 8), loose, blown);
                for (int k = 0; k < 8; k++)
                {
                    int cell = at + k;
                    ground[cell] = Now(ground[cell]);
                    if (past.Cover[cell] == 0 && !past.InSea(cell)) kinds[cell] = ground[cell];
                    else if (!float.IsNaN(((ILand)past).Lake(cell)) && ground[cell] is not (GroundType.Snow or GroundType.Ice)) ground[cell] = GroundType.Dust;
                    if (ground[cell] == GroundType.Rock) blown[k] *= .3f;
                    sand[cell] = (byte)(255f * blown[k] * Even(Slope(past, cell, metres), .008f, .035f));
                }
            }
        });
        var heights = new short[count];
        for (int i = 0; i < count; i++) heights[i] = (short)Math.Clamp(MathF.Round(land[i]), short.MinValue, short.MaxValue);
        past = new PlanetLand(grid, past.Sea, past.Rock, past.RadiusKm, past.Heights, past.Cover, past.Flow, past.Downstream, kinds) { Sand = sand };
        progress?.Report(1f);
        return new PlanetLand(grid, SeaType.None, world.Rock, world.RadiusKm, heights, new ushort[count], new byte[count], AirlessGenerator.Nowhere(count), ground) { Past = past };
    }

    /// <summary>Makes a square from a whole planet.</summary>
    public LandPatch Generate(StarSystemBody planet, PlanetLand from, LandSquare square, int passes = 4, int threads = 1, IProgress<float>? progress = null, CancellationToken cancellationToken = default) =>
        Make(planet, from.Past ?? throw NoPast(nameof(from)), from.RadiusKm, square, passes, threads, progress, cancellationToken);

    /// <summary>Makes a square from bigger ones: at least those that <see cref="LandSquare.Needs"/> gives. They can't have points closer than five metres apart: that's the last step.</summary>
    public LandPatch Generate(StarSystemBody planet, IReadOnlyCollection<LandPatch> from, LandSquare square, int passes = 4, int threads = 1, IProgress<float>? progress = null, CancellationToken cancellationToken = default)
    {
        if (from.Count == 0) throw new ArgumentException("There must be land to start from.", nameof(from));
        LandPatch like = from.First();
        PatchGenerator.Check(square, like.Metres, like.RadiusKm);
        return Make(planet, new LandMosaic(square, [.. from.Select(p => p.Past ?? throw NoPast(nameof(from)))]), like.RadiusKm, square, passes, threads, progress, cancellationToken);
    }

    private static ArgumentException NoPast(string name) => new("Must be a dry world's land, and not from the last step.", name);

    /// The planet as it is, and as it was if it had rivers.
    private static (WorldGenerator.World Now, WorldGenerator.World? Was) Worlds(StarSystemBody planet, int passes, int threads)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(passes, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(threads, 1);
        WorldGenerator.World world = Dry(planet) ?? throw new ArgumentException("Only for dry worlds with air.", nameof(planet));
        return (world, HadRivers(planet, world) ? new WorldGenerator.World(planet, past: true) : null);
    }

    private static LandPatch Make(StarSystemBody planet, ILand from, float radiusKm, LandSquare square, int passes, int threads, IProgress<float>? progress, CancellationToken cancellationToken)
    {
        var (world, was) = Worlds(planet, passes, threads);
        LandPatch past = was != null ? PatchGenerator.Make(was, from, radiusKm, square, passes, threads, Part(progress, .9f), cancellationToken)
            : AirlessGenerator.Make(world, new Craters(world, 0f), from, radiusKm, square, threads, Part(progress, .6f), cancellationToken, .011f);
        PatchFrame frame = past.Frame;
        var limit = new ParallelOptions { MaxDegreeOfParallelism = threads, CancellationToken = cancellationToken };
        // Its craters only count for where the bigger land's points are, and there are none.
        var under = new AirlessGenerator.Under(from, frame, new Craters(world, 0f), limit);
        var craters = new Craters(world, was == null ? 1f : 1f - WorldGenerator.World.OldCraters);
        var dunes = new Dunes(world);
        int size = square.Size, count = size * size, across = size / Craters.Side;
        bool keep = frame.Metres >= Last, first = from.Metres > 1000;
        float metres = (float)frame.Metres, up = was == null ? 0f : was.Level - world.Level;
        var sand = keep ? new byte[count] : null;
        var deep = new bool[count];         // under a dune, where it's steep because sand is slipping
        float[] heights = keep ? new float[count] : past.Heights;
        GroundType[] ground = keep ? new GroundType[count] : past.Ground;
        Parallel.For(0, across * across, limit, () => (Tile: new Craters.Tile(), Sand: new float[Craters.Points], Thick: new float[Craters.Points], High: new float[Craters.Points]), (number, _, room) =>
        {
            var (tile, blown, thick, high) = room;
            int left = number % across * Craters.Side, top = number / across * Craters.Side;
            tile.Place((column, row) => frame.Direction(left + column, top + row), frame.Radius);
            craters.Dig(tile, frame.Metres, false);
            for (int i = 0; i < Craters.Points; i++)
            {
                int column = left + i % Craters.Side, row = top + i / Craters.Side, cell = row * size + column;
                blown[i] = Math.Clamp(under.Sand(column, row), 0f, 1f);
                // Between Lands' points there's room for hills that sand doesn't stay on.
                if (first) blown[i] *= Even(Slope(past.Uncut, size, column, row, metres), .05f, .16f);
                if (sand != null) sand[cell] = (byte)MathF.Round(255f * blown[i]);
            }
            dunes.Blow(tile, frame.Metres, blown, thick);
            // Rivers and rain would have worn these away as fast as they were made.
            if (was == null) dunes.Carve(tile, frame.Metres, blown, high);
            Span<GroundType> loose = stackalloc GroundType[8];
            Span<float> its = stackalloc float[8], unused = stackalloc float[8];
            float often = (float)(1 / frame.Radius);
            for (int i = 0; i < Craters.Points; i += 8)
            {
                int start = (top + i / Craters.Side) * size + left + i % Craters.Side;
                bool sea = false;
                for (int k = 0; k < 8; k++)
                {
                    int cell = start + k;
                    float height = past.Heights[cell], cover = past.Cover[cell];
                    sea |= past.Sea[cell] || cover > 0f && past.Ground[cell] == GroundType.Ice;
                    its[k] = height + up + tile.Height[i + k] + thick[i + k] + high[i + k] + (cover > 0f && !past.Sea[cell] && past.Ground[cell] == GroundType.Water ? Mud(cover) : 0f);
                }
                if (sea)
                    world.Loose(Vector256.Create(tile.Dx, i) * often + Vector256.Create((float)(tile.X / frame.Radius)), Vector256.Create(tile.Dy, i) * often + Vector256.Create((float)(tile.Y / frame.Radius)),
                        Vector256.Create(tile.Dz, i) * often + Vector256.Create((float)(tile.Z / frame.Radius)), Math.Min((float)(frame.Radius / frame.Metres / 2), 3000f), its, loose, unused);
                for (int k = 0; k < 8; k++)
                {
                    int cell = start + k;
                    GroundType kind = past.Ground[cell];
                    float cover = past.Cover[cell];
                    if (past.Sea[cell] || cover > 0f && kind == GroundType.Ice) kind = loose[k];
                    // Lakes leave mud and salt, and rivers sand.
                    else if (cover > 0f) kind = past.Heights[cell] + cover > past.Uncut[cell] + .35f ? GroundType.Dust : GroundType.Sand;
                    if (high[i + k] > 2.5f) kind = GroundType.Rock;
                    if (thick[i + k] > .25f) (kind, deep[cell]) = (GroundType.Sand, true);
                    // The past is what's changed at the last step, as nobody needs it any more.
                    (heights[cell], ground[cell]) = (its[k], Now(kind));
                }
            }
            return room;
        }, _ => { });
        float steepest = .62f * metres;
        Parallel.For(0, size, limit, row =>
        {
            for (int column = 0; column < size; column++)
                if (!deep[row * size + column] && Slope(heights, size, column, row, 1f) > steepest) ground[row * size + column] = GroundType.Rock;
        });
        var before = keep ? new LandPatch(frame, past.Heights, past.Cover, past.Flow, past.Downstream, past.Ground, past.Sea, past.Uncut) { Sand = sand } : null;
        float[] none = keep ? new float[count] : past.Cover;
        Array.Clear(none);
        progress?.Report(1f);
        return new LandPatch(frame, heights, none, new byte[count], AirlessGenerator.Nowhere(count), ground, new bool[count], heights) { Past = before };
    }

    /// How much of a lake has filled up, for how deep it was: a deep one's floor ends up nearly level.
    private static float Mud(float depth) => depth * depth / (depth + 15f);

    /// Nothing grows, and no earth is damp.
    private static GroundType Now(GroundType kind) => kind is GroundType.Soil or GroundType.Grass or GroundType.Forest or GroundType.Water ? GroundType.Dust : kind;

    /// From 1 on ground level enough for sand to stay on to 0 where it's too steep.
    private static float Even(float slope, float level, float steep) => Math.Clamp((steep - slope) / (steep - level), 0f, 1f);

    private static float Slope(PlanetLand land, int cell, float metres)
    {
        float Of(int way) => land.Heights[land.Grid.Next(cell, way)];
        float a = Of(0) - Of(4), b = Of(2) - Of(6);
        return MathF.Sqrt(a * a + b * b) / (2f * metres);
    }

    private static float Slope(float[] heights, int size, int column, int row, float metres)
    {
        int cell = row * size + column, l = column > 0 ? cell - 1 : cell, r = column < size - 1 ? cell + 1 : cell, u = row > 0 ? cell - size : cell, d = row < size - 1 ? cell + size : cell;
        float a = (heights[r] - heights[l]) / (r - l), b = (heights[d] - heights[u]) * size / (d - u);
        return MathF.Sqrt(a * a + b * b) / metres;
    }

    /// The first part of the work. The rest is quick.
    private static IProgress<float>? Part(IProgress<float>? progress, float share) => progress == null ? null : new Partly(progress, share);

    private sealed class Partly(IProgress<float> whole, float share) : IProgress<float> { public void Report(float value) => whole.Report(value * share); }
}
