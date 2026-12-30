using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using UniverseGen.Models;
using V = System.Runtime.Intrinsics.Vector256<float>;
using I = System.Runtime.Intrinsics.Vector256<int>;

namespace UniverseGen.Generation;

/// <summary>
/// Makes the land of planets and moons of bare rock with no air: what <see cref="LandGenerator"/> and <see cref="PatchGenerator"/> do where water runs.
/// Nothing wears them down but more craters (<see cref="Craters"/>), so nothing depends on what's far away, and it's quick.
///
/// A smaller square takes the craters off the ground of the bigger one, which leaves the plains and mountains under them. Those are drawn smoothly between
/// its points, with smaller hills on them. Then the craters go back on as sharp as the smaller one can show, with smaller ones besides.
/// So whatever the bigger one's ground is, the smaller one keeps to it.
/// </summary>
public sealed class AirlessGenerator
{
    /// <summary>Whether a planet is one of these: rock, with no air. For a moon, ask about <see cref="WorldGenerator.AsPlanet"/> of it.</summary>
    public static bool Suits(StarSystemBody planet) =>
        planet.Atmosphere == AtmosphereType.None && planet.Type is BodyType.Airless or BodyType.Terrestrial or BodyType.Desert;

    /// <summary>Makes a whole planet.</summary>
    /// <param name="size">Cells along each side of the cube's six faces: a power of two, at least 64.</param>
    /// <param name="progress">Told how much is done, from 0 to 1.</param>
    public PlanetLand Generate(StarSystemBody planet, int size, int threads = 1, IProgress<float>? progress = null, CancellationToken cancellationToken = default)
    {
        if (size < 64 || !int.IsPow2(size)) throw new ArgumentOutOfRangeException(nameof(size), "Must be a power of two, and at least 64.");
        Check(planet, threads);
        var world = new WorldGenerator.World(planet);
        return Make(world, new Craters(world), size, threads, progress, cancellationToken);
    }

    internal static PlanetLand Make(WorldGenerator.World world, Craters craters, int size, int threads, IProgress<float>? progress, CancellationToken cancellationToken)
    {
        var grid = new CubeGrid(size);
        double metres = world.RadiusKm * 1000.0 * Math.Sqrt(4 * Math.PI / grid.Count);
        var land = new float[grid.Count];
        byte[] mountains = new byte[grid.Count], edges = new byte[grid.Count], on = new byte[grid.Count];
        var limit = new ParallelOptions { MaxDegreeOfParallelism = threads, CancellationToken = cancellationToken };
        Parallel.For(0, PlanetSurface.Faces * size, limit, row => world.RowUnderCraters(grid, row, land, mountains, edges));
        progress?.Report(.3f);
        int across = size / Craters.Side, done = 0, tiles = PlanetSurface.Faces * across * across;
        Parallel.For(0, tiles, limit, () => new Craters.Tile(), (number, _, tile) =>
        {
            int face = number / (across * across), left = number % across * Craters.Side, top = number / across % across * Craters.Side;
            tile.Place((column, row) => CubeGrid.Direction(face, (left + column + .5) / size, (top + row + .5) / size), world.RadiusKm * 1000.0);
            craters.Dig(tile, metres, true);
            craters.Flows?.Skin(tile, metres);
            for (int i = 0; i < Craters.Points; i++)
            {
                int cell = grid.Index(face, left + i % Craters.Side, top + i / Craters.Side);
                land[cell] += tile.Height[i];
                on[cell] = tile.On[i];
            }
            progress?.Report(.3f + .6f * Interlocked.Increment(ref done) / tiles);
            return tile;
        }, _ => { });
        var ground = new GroundType[grid.Count];
        Parallel.For(0, PlanetSurface.Faces * size, limit, row =>
        {
            world.RowGround(grid, row, land, mountains, edges, null, null, ground);
            for (int cell = row * size; cell < (row + 1) * size; cell++) ground[cell] = Kind(ground[cell], on[cell], world.Icy);
        });
        var heights = new short[grid.Count];
        var cover = new ushort[grid.Count];
        for (int i = 0; i < heights.Length; i++)
        {
            heights[i] = (short)Math.Clamp(MathF.Round(land[i]), short.MinValue, short.MaxValue);
            // The only seas here are of lava.
            if (world.Sea != SeaType.None && heights[i] < 0) (cover[i], ground[i]) = ((ushort)-heights[i], GroundType.Lava);
        }
        progress?.Report(1f);
        return new PlanetLand(grid, world.Sea, world.Rock, world.RadiusKm, heights, cover, new byte[grid.Count], Nowhere(grid.Count), ground);
    }

    /// <summary>Makes a square from a whole planet.</summary>
    public LandPatch Generate(StarSystemBody planet, PlanetLand from, LandSquare square, int threads = 1, IProgress<float>? progress = null, CancellationToken cancellationToken = default) =>
        Make(planet, from, from.RadiusKm, square, threads, progress, cancellationToken);

    /// <summary>Makes a square from bigger ones: at least those that <see cref="LandSquare.Needs"/> gives.</summary>
    public LandPatch Generate(StarSystemBody planet, IReadOnlyCollection<LandPatch> from, LandSquare square, int threads = 1, IProgress<float>? progress = null, CancellationToken cancellationToken = default)
    {
        if (from.Count == 0) throw new ArgumentException("There must be land to start from.", nameof(from));
        LandPatch like = from.First();
        PatchGenerator.Check(square, like.Metres, like.RadiusKm);
        return Make(planet, new LandMosaic(square, from), like.RadiusKm, square, threads, progress, cancellationToken);
    }

    private static void Check(StarSystemBody planet, int threads)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(threads, 1);
        if (!Suits(planet)) throw new ArgumentException("Only for bare rock without air.", nameof(planet));
    }

    /// No water runs anywhere.
    internal static byte[] Nowhere(int count)
    {
        var ways = new byte[count];
        Array.Fill(ways, PlanetLand.Nowhere);
        return ways;
    }

    private static GroundType Kind(GroundType kind, byte on, bool icy) => on switch
    {
        // What's thrown out of ice is clean and white.
        Craters.Pale when icy => GroundType.Snow, Craters.Bare or Craters.Boulder when icy => GroundType.Ice, Craters.Dark => GroundType.Dust,
        // Rubble lies on frost as it does on rock.
        Craters.Molten => GroundType.Lava, Craters.Set when kind == GroundType.Lava => GroundType.Rock, Craters.Pale => GroundType.Dust, Craters.Bare or Craters.Boulder => GroundType.Rock, _ => kind,
    };

    private static LandPatch Make(StarSystemBody planet, ILand from, float radiusKm, LandSquare square, int threads, IProgress<float>? progress, CancellationToken cancellationToken)
    {
        Check(planet, threads);
        var world = new WorldGenerator.World(planet);
        return Make(world, new Craters(world), from, radiusKm, square, threads, progress, cancellationToken);
    }

    /// <param name="roughness">How hilly level ground is.</param>
    internal static LandPatch Make(WorldGenerator.World world, Craters craters, ILand from, float radiusKm, LandSquare square, int threads, IProgress<float>? progress, CancellationToken cancellationToken, float roughness = .004f)
    {
        PatchGenerator.Check(square, from.Metres, radiusKm);
        var frame = new PatchFrame(square, radiusKm);
        var limit = new ParallelOptions { MaxDegreeOfParallelism = threads, CancellationToken = cancellationToken };
        var under = new Under(from, frame, craters, limit);
        progress?.Report(.05f);

        int size = square.Size, across = size / Craters.Side, tiles = across * across, done = 0;
        var heights = new float[size * size];
        var ground = new GroundType[size * size];
        var cover = new float[size * size];
        var sea = new bool[size * size];
        Parallel.For(0, tiles, limit, () => (Tile: new Craters.Tile(), Rough: new float[Craters.Points], Wander: new float[2 * Craters.Points], Open: new float[Craters.Points], Crust: new float[Craters.Points]), (number, _, room) =>
        {
            var (tile, rough, wander, open, crust) = room;
            int left = number % across * Craters.Side, top = number / across * Craters.Side;
            tile.Place((column, row) => frame.Direction(left + column, top + row), frame.Radius);
            craters.Dig(tile, frame.Metres, true);
            for (int i = 0; i < Craters.Points; i++)
            {
                var (height, slope) = under.At(left + i % Craters.Side, top + i / Craters.Side);
                tile.Height[i] += height;
                rough[i] = Math.Min(roughness + .15f * slope, .1f);
            }
            // Hills of every size between the last that the bigger land could show and the first that this can.
            for (int power = (int)Math.Floor(Math.Log2(from.Metres * 2.5)); Math.Pow(2, power) >= frame.Metres * 2.5; power--)
            {
                double length = Math.Pow(2, power);
                AddNoise(tile, length, world.Seed + 200 + power * 7919, rough, (float)(length * Math.Pow(length / (from.Metres * 2.5), .1)), tile.Height, 0);
            }
            // Borders between kinds of ground wander by about as much as the bigger land's points are apart.
            Array.Clear(wander);
            for (int octave = 0; octave < 4 && from.Metres * 3 / (1 << octave) > frame.Metres * 2; octave++)
                for (int side = 0; side < 2; side++)
                    AddNoise(tile, from.Metres * 3 / (1 << octave), world.Seed + 141 + octave + side * 10, null, 1.6f / (1 << octave), wander, side * Craters.Points);
            for (int i = 0; i < Craters.Points; i++)
            {
                int column = left + i % Craters.Side, row = top + i / Craters.Side, cell = row * size + column;
                heights[cell] = tile.Height[i];
                GroundType kind = ground[cell] = Kind(under.Kind(column, row, wander[i], wander[Craters.Points + i]), tile.On[i], world.Icy);
                if (craters.Flows == null) continue;
                sea[cell] = heights[cell] < 0f;
                cover[cell] = sea[cell] ? -heights[cell] : tile.Melt[i];
                // Lava that's neither in the sea nor in a river has welled up where plates part.
                open[i] = sea[cell] ? float.MaxValue : kind != GroundType.Lava ? 0f : tile.On[i] == Craters.Molten ? tile.Room[i] : Flows.Ashore;
                if (sea[cell]) ground[cell] = GroundType.Lava;
            }
            if (craters.Flows is { } flows)
            {
                flows.Cool(tile, frame.Metres, open, crust);
                for (int i = 0; i < Craters.Points; i++)
                {
                    if (crust[i] == 0f) continue;
                    int cell = (top + i / Craters.Side) * size + left + i % Craters.Side;
                    ground[cell] = GroundType.Rock;
                    if (cover[cell] > 0f) cover[cell] += crust[i];
                }
            }
            progress?.Report(.05f + .9f * Interlocked.Increment(ref done) / tiles);
            return room;
        }, _ => { });
        // Dust slides off slopes that are too steep for it.
        float steepest = .62f * (float)frame.Metres;
        Parallel.For(0, size, limit, row =>
        {
            for (int column = 0; column < size; column++)
            {
                int cell = row * size + column, l = column > 0 ? cell - 1 : cell, r = column < size - 1 ? cell + 1 : cell, u = row > 0 ? cell - size : cell, d = row < size - 1 ? cell + size : cell;
                float a = (heights[r] - heights[l]) / (r - l), b = (heights[d] - heights[u]) * size / (d - u);
                if (a * a + b * b > steepest * steepest && cover[cell] == 0f && ground[cell] != GroundType.Lava) ground[cell] = world.Icy ? GroundType.Ice : GroundType.Rock;
            }
        });
        progress?.Report(1f);
        return new LandPatch(frame, heights, cover, new byte[heights.Length], Nowhere(heights.Length), ground, sea, heights);
    }

    /// Smooth noise with features of one length, in metres, fixed to the planet. Places are too many metres from its centre for a float, so whole features are counted as integers.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static void AddNoise(Craters.Tile tile, double length, int seed, float[]? by, float strength, float[] to, int start)
    {
        double x = tile.X / length, y = tile.Y / length, z = tile.Z / length, fx = Math.Floor(x), fy = Math.Floor(y), fz = Math.Floor(z);
        I ix = Vector256.Create((int)fx), iy = Vector256.Create((int)fy), iz = Vector256.Create((int)fz);
        V rx = Vector256.Create((float)(x - fx)), ry = Vector256.Create((float)(y - fy)), rz = Vector256.Create((float)(z - fz));
        float often = (float)(1 / length);
        for (int i = 0; i < Craters.Points; i += 8)
        {
            V noise = SphereNoise.NoiseFrom(ix, iy, iz, Vector256.Create(tile.Dx, i) * often + rx, Vector256.Create(tile.Dy, i) * often + ry, Vector256.Create(tile.Dz, i) * often + rz, seed) * strength;
            if (by != null) noise *= Vector256.Create(by, i);
            (Vector256.Create(to, start + i) + noise).CopyTo(to, start + i);
        }
    }

    /// The bigger land under a square and a little way round it, without its craters.
    internal sealed class Under
    {
        /// How many of the bigger land's cells round the square are looked at: how far borders wander, and one more each to mix and to find slopes.
        private const int Round = 6;
        private const float Furthest = 4f;
        private readonly double _scale, _left, _top;    // the bigger land's cells for each of the square's points, and where its first one is
        private readonly int _firstColumn, _firstRow, _columns;
        private readonly float[] _height, _slope, _sand;
        private readonly GroundType[] _kind;

        public Under(ILand from, PatchFrame frame, Craters craters, ParallelOptions limit)
        {
            _scale = from.Total / frame.Total;
            (_left, _top) = ((frame.Left + .5) * _scale - .5, (frame.Top + .5) * _scale - .5);
            (_firstColumn, _firstRow) = ((int)Math.Floor(_left) - Round, (int)Math.Floor(_top) - Round);
            // In whole tiles, as that's how craters are dug.
            int last = (int)Math.Ceiling(frame.Size * _scale) + 2 * Round, tiles = last / Craters.Side + 1;
            _columns = tiles * Craters.Side;
            _height = new float[_columns * _columns];
            _slope = new float[_height.Length];
            _sand = new float[_height.Length];
            _kind = new GroundType[_height.Length];
            var known = new bool[_height.Length];
            Parallel.For(0, tiles * tiles, limit, () => new Craters.Tile(), (number, _, tile) =>
            {
                int left = number % tiles * Craters.Side, top = number / tiles * Craters.Side;
                var cells = new int[Craters.Points];
                Array.Fill(cells, -1);
                for (int i = 0; i < cells.Length; i++)
                {
                    int c = left + i % Craters.Side, r = top + i / Craters.Side;
                    if (c > last || r > last) continue;
                    var (face, column, row) = CubeGrid.Wrap(frame.Square.Face, _firstColumn + c, _firstRow + r, from.Total);
                    if (face >= 0) cells[i] = from.Find(face, column + .5, row + .5).Cell;
                }
                tile.Place((column, row) => frame.Direction((_firstColumn + left + column - _left) / _scale, (_firstRow + top + row - _top) / _scale), frame.Radius);
                // Past the edge of a face, cells are where the next face has them, not in line with this one's.
                float far = 0f;
                for (int i = 0; i < cells.Length; i++)
                {
                    if (cells[i] >= 0)
                    {
                        var (x, y, z) = from.Where(cells[i]);
                        (tile.Dx[i], tile.Dy[i], tile.Dz[i]) = ((float)(x * frame.Radius - tile.X), (float)(y * frame.Radius - tile.Y), (float)(z * frame.Radius - tile.Z));
                    }
                    far = Math.Max(far, tile.Dx[i] * tile.Dx[i] + tile.Dy[i] * tile.Dy[i] + tile.Dz[i] * tile.Dz[i]);
                }
                tile.Far = Math.Sqrt(far);
                craters.Dig(tile, from.Metres, false);
                for (int i = 0; i < cells.Length; i++)
                {
                    if (cells[i] < 0) continue;
                    int at = (top + i / Craters.Side) * _columns + left + i % Craters.Side;
                    // Seas and rivers of lava are found again, so they don't spill on to their shores.
                    bool melt = craters.Flows != null && (from.Sea(cells[i]) || tile.On[i] == Craters.Molten);
                    (_height[at], _kind[at], _sand[at], known[at]) = (from.Height(cells[i]) - tile.Height[i], melt ? GroundType.Rock : from.Ground(cells[i]), from.Sand(cells[i]), true);
                }
                return tile;
            }, _ => { });
            // Only three faces meet at a corner, so nothing is past it: the nearest cells on either side stand in.
            for (int r = 0; r <= last; r++)
                for (int c = 0; c <= last; c++)
                {
                    int at = r * _columns + c;
                    if (known[at]) continue;
                    int inC = Math.Clamp(_firstColumn + c, 0, from.Total - 1) - _firstColumn, inR = Math.Clamp(_firstRow + r, 0, from.Total - 1) - _firstRow;
                    (_height[at], _kind[at]) = ((_height[inR * _columns + c] + _height[r * _columns + inC]) / 2, _kind[inR * _columns + inC]);
                    _sand[at] = (_sand[inR * _columns + c] + _sand[r * _columns + inC]) / 2;
                }
            for (int r = 1; r < last; r++)
                for (int c = 1; c < last; c++)
                {
                    int at = r * _columns + c;
                    float a = _height[at + 1] - _height[at - 1], b = _height[at + _columns] - _height[at - _columns];
                    _slope[at] = MathF.Sqrt(a * a + b * b) / (2f * (float)from.Metres);
                }
        }

        /// The height at one of the square's points, smoothly between the bigger land's, and how steep it is.
        public (float Height, float Slope) At(int column, int row) => Mixed(column, row, _height, _slope);

        /// How much sand there is at one of them, from 0 to 1.
        public float Sand(int column, int row) => Mixed(column, row, _sand, _sand).Item1;

        private (float, float) Mixed(int column, int row, float[] one, float[] two)
        {
            double x = _left + column * _scale - _firstColumn, y = _top + row * _scale - _firstRow;
            int c = (int)(x + .5), r = (int)(y + .5), at = r * _columns + c;
            float u = (float)(x - c), v = (float)(y - r);
            float left = .5f * (.5f - u) * (.5f - u), right = .5f * (.5f + u) * (.5f + u), middle = 1f - left - right;
            float top = .5f * (.5f - v) * (.5f - v), bottom = .5f * (.5f + v) * (.5f + v), centre = 1f - top - bottom;
            float Row(float[] of, int i) => left * of[i - 1] + middle * of[i] + right * of[i + 1];
            float Mix(float[] of) => top * Row(of, at - _columns) + centre * Row(of, at) + bottom * Row(of, at + _columns);
            return (Mix(one), one == two ? 0f : Mix(two));
        }

        /// What the ground is at a point, looking so many of the bigger land's cells to one side.
        public GroundType Kind(int column, int row, float across, float down)
        {
            int c = (int)(_left + column * _scale - _firstColumn + Math.Clamp(across, -Furthest, Furthest) + .5), r = (int)(_top + row * _scale - _firstRow + Math.Clamp(down, -Furthest, Furthest) + .5);
            return _kind[r * _columns + c];
        }
    }
}
