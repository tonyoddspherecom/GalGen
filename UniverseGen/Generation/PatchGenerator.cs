using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using UniverseGen.Models;
using V = System.Runtime.Intrinsics.Vector256<float>;

namespace UniverseGen.Generation;

/// <summary>
/// Makes a square of a planet's land in more detail, from a whole planet or a bigger square. The bigger one gives the lie of the
/// land and the rivers that run in over its edges; this adds the hills that were too small to show, and then runs water over them and
/// wears them down as <see cref="LandGenerator"/> does. Down to a few metres, what matters more is soil creeping down slopes, cliffs that
/// can only be so steep, and the beds of the rivers themselves.
/// </summary>
public sealed class PatchGenerator
{
    /// <param name="planet">The planet that <paramref name="from"/> is of.</param>
    /// <param name="from">The land to start from.</param>
    /// <param name="centre">The direction of the middle of the square from the planet's centre.</param>
    /// <param name="size">Points along each side: a power of two, at least 128.</param>
    /// <param name="metres">Between one point and the next.</param>
    public LandPatch Generate(StarSystemBody planet, PlanetLand from, (double X, double Y, double Z) centre, int size, double metres, int passes = 4, int threads = 1, CancellationToken cancellationToken = default) =>
        Make(planet, from, new PatchFrame(centre, from.RadiusKm * 1000.0, size, metres), passes, threads, cancellationToken);

    /// <summary>One of the tiles that a square divides into, as <see cref="LandPatch.Tiles"/> counts them. Tiles meet: land and rivers carry on from each to the next.</summary>
    /// <param name="column">Which tile, from the west.</param>
    /// <param name="row">Which tile, from the north.</param>
    public LandPatch Generate(StarSystemBody planet, LandPatch from, int column, int row, int size, double metres, int passes = 4, int threads = 1, CancellationToken cancellationToken = default)
    {
        int tiles = from.Tiles(size, metres);
        if ((uint)column >= (uint)tiles) throw new ArgumentOutOfRangeException(nameof(column), $"There are {tiles} tiles each way.");
        if ((uint)row >= (uint)tiles) throw new ArgumentOutOfRangeException(nameof(row), $"There are {tiles} tiles each way.");
        double side = size * metres, middle = (tiles - 1) / 2.0;
        return Make(planet, from, from.Frame.Part(size, metres, (column - middle) * side, (middle - row) * side), passes, threads, cancellationToken);
    }

    private static LandPatch Make(StarSystemBody planet, ILand from, PatchFrame frame, int passes, int threads, CancellationToken cancellationToken)
    {
        var (size, metres) = (frame.Size, frame.Metres);
        if (size < 128 || size > 16384 || !int.IsPow2(size)) throw new ArgumentOutOfRangeException(nameof(size), "Must be a power of two, from 128 to 16384.");
        ArgumentOutOfRangeException.ThrowIfLessThan(passes, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(threads, 1);
        if (!(metres > 0) || metres >= from.Metres) throw new ArgumentOutOfRangeException(nameof(metres), "Must be finer than the land it's made from.");
        var world = new WorldGenerator.World(planet);
        Work? work = null;
        for (int s = 128; s <= size; s *= 2)
        {
            work = new Work(world, from, frame.With(s), metres, threads, work);
            for (int pass = 0; pass < passes; pass++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                work.Route();
                work.Collect();
                work.Wear();
                work.Creep();
                work.Settle();
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        work!.Route();
        work.FillPuddles();
        work.Route();
        work.Collect();
        return work.Finish();
    }

    /// The square at one size.
    private sealed class Work
    {
        private const float SecondsInYear = 3.156e7f;
        /// The steepest that hard rock stands: metres up for each along.
        private const float Sheer = 2.4f;
        /// As LandGenerator's, but less: small streams don't carry enough to wear a gorge back as far as great rivers do.
        private const float Bite = 1.6f;
        /// The land that has to drain through a place, in m², before there's a stream there and not just damp soil.
        private const float Spring = 60_000f;

        private readonly WorldGenerator.World _world;
        private readonly ILand _from;
        private readonly PatchFrame _frame;
        private readonly int _size, _threads;
        private readonly float _metres, _steeper;
        private readonly int[] _offsets = new int[CubeGrid.Ways];
        private readonly float[] _rise, _height, _level, _flow;
        private readonly byte[] _down;
        private readonly byte[] _hard;          // how hard the rock is
        private readonly bool[] _sea, _outlet;
        private readonly int[] _edge;           // the bigger land's cells along each side: top, bottom, left, right
        private int[] _order = [];
        private int _land;
        private readonly float[] _runoff;       // metres a year, for each row and column of a coarse grid
        private const int Coarse = 33;
        private readonly List<(int Cell, float Flow)> _in = [];
        private readonly List<(int Column, int Row, float Level, float Flow)> _beyond = [];     // rivers just outside, whose banks may reach in

        public Work(WorldGenerator.World world, ILand from, PatchFrame frame, double finest, int threads, Work? coarser)
        {
            // Slopes are steeper over a short way than a long one. Without this, each step down would wear hills lower than the one above has them.
            _steeper = (float)Math.Pow(finest / 25, -.12);
            (_world, _from, _frame, _size, _threads, _metres) = (world, from, frame, frame.Size, threads, (float)frame.Metres);
            int count = _size * _size;
            for (int way = 0; way < CubeGrid.Ways; way++) _offsets[way] = CubeGrid.Down[way] * _size + CubeGrid.Across[way];
            _rise = new float[count];
            _height = new float[count];
            _level = new float[count];
            _flow = new float[count];
            _down = new byte[count];
            _hard = new byte[count];
            _sea = new bool[count];
            _outlet = new bool[count];
            _edge = new int[_size * 4];
            _runoff = new float[Coarse * Coarse];
            for (int j = 0; j < Coarse; j++)
                for (int i = 0; i < Coarse; i++)
                {
                    var (x, y, z) = frame.Direction(i * (_size - 1.0) / (Coarse - 1), j * (_size - 1.0) / (Coarse - 1));
                    _runoff[j * Coarse + i] = LandGenerator.RunoffOf(world.RainAt((float)x, (float)y, (float)z));
                }
            Parallel.For(0, _size, Limit, row => { Lie(row); Rock(row); });
            Valleys();
            FindSea();
            Parallel.For(0, _size, Limit, row =>
            {
                for (int cell = row * _size, end = cell + _size; cell < end; cell++)
                    _height[cell] = coarser == null || _sea[cell] ? _rise[cell] : Math.Max(_rise[cell] - coarser.Worn(cell % _size, row), .02f);
            });
            Settle();
            Edges();
        }

        private ParallelOptions Limit => new() { MaxDegreeOfParallelism = _threads };

        private int Next(int cell, int way)
        {
            int column = (cell & (_size - 1)) + CubeGrid.Across[way], next = cell + _offsets[way];
            return (uint)column < (uint)_size && (uint)next < (uint)_height.Length ? next : -1;
        }

        // ── the lie of the land ───────────────────────────────────────────────

        /// One row as it would be if water never ran on it: the bigger land's shape, smoothly between its points, with smaller hills on it.
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private void Lie(int row)
        {
            var rough = new float[_size];
            var (east, north) = Bends(row);
            Span<float> weights = stackalloc float[9];
            for (int i = 0; i < _size; i++)
            {
                var (cell, right, down) = Under(i, row, east, north);
                if (row == 0) _edge[i] = cell;
                if (row == _size - 1) _edge[_size + i] = cell;
                if (i == 0) _edge[_size * 2 + row] = cell;
                if (i == _size - 1) _edge[_size * 3 + row] = cell;
                _sea[row * _size + i] = _from.Sea(cell);        // for now: FindSea settles it
                float l = .5f * (.5f - right) * (.5f - right), r = .5f * (.5f + right) * (.5f + right), m = 1f - l - r;
                float t = .5f * (.5f - down) * (.5f - down), b = .5f * (.5f + down) * (.5f + down), c = 1f - t - b;
                (weights[0], weights[1], weights[2], weights[3], weights[4], weights[5], weights[6], weights[7], weights[8]) =
                    (r * c, r * b, m * b, l * b, l * c, l * t, m * t, r * t, m * c);
                float here = _from.Height(cell), height = here * weights[8], river = River(cell) * weights[8], across = 0f, along = 0f;
                for (int way = 0; way < CubeGrid.Ways; way++)
                {
                    int next = _from.Next(cell, way);
                    float h = next < 0 ? here : _from.Height(next);
                    height += h * weights[way];
                    if (next >= 0) river += River(next) * weights[way];
                    across += h * CubeGrid.Across[way];
                    along += h * CubeGrid.Down[way];
                }
                float slope = MathF.Sqrt(across * across + along * along) / (6f * (float)_from.Metres);
                _rise[row * _size + i] = height;
                // Steep land is rugged; valley floors, plains by the sea, and the sea's bed are smoother.
                float even = height > 0f ? Math.Clamp(height / 150f, .15f, 1f) : .25f;
                rough[i] = Math.Min(.024f * even + .17f * slope, .12f) * (1f - .9f * Math.Min(river, 1f));
            }
            // Hills of every size between the last ones that the bigger land could show and the first ones that this can.
            for (int power = (int)Math.Floor(Math.Log2(_from.Metres * 2.5)); ; power--)
            {
                double length = Math.Pow(2, power);
                if (length < _metres * 2.5) break;
                float strength = (float)(length * Math.Pow(length / (_from.Metres * 2.5), .22));
                AddNoise(row, length, _world.Seed + 200 + power * 7919, rough, strength, _rise, row * _size);
            }
        }

        /// Smoothing the bigger land leaves bumps along the floors of its narrow valleys, which would dam them. This has its rivers fall all the way.
        private void Valleys()
        {
            // Every cell of the bigger land that's under the square or near it.
            int skip = Math.Max((int)(_from.Metres / _metres / 2), 1);
            var under = new HashSet<int>();
            for (int row = 0; row < _size + skip; row += skip)
            {
                int at = Math.Min(row, _size - 1);
                var (east, north) = Bends(at);
                for (int column = 0; column < _size + skip; column += skip) under.Add(Under(Math.Min(column, _size - 1), at, east, north).Cell);
            }
            for (int ring = 0; ring < 2; ring++)
                foreach (int cell in under.ToArray())
                    for (int way = 0; way < CubeGrid.Ways; way++) if (_from.Next(cell, way) is var n && n >= 0) under.Add(n);

            float least = Math.Max(.05f, (float)(_from.Metres * _from.Metres * 10 / SecondsInYear)), wide = (float)(_from.Metres / _metres);
            var places = new Dictionary<int, (double Column, double Row)>();
            (double Column, double Row) Place(int cell)
            {
                if (!places.TryGetValue(cell, out var place)) { Inside(cell, out place.Column, out place.Row); places[cell] = place; }
                return place;
            }
            foreach (int cell in under)
            {
                if (_from.Sea(cell) || _from.Flow(cell) < least || Onward(cell) is var next && next < 0) continue;
                var (c0, r0) = Place(cell);
                var (c1, r1) = Place(next);
                float h0 = _from.Height(cell), h1 = _from.Sea(next) ? Math.Min(h0, 0f) : _from.Height(next), dc = (float)(c1 - c0), dr = (float)(r1 - r0), length = Math.Max(dc * dc + dr * dr, 1e-6f);
                float reach = Width(_from.Flow(cell)) / _metres;
                if (reach > 1f && !_from.Sea(next))
                {
                    int steps = (int)Math.Ceiling(Math.Sqrt(length));
                    for (int i = 0; i < steps; i++)
                    {
                        int c = (int)Math.Round(c0 + dc * i / steps), r = (int)Math.Round(r0 + dr * i / steps), outside = Math.Max(Math.Max(-c, c - _size + 1), Math.Max(-r, r - _size + 1));
                        if (outside > 0 && outside < reach) _beyond.Add((c, r, h0 + (h1 - h0) * i / steps, _from.Flow(cell)));
                    }
                }
                int left = (int)Math.Max(Math.Min(c0, c1) - wide, 0), right = (int)Math.Min(Math.Max(c0, c1) + wide + 1, _size - 1);
                int top = (int)Math.Max(Math.Min(r0, r1) - wide, 0), bottom = (int)Math.Min(Math.Max(r0, r1) + wide + 1, _size - 1);
                for (int r = top; r <= bottom; r++)
                    for (int c = left; c <= right; c++)
                    {
                        float x = (float)(c - c0), y = (float)(r - r0), t = Math.Clamp((x * dc + y * dr) / length, 0f, 1f);
                        x -= dc * t;
                        y -= dr * t;
                        float away = x * x + y * y;
                        if (away > wide * wide) continue;
                        // Within a point of the course it's as low as the course is.
                        float height = h0 + (h1 - h0) * t + Math.Max(away - 1f, 0f) / wide * _metres;
                        if (_rise[r * _size + c] > height) _rise[r * _size + c] = height;
                    }
            }
        }

        private void Rock(int row)
        {
            float[] one = new float[_size], hard = new float[_size];
            Array.Fill(one, 1f);
            foreach (var (length, strength) in new[] { (2600.0, .6f), (900.0, .5f), (260.0, .3f) })
                if (length > _metres * 2.5) AddNoise(row, length, _world.Seed + 121 + (int)length, one, strength, hard, 0);
            for (int i = 0; i < _size; i++) _hard[row * _size + i] = (byte)Math.Clamp(128f + hard[i] * 200f, 0f, 255f);
        }

        /// How much of a river a cell of the bigger land has in it: 0 for none, 1 for a great one.
        private float River(int cell) => _from.Sea(cell) ? 0f : Math.Clamp((MathF.Log10(_from.Flow(cell) + .01f) + 1.3f) * .4f, 0f, 1.2f);

        /// Smooth noise with features of one length, in metres. It's fixed to the planet, not the square. A planet has too many metres for a float,
        /// so whole features are counted from its centre as integers.
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private void AddNoise(int row, double length, int seed, float[] by, float strength, float[] to, int start)
        {
            double often = 1 / length, up = _frame.Up(row), left = _frame.Right(0);
            var (c, e, n) = (_frame.Centre, _frame.East, _frame.North);
            double x = (c.X * _frame.Radius + n.X * up + e.X * left) * often, y = (c.Y * _frame.Radius + n.Y * up + e.Y * left) * often, z = (c.Z * _frame.Radius + n.Z * up + e.Z * left) * often;
            double fx = Math.Floor(x), fy = Math.Floor(y), fz = Math.Floor(z);
            var (ox, oy, oz) = (Vector256.Create((int)fx), Vector256.Create((int)fy), Vector256.Create((int)fz));
            V steps = Vector256.Create(0f, 1f, 2f, 3f, 4f, 5f, 6f, 7f) * (float)(_metres * often);
            for (int i = 0; i < _size; i += 8)
            {
                V along = steps + Vector256.Create((float)(i * (_metres * often)));
                V noise = SphereNoise.NoiseFrom(ox, oy, oz, along * (float)e.X + Vector256.Create((float)(x - fx)), along * (float)e.Y + Vector256.Create((float)(y - fy)),
                    along * (float)e.Z + Vector256.Create((float)(z - fz)), seed);
                int at = start + i;
                (Vector256.Create(to, at) + noise * Vector256.Create(by, i) * strength).CopyTo(to, at);
            }
        }

        /// How far to one side to look, in metres, for what's under each point of a row. The bigger land's valleys can only run eight ways, and this bends them.
        private (float[] East, float[] North) Bends(int row)
        {
            var one = new float[_size];
            Array.Fill(one, 1f);
            float[] east = new float[_size], north = new float[_size];
            for (int octave = 0; octave < 3; octave++)
            {
                double length = _from.Metres * 5 / (1 << octave);
                float strength = (float)(_from.Metres * 2.4 / (1 << octave));
                AddNoise(row, length, _world.Seed + 101 + octave, one, strength, east, 0);
                AddNoise(row, length, _world.Seed + 111 + octave, one, strength, north, 0);
            }
            return (east, north);
        }

        /// Bends for a single place, on the square or near it.
        private (double East, double North) BendAt(double column, double row)
        {
            var (x, y, z) = _frame.Flat(column, row);
            double Of(double length, int seed)
            {
                double u = x / length, v = y / length, w = z / length, fu = Math.Floor(u), fv = Math.Floor(v), fw = Math.Floor(w);
                return SphereNoise.NoiseFrom(Vector256.Create((int)fu), Vector256.Create((int)fv), Vector256.Create((int)fw),
                    Vector256.Create((float)(u - fu)), Vector256.Create((float)(v - fv)), Vector256.Create((float)(w - fw)), seed)[0];
            }
            double east = 0, north = 0;
            for (int octave = 0; octave < 3; octave++)
            {
                double length = _from.Metres * 5 / (1 << octave), strength = _from.Metres * 2.4 / (1 << octave);
                east += Of(length, _world.Seed + 101 + octave) * strength;
                north += Of(length, _world.Seed + 111 + octave) * strength;
            }
            return (east, north);
        }

        private (int Cell, float Right, float Down) Under(int column, int row, float[] east, float[] north)
        {
            var (x, y, z) = _frame.Direction(column + east[column] / _metres, row - north[column] / _metres);
            return _from.Find(x, y, z);
        }

        /// How much this one wore away at a point of one twice the size.
        private float Worn(int column, int row)
        {
            float u = column / 2f - .25f, v = row / 2f - .25f;
            int i = Math.Clamp((int)u, 0, _size - 2), j = Math.Clamp((int)v, 0, _size - 2), at = j * _size + i;
            u = Math.Clamp(u - i, 0f, 1f);
            v = Math.Clamp(v - j, 0f, 1f);
            float Of(int cell) => _sea[cell] ? 0f : _rise[cell] - _height[cell];
            float top = Of(at) + (Of(at + 1) - Of(at)) * u, bottom = Of(at + _size) + (Of(at + _size + 1) - Of(at + _size)) * u;
            return top + (bottom - top) * v;
        }

        /// Sea is what's below sea level and joined to the bigger land's sea.
        private void FindSea()
        {
            var queue = new Queue<int>();
            for (int row = 0; row < _size; row++)
                for (int column = 0; column < _size; column++)
                {
                    int cell = row * _size + column;
                    if (_rise[cell] >= 0f) _sea[cell] = false;
                    else if (_sea[cell]) queue.Enqueue(cell);
                }
            while (queue.TryDequeue(out int cell))
                for (int way = 0; way < CubeGrid.Ways; way += 2)
                    if (Next(cell, way) is var n && n >= 0 && !_sea[n] && _rise[n] < 0f) { _sea[n] = true; queue.Enqueue(n); }
        }

        /// How many points in from the edges the land is settled.
        private int Strip => Math.Clamp((int)(_from.Metres * 12 / _metres), 4, _size / 8);

        /// Brings the land along the edges to a shape that depends only on where it is, so that squares side by side meet.
        public void Settle()
        {
            int strip = Strip;
            Parallel.For(0, _size, Limit, row =>
            {
                for (int column = 0; column < _size; column++)
                {
                    int away = Math.Min(Math.Min(column, _size - 1 - column), Math.Min(row, _size - 1 - row));
                    if (away >= strip) { column = _size - 1 - strip; continue; }
                    int cell = row * _size + column;
                    if (_sea[cell]) continue;
                    float t = 1f - away / (float)strip;
                    _height[cell] += (Math.Max(_rise[cell], .02f) - _height[cell]) * (t * t * (3f - 2f * t));
                }
            });
        }

        /// Finds where water leaves the square, and where the bigger land's rivers come in.
        private void Edges()
        {
            var near = new HashSet<int>();
            int lowest = -1;
            for (int i = 0; i < _size * 4; i++)
            {
                int along = i % _size;
                var (column, row) = (i / _size) switch { 0 => (along, 0), 1 => (along, _size - 1), 2 => (0, along), _ => (_size - 1, along) };
                int cell = row * _size + column;
                if (_sea[cell]) continue;
                if (lowest < 0 || _rise[cell] < _rise[lowest]) lowest = cell;
                int parent = _edge[i], next = Onward(parent);
                near.Add(parent);
                for (int way = 0; way < CubeGrid.Ways; way++) if (_from.Next(parent, way) is var n && n >= 0) near.Add(n);
                if (next < 0 || !Inside(next, out _, out _)) _outlet[cell] = true;
            }
            // Rivers cross each edge at one place, the same whichever side it's seen from: where the land there is lowest.
            var gates = new List<(int Cell, bool In)>();
            int reach = Math.Max((int)(_from.Metres / _metres * 1.5), 1);
            foreach (int parent in near.Order())
            {
                int next = Onward(parent);
                float flow = _from.Flow(parent);
                if (next < 0 || flow < .001f) continue;
                bool from = Inside(parent, out double c0, out double r0), to = Inside(next, out double c1, out double r1);
                if (from == to) continue;
                double t = from ? 1 : 0;
                foreach (var (a, b) in new[] { (c0, c1), (r0, r1) })
                    foreach (double side in new[] { -.5, _size - .5 })
                        if ((a - side) * (b - side) < 0) t = from ? Math.Min(t, (a - side) / (a - b)) : Math.Max(t, (a - side) / (a - b));
                double column = c0 + (c1 - c0) * t, row = r0 + (r1 - r0) * t;
                bool upright = Math.Min(Math.Abs(column + .5), Math.Abs(column - _size + .5)) < Math.Min(Math.Abs(row + .5), Math.Abs(row - _size + .5));
                int x = Math.Clamp((int)Math.Round(column), 0, _size - 1), y = Math.Clamp((int)Math.Round(row), 0, _size - 1), best = y * _size + x;
                for (int k = -reach; k <= reach; k++)
                {
                    int c = upright ? x : x + k, r = upright ? y + k : y;
                    if ((uint)c < (uint)_size && (uint)r < (uint)_size && _rise[r * _size + c] < _rise[best]) best = r * _size + c;
                }
                if (_sea[best]) continue;
                if (to) _in.Add((best, flow));
                else if (flow < .05f) continue;
                gates.Add((best, to));
                for (int k = -reach; k <= reach; k++)
                {
                    int c = upright ? best % _size : best % _size + k, r = upright ? best / _size + k : best / _size;
                    if ((uint)c < (uint)_size && (uint)r < (uint)_size) _outlet[r * _size + c] = false;
                }
            }
            foreach (var (cell, inward) in gates) if (!inward) _outlet[cell] = true;
            foreach (var (cell, inward) in gates) if (inward) _outlet[cell] = false;
            bool any = false;
            foreach (bool outlet in _outlet) any |= outlet;
            if (!any && lowest >= 0) _outlet[lowest] = true;
        }

        private int Onward(int cell) => _from.Downstream(cell) is var way && way == PlanetLand.Nowhere ? -1 : _from.Next(cell, way);

        private bool Inside(int parent, out double column, out double row)
        {
            var (x, y, z) = _from.Where(parent);
            var (c, r) = _frame.Find(x, y, z);
            // Where the bends have moved it to: closes in on the place that looks here for what's under it.
            (column, row) = (c, r);
            for (int i = 0; i < 12; i++)
            {
                var (east, north) = BendAt(column, row);
                column += (c - east / _metres - column) * .7;
                row += (r + north / _metres - row) * .7;
            }
            return _frame.Holds(column, row);
        }

        // ── water ─────────────────────────────────────────────────────────────

        /// As LandGenerator's: works inland from the sea, and from where water leaves, always from the lowest place reached so far.
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        public void Route()
        {
            int land = 0;
            foreach (bool sea in _sea) if (!sea) land++;
            if (_order.Length < land) _order = new int[land];
            _land = 0;
            var heap = new Heap(1 << 16);
            var reached = new bool[_height.Length];
            var settled = new bool[_height.Length];
            Array.Fill(_down, PlanetLand.Nowhere);
            for (int cell = 0; cell < _height.Length; cell++)
            {
                if (_sea[cell]) { _level[cell] = 0f; reached[cell] = settled[cell] = true; continue; }
                bool shore = false;
                for (int way = 0; way < CubeGrid.Ways && !shore; way++) shore = Next(cell, way) is var n && n >= 0 && _sea[n];
                if (!shore && !_outlet[cell]) continue;
                _level[cell] = shore ? Math.Max(_height[cell], .01f) : _height[cell];
                reached[cell] = true;
                heap.Push(_level[cell], cell);
            }
            float rise = _metres * 2e-6f;
            while (heap.Count > 0)
            {
                int cell = heap.Pop();
                float level = _level[cell], steepest = 0f;
                settled[cell] = true;
                _order[_land++] = cell;
                for (int way = 0; way < CubeGrid.Ways; way++)
                {
                    int next = Next(cell, way);
                    if (next < 0) continue;
                    if (settled[next])
                    {
                        uint chance = ((uint)cell * 8u + (uint)way) * 2654435761u;
                        chance = (chance ^ chance >> 15) * 0x2c1b3c6du;
                        float drop = (level - _level[next]) * ((way & 1) == 0 ? 1f : .7071f) * (.6f + (chance >> 24) * .0031f);
                        if (drop > steepest && !(_outlet[cell] && !_sea[next])) (steepest, _down[cell]) = (drop, (byte)way);
                    }
                    else if (!reached[next])
                    {
                        reached[next] = true;
                        uint chance = (uint)next * 2654435761u;
                        // Never so little that a float this high can't tell the difference.
                        _level[next] = Math.Max(_height[next], level + Math.Max(rise, level * 2.5e-7f) * (1f + (chance >> 24) * .02f) + 1e-5f);
                        heap.Push(_level[next], next);
                    }
                }
            }
        }

        private bool Lake(int cell) => !_sea[cell] && _level[cell] > _height[cell] + .4f;

        private float RunoffAt(int cell)
        {
            float u = (float)(cell & (_size - 1)) / (_size - 1) * (Coarse - 1), v = (float)(cell / _size) / (_size - 1) * (Coarse - 1);
            int i = Math.Min((int)u, Coarse - 2), j = Math.Min((int)v, Coarse - 2), at = j * Coarse + i;
            u -= i;
            v -= j;
            float top = _runoff[at] + (_runoff[at + 1] - _runoff[at]) * u, bottom = _runoff[at + Coarse] + (_runoff[at + Coarse + 1] - _runoff[at + Coarse]) * u;
            return top + (bottom - top) * v;
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        public void Collect()
        {
            float area = _metres * _metres / SecondsInYear;
            for (int i = 0; i < _land; i++) _flow[_order[i]] = RunoffAt(_order[i]) * area;
            foreach (var (cell, flow) in _in) _flow[cell] += flow;
            for (int i = _land - 1; i >= 0; i--)
            {
                int cell = _order[i];
                if (_down[cell] == PlanetLand.Nowhere) continue;
                int next = cell + _offsets[_down[cell]];
                if (!_sea[next]) _flow[next] += _flow[cell];
            }
        }

        // ── wear ──────────────────────────────────────────────────────────────

        /// How steep a place can stand: soil and loose stone settle to a slope, but where the rock is hard its thickest beds make cliffs.
        private float Steepest(int cell, float height)
        {
            float hard = _hard[cell] / 255f;
            if (hard > .62f)
            {
                float bed = height / 45f + hard * 2f;
                bed -= MathF.Floor(bed);
                if (bed > .68f) return Sheer;
            }
            return (.22f + .42f * hard) * _steeper;
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        public void Wear()
        {
            float spring = Spring / SecondsInYear * .4f;
            for (int i = 0; i < _land; i++)
            {
                int cell = _order[i], way = _down[cell];
                if (way == PlanetLand.Nowhere) { _level[cell] = _height[cell] = Math.Min(_height[cell], _rise[cell]); continue; }
                int next = cell + _offsets[way];
                float below = _level[next], metres = (way & 1) == 0 ? _metres : _metres * 1.4142f;
                if (_height[cell] <= below)
                {
                    _level[cell] = below + 1e-5f;
                    _height[cell] += (below - _height[cell]) * .1f;
                    continue;
                }
                float bite = Bite * 1000f * MathF.Sqrt(Math.Max(_flow[cell] - spring, 0f)) / metres;
                float height = (_rise[cell] + bite * below) / (1f + bite);
                // No steeper than it can stand, against any lower ground next to it.
                // A little different everywhere, or slopes come out as flat as cut stone.
                uint chance = (uint)cell * 2654435761u;
                chance = (chance ^ chance >> 15) * 0x2c1b3c6du;
                float limit = Steepest(cell, height) * _metres * (.55f + (chance >> 24) * .0035f);
                for (int w = 0; w < CubeGrid.Ways; w++)
                    if (Next(cell, w) is var n && n >= 0 && _level[n] < height) height = Math.Min(height, _level[n] + limit * ((w & 1) == 0 ? 1f : 1.4142f));
                _height[cell] = _level[cell] = Math.Max(height, below + 1e-4f);
            }
        }

        /// Soil creeps downhill, which rounds off the hills between streams. Rock too steep for soil stays as it is.
        public void Creep()
        {
            const float reach = 14f;        // metres
            int rounds = _metres > 60f ? 0 : Math.Clamp((int)(reach / _metres), 1, 4);
            float spring = Spring / SecondsInYear;
            var before = new float[_height.Length];
            for (int round = 0; round < rounds; round++)
            {
                Array.Copy(_height, before, before.Length);
                Parallel.For(1, _size - 1, Limit, row =>
                {
                    for (int cell = row * _size + 1, end = cell + _size - 2; cell < end; cell++)
                    {
                        if (_sea[cell] || _flow[cell] > spring) continue;
                        float h = before[cell], l = before[cell - 1], r = before[cell + 1], u = before[cell - _size], d = before[cell + _size];
                        float steep = Math.Max(MathF.Abs(r - l), MathF.Abs(d - u)) / (2f * _metres);
                        _height[cell] = h + ((l + r + u + d) * .25f - h) * (steep < .8f ? .7f : .15f);
                    }
                });
            }
        }

        /// Fills hollows too small to hold a lake for long.
        public void FillPuddles()
        {
            var seen = new bool[_height.Length];
            var pond = new List<int>();
            float smallest = Math.Max(Math.Max(3000f, 2f * (float)(_from.Metres * _from.Metres)) / (_metres * _metres), 12f);
            for (int i = 0; i < _land; i++)
            {
                if (seen[_order[i]] || _level[_order[i]] <= _height[_order[i]]) continue;
                pond.Clear();
                pond.Add(_order[i]);
                seen[_order[i]] = true;
                float deepest = 0f;
                for (int k = 0; k < pond.Count; k++)
                {
                    deepest = Math.Max(deepest, _level[pond[k]] - _height[pond[k]]);
                    for (int way = 0; way < CubeGrid.Ways; way++)
                        if (Next(pond[k], way) is var n && n >= 0 && !seen[n] && !_sea[n] && _level[n] > _height[n]) { seen[n] = true; pond.Add(n); }
                }
                if (pond.Count < smallest || deepest < 1f) foreach (int cell in pond) _height[cell] = _level[cell];
            }
        }

        // ── the result ────────────────────────────────────────────────────────

        /// Metres across, and deep, that a river of so many m³/s has worn its bed.
        private static float Width(float flow) => 5f * MathF.Sqrt(flow);
        private static float Depth(float flow) => .35f * MathF.Pow(flow, .4f);

        /// Cuts the beds of rivers wide enough to show, and gives how deep the water is in them.
        private float[] Beds()
        {
            var water = new float[_height.Length];
            for (int i = _land - 1; i >= 0; i--)
            {
                int cell = _order[i];
                float half = Width(_flow[cell]) / 2f / _metres;
                if (half < .5f) continue;
                // Great rivers needn't be cut at every point of the way.
                int column = cell & (_size - 1), row = cell / _size, step = Math.Max((int)(half / 6f), 1);
                if (step > 1 && (column + row) % step != 0) continue;
                Cut(column, row, _level[cell] - (Lake(cell) ? 0f : .15f * Depth(_flow[cell])), half, Depth(_flow[cell]));
            }
            foreach (var (column, row, level, flow) in _beyond) Cut(column, row, level - .15f * Depth(flow), Width(flow) / 2f / _metres, Depth(flow));
            return water;

            void Cut(int column, int row, float top, float half, float depth)
            {
                int reach = (int)MathF.Ceiling(half * 1.7f);
                for (int r = Math.Max(row - reach, 0); r <= Math.Min(row + reach, _size - 1); r++)
                    for (int c = Math.Max(column - reach, 0); c <= Math.Min(column + reach, _size - 1); c++)
                    {
                        int at = r * _size + c;
                        if (_sea[at]) continue;
                        float away = MathF.Sqrt((r - row) * (r - row) + (c - column) * (c - column)) / half;
                        if (away <= 1f)
                        {
                            float bed = top - depth * (1f - away * away * .85f);
                            if (_height[at] > bed) _height[at] = bed;
                            water[at] = Math.Max(water[at], top - _height[at]);
                        }
                        // The banks slope up from it.
                        else if (away < 1.7f) _height[at] = Math.Min(_height[at], Math.Max(top + .1f + (away - 1f) * half * _metres * .45f, top));
                    }
            }
        }

        public LandPatch Finish()
        {
            int count = _height.Length;
            var uncut = (float[])_height.Clone();
            var lakes = new bool[count];
            for (int cell = 0; cell < count; cell++) lakes[cell] = Lake(cell);
            float[] water = Beds();
            var cover = new float[count];
            var flow = new byte[count];
            var ground = new GroundType[count];
            Parallel.For(0, _size, Limit, row =>
            {
                var (east, north) = Bends(row);
                for (int column = 0; column < _size; column++)
                {
                    int cell = row * _size + column;
                    flow[cell] = _sea[cell] ? (byte)0 : PlanetLand.FlowToByte(_flow[cell]);
                    // The bigger land's kinds of ground, with borders that wander by as much as its points are apart.
                    var (parent, right, down) = Under(column, row, east, north);
                    uint chance = (uint)cell * 2654435761u;
                    chance = (chance ^ chance >> 15) * 0x2c1b3c6du;
                    float a = right + ((chance >> 24) / 255f - .5f) * .5f + Wander(cell, 1), b = down + ((chance >> 16 & 255) / 255f - .5f) * .5f + Wander(cell, 2);
                    int side = MathF.Abs(a) > MathF.Abs(b) ? a > .5f ? 0 : a < -.5f ? 4 : -1 : b > .5f ? 2 : b < -.5f ? 6 : -1;
                    if (side >= 0 && _from.Next(parent, side) is var beside && beside >= 0) parent = beside;
                    GroundType kind = _from.Ground(parent);

                    if (_sea[cell]) { cover[cell] = -_height[cell]; ground[cell] = kind == GroundType.Ice ? kind : GroundType.Water; continue; }
                    float ice = _from.Ice(parent);
                    if (ice > 0f) { cover[cell] = ice; ground[cell] = GroundType.Ice; continue; }
                    if (lakes[cell]) { cover[cell] = Math.Max(_level[cell] - _height[cell], .1f); ground[cell] = GroundType.Water; continue; }
                    if (water[cell] > .02f) { cover[cell] = water[cell]; ground[cell] = GroundType.Water; continue; }
                    float l = _height[column > 0 ? cell - 1 : cell], r = _height[column < _size - 1 ? cell + 1 : cell], u = _height[row > 0 ? cell - _size : cell], d = _height[row < _size - 1 ? cell + _size : cell];
                    float steep = MathF.Sqrt((r - l) * (r - l) + (d - u) * (d - u)) / (2f * _metres);
                    if (kind is GroundType.Water or GroundType.Ice) kind = GroundType.Soil;
                    if (steep > .95f) kind = GroundType.Rock;
                    else if (_height[cell] < 2.5f && _metres < 100f) kind = GroundType.Sand;       // a beach
                    ground[cell] = kind;
                }
            });
            return new LandPatch(_frame, _height, cover, flow, _down, ground, _sea, uncut);
        }

        /// From about -½ to ½, by where the ground has been worn: borders between kinds of ground follow the shape of the land.
        private float Wander(int cell, int salt) => MathF.Sin((_rise[cell] - _height[cell]) * .35f + _height[cell] * .05f * salt) * .35f;
    }
}
