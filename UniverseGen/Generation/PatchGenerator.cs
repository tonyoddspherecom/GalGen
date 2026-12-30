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
public sealed partial class PatchGenerator
{
    /// <summary>Makes a square from a whole planet.</summary>
    /// <param name="planet">The planet that <paramref name="from"/> is of.</param>
    /// <param name="progress">Told how much is done, from 0 to 1.</param>
    public LandPatch Generate(StarSystemBody planet, PlanetLand from, LandSquare square, int passes = 4, int threads = 1, IProgress<float>? progress = null, CancellationToken cancellationToken = default) =>
        Make(new WorldGenerator.World(planet), from, from.RadiusKm, square, passes, threads, progress, cancellationToken);

    /// <summary>Makes a square from bigger ones. Squares meet: land and rivers carry on from each to the next, whichever bigger ones they're in.</summary>
    /// <param name="planet">The planet that <paramref name="from"/> are of.</param>
    /// <param name="from">The bigger squares: at least those that <see cref="LandSquare.Needs"/> gives.</param>
    public LandPatch Generate(StarSystemBody planet, IReadOnlyCollection<LandPatch> from, LandSquare square, int passes = 4, int threads = 1, IProgress<float>? progress = null, CancellationToken cancellationToken = default)
    {
        if (from.Count == 0) throw new ArgumentException("There must be land to start from.", nameof(from));
        LandPatch like = from.First();
        Check(square, like.Metres, like.RadiusKm);
        return Make(new WorldGenerator.World(planet), new LandMosaic(square, from), like.RadiusKm, square, passes, threads, progress, cancellationToken);
    }

    internal static void Check(LandSquare square, double metres, float radiusKm)
    {
        if (!square.IsValid) throw new ArgumentOutOfRangeException(nameof(square), "There's no such square.");
        if (square.Size < 128 || square.Size > 16384 || !int.IsPow2(square.Size)) throw new ArgumentOutOfRangeException(nameof(square), "Its size must be a power of two, from 128 to 16384.");
        if (square.Metres(radiusKm) >= metres * .99) throw new ArgumentOutOfRangeException(nameof(square), "Must be finer than the land it's made from.");
    }

    internal static LandPatch Make(WorldGenerator.World world, ILand from, float radiusKm, LandSquare square, int passes, int threads, IProgress<float>? progress, CancellationToken cancellationToken)
    {
        Check(square, from.Metres, radiusKm);
        int size = square.Size;
        ArgumentOutOfRangeException.ThrowIfLessThan(passes, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(threads, 1);
        var frame = new PatchFrame(square, radiusKm);
        double metres = frame.Metres;
        // Each size is four times the work of the one before. One is about what it takes to find the way water runs.
        double done = 0, total = 0;
        for (int s = size; s >= 128; s /= 2) total += (double)s * s * (1.5 + passes * 1.75);
        total += (double)size * size * 4;
        void Did(int s, double steps) { cancellationToken.ThrowIfCancellationRequested(); progress?.Report((float)Math.Min((done += (double)s * s * steps) / total, 1)); }

        Work? work = null;
        for (int s = 128; s <= size; s *= 2)
        {
            work = new Work(world, from, frame.With(s), metres, threads, work);
            Did(s, 1.5);
            for (int pass = 0; pass < passes; pass++)
            {
                work.Route();
                Did(s, 1);
                work.Drain();
                // Water still runs the same way along what's been cut, so there's no need to work that out again.
                work.Overflow();
                work.Collect();
                work.Wear();
                work.Creep();
                work.Settle();
                Did(s, .75);
            }
        }
        // Breach can deal with most of these, along with everything else.
        work!.Deepen();
        work.Raise();
        work.Route();
        Did(size, 1);
        if (work.Breach()) work.Route();
        // Bringing the edges back to their shape makes some of the hollows there again.
        if (work.Overflow()) work.Route();
        work.FillPuddles();
        Did(size, 1);
        work.Route();
        for (int round = 0; round < 6 && work.Spill(); round++) work.Route();
        work.Collect();
        for (int round = 0; round < 2 && work.Dry(); round++)
        {
            work.Route();
            work.Collect();
        }
        work.Rescue();
        Did(size, 1);
        LandPatch land = work.Finish();
        Did(size, 1);
        return land;
    }

    /// The square at one size.
    private sealed partial class Work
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
        private readonly double _finest;        // metres between points at the last size
        private readonly int[] _offsets = new int[CubeGrid.Ways];
        private readonly float[] _rise, _height, _level, _flow;
        private readonly byte[] _down;
        private readonly byte[] _hard;          // how hard the rock is
        private readonly bool[] _sea, _outlet;
        private readonly bool[] _cut;           // where water has cut its way out of a hollow
        /// How high the bigger land's lakes stand where they are, and round them how high the ground has to stay to hold them in, which is never
        /// higher than it was to begin with. Or null if there are none.
        private float[]? _stand;
        private bool[]? _bank;                  // which of those are round a lake and not in it, until the land has its shape
        private int[] _order = [];
        private int _land;
        private readonly float[] _runoff;       // metres a year, for each row and column of a coarse grid
        private const int Coarse = 33;
        private readonly List<(int Cell, float Flow)> _in = [];
        /// Where streams come in, and where trickles sink.
        private readonly HashSet<int> _streams = [], _sunk = [];
        /// Where there turned out to be no lower ground to cut a way out to.
        private readonly HashSet<int> _low = [];

        public Work(WorldGenerator.World world, ILand from, PatchFrame frame, double finest, int threads, Work? coarser)
        {
            // Slopes are steeper over a short way than a long one. Without this, each step down would wear hills lower than the one above has them.
            _steeper = (float)Math.Pow(finest / 25, -.12);
            _finest = finest;
            (_world, _from, _frame, _size, _threads, _metres) = (world, from, frame, frame.Size, threads, (float)frame.Metres);
            _shape = frame.Shape();
            int count = _size * _size;
            for (int way = 0; way < CubeGrid.Ways; way++) _offsets[way] = CubeGrid.Down[way] * _size + CubeGrid.Across[way];
            _rise = new float[count];
            _height = new float[count];
            _level = new float[count];
            _flow = new float[count];
            _down = new byte[count];
            _hard = new byte[count];
            _sea = new bool[count];
            _held = new bool[count];
            _led = new byte[count];
            _outlet = new bool[count];
            _cut = new bool[count];
            _state = new byte[count];
            _runoff = new float[Coarse * Coarse];
            for (int j = 0; j < Coarse; j++)
                for (int i = 0; i < Coarse; i++)
                {
                    double column = i * (_size - 1.0) / (Coarse - 1), row = j * (_size - 1.0) / (Coarse - 1);
                    var (x, y, z) = frame.Direction(column, row);
                    // Points aren't all the same distance apart, so they don't all catch as much.
                    _runoff[j * Coarse + i] = LandGenerator.RunoffOf(world.RainAt((float)x, (float)y, (float)z)) * frame.Area(column, row);
                }
            Parallel.For(0, _size, Limit, row => { Lie(row); Rock(row); });
            Valleys();
            Banks();
            FindSea();
            Parallel.For(0, _size, Limit, row =>
            {
                for (int cell = row * _size, end = cell + _size; cell < end; cell++)
                    _height[cell] = coarser == null || _sea[cell] || _held[cell] || Stands(cell) ? _rise[cell] : Math.Max(_rise[cell] - coarser.Worn(cell % _size, row), Floor(cell));
            });
            Settle();
            Edges();
            ShutLakes();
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
            var line = new Line(_frame, row);
            var (columns, rows) = Bends(line);
            Span<float> weights = stackalloc float[9];
            // The bigger land's points round each of this one's, which are the same for many in a row. The last is the one in the middle.
            Span<float> beside = stackalloc float[9], rivers = stackalloc float[9], lakes = stackalloc float[9];
            int known = -1;
            float slope = 0f;
            bool wet = false;
            for (int i = 0; i < _size; i++)
            {
                var (cell, right, down) = Under(i, row, columns, rows);
                _sea[row * _size + i] = _from.Sea(cell);        // for now: FindSea settles it
                float l = .5f * (.5f - right) * (.5f - right), r = .5f * (.5f + right) * (.5f + right), m = 1f - l - r;
                float t = .5f * (.5f - down) * (.5f - down), b = .5f * (.5f + down) * (.5f + down), c = 1f - t - b;
                (weights[0], weights[1], weights[2], weights[3], weights[4], weights[5], weights[6], weights[7], weights[8]) =
                    (r * c, r * b, m * b, l * b, l * c, l * t, m * t, r * t, m * c);
                if (cell != known)
                {
                    known = cell;
                    float here = beside[8] = _from.Height(cell), across = 0f, along = 0f;
                    rivers[8] = River(cell);
                    lakes[8] = _from.Lake(cell);
                    wet = !float.IsNaN(lakes[8]);
                    int corner = -1;
                    for (int way = 0; way < CubeGrid.Ways; way++)
                    {
                        int next = _from.Next(cell, way);
                        if (next < 0) { corner = way; rivers[way] = 0f; lakes[way] = float.NaN; continue; }
                        beside[way] = _from.Height(next);
                        rivers[way] = River(next);
                        lakes[way] = _from.Lake(next);
                        wet |= !float.IsNaN(lakes[way]);
                    }
                    // Where only three faces meet, the middle of the three stands in for the fourth.
                    if (corner >= 0) beside[corner] = (here + beside[corner + 1 & 7] + beside[corner + 7 & 7]) / 3f;
                    for (int way = 0; way < CubeGrid.Ways; way++)
                    {
                        across += beside[way] * CubeGrid.Across[way];
                        along += beside[way] * CubeGrid.Down[way];
                    }
                    slope = MathF.Sqrt(across * across + along * along) / (6f * (float)_from.Metres);
                }
                float height = beside[8] * weights[8], river = rivers[8] * weights[8];
                for (int way = 0; way < CubeGrid.Ways; way++)
                {
                    height += beside[way] * weights[way];
                    river += rivers[way] * weights[way];
                }
                if (wet) Lakes(row * _size + i, cell, height, beside, lakes, weights);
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
                AddNoise(line, length, _world.Seed + 200 + power * 7919, rough, strength, _rise, row * _size);
            }
        }

        /// Lakes reach as far as their part of what's mixed at a point. They stand at one level, whichever square sees them. Beyond that their shores hold them in, and slope away from them.
        private void Lakes(int point, int cell, float height, ReadOnlySpan<float> beside, ReadOnlySpan<float> lakes, ReadOnlySpan<float> weights)
        {
            float bank = float.MinValue, above = float.MaxValue;
            bool within = false;
            // Two can be close together, with one much higher than the other: the highest first.
            while (true)
            {
                float lake = float.MinValue, part = 0f, top = height;
                for (int way = 0; way < 9; way++) if (lakes[way] < above && lakes[way] > lake) lake = lakes[way];
                if (lake == float.MinValue) break;
                float least = lake - .2f;
                bool closed = true;
                for (int way = 0; way < 9; way++)
                    if (lakes[way] < above && lakes[way] >= least)
                    {
                        part += weights[way];
                        top += (lakes[way] - beside[way]) * weights[way];
                        closed &= Closed(way == 8 ? cell : _from.Next(cell, way));
                    }
                if (part > .2f)
                {
                    within = lake > bank;
                    bank = Math.Max(bank, lake);
                    if (within && closed) Shuts(point);
                    break;
                }
                // The first point past the edge is as high as the lake is, whichever way it's looked at from.
                float metres = (float)_from.Metres, near = part / (.2f - .9f * _metres / metres), low = Math.Min(top, lake - .02f * metres);
                if (part > 0f) bank = Math.Max(bank, low + (lake - low) * Math.Min(near, 1f));
                above = least;
            }
            if (bank == float.MinValue) return;
            if (_stand == null)
                lock (_order)
                    if (_stand == null)
                    {
                        var stand = new float[_rise.Length];
                        Array.Fill(stand, float.MinValue);
                        _bank = new bool[_rise.Length];
                        _stand = stand;
                    }
            (_stand[point], _bank![point]) = (bank, !within);
        }

        private void Rock(int row)
        {
            var line = new Line(_frame, row);
            float[] one = new float[_size], hard = new float[_size];
            Array.Fill(one, 1f);
            foreach (var (length, strength) in new[] { (2600.0, .6f), (900.0, .5f), (260.0, .3f) })
                if (length > _metres * 2.5) AddNoise(line, length, _world.Seed + 131 + (int)length, one, strength, hard, 0);
            for (int i = 0; i < _size; i++) _hard[row * _size + i] = (byte)Math.Clamp(128f + hard[i] * 200f, 0f, 255f);
        }

        /// How much of a river a cell of the bigger land has in it: 0 for none, 1 for a great one.
        private float River(int cell) => _from.Sea(cell) ? 0f : Math.Clamp((MathF.Log10(_from.Flow(cell) + .01f) + 1.3f) * .4f, 0f, 1.2f);

        /// Where a row's points are, in metres from the planet's centre. A planet is so big that eight points at a time are as good as in a straight line.
        private sealed class Line
        {
            public readonly (double X, double Y, double Z)[] At;
            public readonly ((double X, double Y, double Z) Column, (double X, double Y, double Z) Row)[] Turn;

            public Line(PatchFrame frame, double row)
            {
                int parts = frame.Size / 8;
                At = new (double, double, double)[parts + 1];
                Turn = new ((double, double, double), (double, double, double))[parts];
                for (int i = 0; i <= parts; i++) At[i] = frame.Place(i * 8, row);
                for (int i = 0; i < parts; i++) Turn[i] = frame.Turner(i * 8 + 3.5, row);
            }
        }

        /// Smooth noise with features of one length, in metres. It's fixed to the planet, not the square. A planet has too many metres for a float,
        /// so whole features are counted from its centre as integers.
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private void AddNoise(Line line, double length, int seed, float[] by, float strength, float[] to, int start)
        {
            double often = 1 / length;
            V steps = Vector256.Create(0f, 1f, 2f, 3f, 4f, 5f, 6f, 7f) * .125f;
            for (int i = 0; i < _size; i += 8)
            {
                var (a, b) = (line.At[i >> 3], line.At[(i >> 3) + 1]);
                double x = a.X * often, y = a.Y * often, z = a.Z * often, fx = Math.Floor(x), fy = Math.Floor(y), fz = Math.Floor(z);
                V noise = SphereNoise.NoiseFrom(Vector256.Create((int)fx), Vector256.Create((int)fy), Vector256.Create((int)fz),
                    steps * (float)((b.X - a.X) * often) + Vector256.Create((float)(x - fx)), steps * (float)((b.Y - a.Y) * often) + Vector256.Create((float)(y - fy)),
                    steps * (float)((b.Z - a.Z) * often) + Vector256.Create((float)(z - fz)), seed);
                int at = start + i;
                (Vector256.Create(to, at) + noise * Vector256.Create(by, i) * strength).CopyTo(to, at);
            }
        }

        /// How long the bends are that the bigger land's shape is given, and how far they move it, in its points. Any stronger for their length and they'd fold the land over:
        /// places would be there twice, and rivers would run outside their valleys.
        private static readonly (double Length, double Strength)[] Turns = [(6, 1.6), (3, .6), (1.5, .2)];

        /// How far to one side to look, in columns and rows, for what's under each point of a row. The bigger land's valleys can only run eight ways, and this bends them.
        /// It's worked out as a direction through the planet, as faces don't agree on which way is along.
        private (float[] Columns, float[] Rows) Bends(Line line)
        {
            var one = new float[_size];
            Array.Fill(one, 1f);
            float[] x = new float[_size], y = new float[_size], z = new float[_size];
            for (int octave = 0; octave < Turns.Length; octave++)
            {
                double length = _from.Metres * Turns[octave].Length;
                float strength = (float)(_from.Metres * Turns[octave].Strength);
                AddNoise(line, length, _world.Seed + 101 + octave, one, strength, x, 0);
                AddNoise(line, length, _world.Seed + 111 + octave, one, strength, y, 0);
                AddNoise(line, length, _world.Seed + 121 + octave, one, strength, z, 0);
            }
            for (int i = 0; i < _size; i++)
            {
                var (c, r) = line.Turn[i >> 3];
                (x[i], y[i]) = ((float)(x[i] * c.X + y[i] * c.Y + z[i] * c.Z), (float)(x[i] * r.X + y[i] * r.Y + z[i] * r.Z));
            }
            return (x, y);
        }

        /// Bends for a single place, on the square or near it.
        private (double Columns, double Rows) BendAt(double column, double row)
        {
            double x = 0, y = 0, z = 0;
            for (int octave = 0; octave < Turns.Length; octave++)
            {
                double length = _from.Metres * Turns[octave].Length, strength = _from.Metres * Turns[octave].Strength;
                x += Spot(column, row, length, _world.Seed + 101 + octave) * strength;
                y += Spot(column, row, length, _world.Seed + 111 + octave) * strength;
                z += Spot(column, row, length, _world.Seed + 121 + octave) * strength;
            }
            var (c, r) = _frame.Turner(column, row);
            return (x * c.X + y * c.Y + z * c.Z, x * r.X + y * r.Y + z * r.Z);
        }

        private (int Cell, float Right, float Down) Under(int column, int row, float[] columns, float[] rows) => Under(column, row, columns[column], rows[column]);

        private (int Cell, float Right, float Down) Under(int column, int row, double columns, double rows)
        {
            double c = (_frame.Left + column + columns + .5) / _frame.Total, r = (_frame.Top + row + rows + .5) / _frame.Total;
            int face = _frame.Square.Face;
            if (!(c >= 0 && r >= 0 && c < 1 && r < 1))
            {
                // Past the edge of the face, on another.
                var (x, y, z) = CubeGrid.Direction(face, c, r);
                (face, c, r) = CubeGrid.Locate(x, y, z);
            }
            return _from.Find(face, c * _from.Total, r * _from.Total);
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

        /// Whether a place is under one of the bigger land's lakes.
        private bool Stands(int cell) => _stand != null && _rise[cell] < _stand[cell];
        /// The lowest that a place that isn't sea or under a lake can go: above the sea, and high enough to hold back any lake beside it.
        private float Floor(int cell) => _stand == null ? .02f : Math.Max(_stand[cell], .02f);
        private float Surface(int cell) => _stand != null && _stand[cell] > _height[cell] ? _stand[cell] : _height[cell];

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
            int lowest = -1;
            for (int i = 0; i < _size * 4; i++)
            {
                int along = i % _size;
                var (column, row) = (i / _size) switch { 0 => (along, 0), 1 => (along, _size - 1), 2 => (0, along), _ => (_size - 1, along) };
                int cell = row * _size + column;
                if (_sea[cell]) continue;
                if (lowest < 0 || _rise[cell] < _rise[lowest]) lowest = cell;
            }
            // Every river that crosses an edge has a course of its own, the same whichever side it's seen from.
            var gates = new List<(int Cell, bool In)>();
            Lead(gates);
            for (int cell = 0; cell < _led.Length; cell++) if (_led[cell] != PlanetLand.Nowhere) _outlet[cell] = false;
            foreach (var (cell, inward) in gates) if (!inward && _led[cell] == PlanetLand.Nowhere) _outlet[cell] = true;
            // A small stream can come in right where a river leaves, as that's the lowest place. The river still has to leave.
            foreach (var (cell, inward) in gates) if (inward && !_off.ContainsKey(cell)) { _outlet[cell] = false; _streams.Add(cell); }
            bool any = false;
            foreach (bool outlet in _outlet) any |= outlet;
            if (!any && lowest >= 0) _outlet[lowest] = true;
        }

        private int Onward(int cell) => _from.Onward(cell);

        private bool Inside(int parent, out double column, out double row)
        {
            var (x, y, z) = _from.Where(parent);
            var (c, r) = _frame.Find(x, y, z);
            // Where the bends have moved it to: closes in on the place that looks here for what's under it.
            (column, row) = (c, r);
            for (int i = 0; i < 12; i++)
            {
                var (columns, rows) = BendAt(column, row);
                column += (c - columns - column) * .7;
                row += (r - rows - row) * .7;
            }
            return _frame.Holds(column, row);
        }

        // ── water ─────────────────────────────────────────────────────────────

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
            Parallel.For(0, _size, Limit, row => { for (int cell = row * _size, end = cell + _size; cell < end; cell++) _flow[cell] = _sea[cell] ? 0f : RunoffAt(cell) * area; });
            foreach (var (cell, flow) in _in) _flow[cell] += flow;
            foreach (int cell in _full.Keys) _state[cell] = Full;
            Dictionary<int, float> least = Followed();
            for (int i = _land - 1; i >= 0; i--)
            {
                int cell = _order[i];
                if (_state[cell] == Full) _flow[cell] = Math.Clamp(_flow[cell], least[cell], _full[cell] * 1.5f);
                if (_down[cell] == PlanetLand.Nowhere) continue;
                int next = cell + _offsets[_down[cell]];
                if (!_sea[next]) _flow[next] += _flow[cell];
            }
        }

        // ── wear ──────────────────────────────────────────────────────────────

        /// How steep a place can stand: soil and loose stone settle to a slope, but where the rock is hard its thickest beds make cliffs.
        private float Steepest(int cell, float height)
        {
            float hard = _hard[cell] / 255f, soil = (.22f + .42f * hard) * _steeper;
            if (hard > .62f)
            {
                const float thick = 45f;
                float bed = height / thick + hard * 2f;
                bed -= MathF.Floor(bed);
                // A cliff is no higher than the bed it's in, however far apart the points are.
                if (bed > .68f) return Math.Min(Sheer, soil + thick / _metres);
            }
            return soil;
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        public void Wear()
        {
            float spring = Spring / SecondsInYear * .4f;
            for (int i = 0; i < _land; i++)
            {
                int cell = _order[i], way = _down[cell];
                if (Stands(cell))
                {
                    _height[cell] = _rise[cell];
                    _level[cell] = way == PlanetLand.Nowhere ? _stand![cell] : Math.Max(_stand![cell], _level[cell + _offsets[way]] + 1e-5f);
                    continue;
                }
                if (way == PlanetLand.Nowhere) { _level[cell] = _height[cell] = Math.Min(_height[cell], _rise[cell]); continue; }
                float lowest = Floor(cell);
                int next = cell + _offsets[way];
                float below = _level[next], metres = (way & 1) == 0 ? _metres : _metres * 1.4142f;
                if (_held[cell])
                {
                    // Where the ground beside a river has worn lower, the river goes down with it, or it would be left standing on a wall.
                    float bed = Math.Max(_rise[cell], lowest), most = Steepest(cell, bed) * _metres;
                    for (int w = 0; w < CubeGrid.Ways; w++)
                        if (Next(cell, w) is var n && n >= 0 && _level[n] is var its && its < bed) bed = Math.Min(bed, its + most * ((w & 1) == 0 ? 1f : 1.4142f));
                    _height[cell] = Math.Max(Math.Max(bed, lowest), Math.Min(below + 1e-4f, _rise[cell]));
                    _level[cell] = Math.Max(_height[cell], below + 1e-5f);
                    continue;
                }
                if (_height[cell] <= below)
                {
                    _level[cell] = below + 1e-5f;
                    _height[cell] += (below - _height[cell]) * .1f;
                    continue;
                }
                float bite = Bite * 1000f * MathF.Sqrt(Math.Max(_flow[cell] - spring, 0f)) / metres;
                float height = (_rise[cell] + bite * below) / (1f + bite);
                if (_cut[cell]) height = Math.Min(height, _height[cell]);
                // No steeper than it can stand, against any lower ground next to it.
                // A little different everywhere, or slopes come out as flat as cut stone.
                uint chance = (uint)cell * 2654435761u;
                chance = (chance ^ chance >> 15) * 0x2c1b3c6du;
                float limit = Steepest(cell, height) * _metres * (.55f + (chance >> 24) * .0035f);
                bool inside = Inner(cell);
                for (int w = 0; w < CubeGrid.Ways; w++)
                    if ((inside ? cell + _offsets[w] : Next(cell, w)) is var n && n >= 0 && _level[n] is var its && its < height) height = Math.Min(height, its + limit * ((w & 1) == 0 ? 1f : 1.4142f));
                _height[cell] = _level[cell] = Math.Max(Math.Max(height, lowest), below + 1e-4f);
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
                        if (_sea[cell] || _held[cell] || Stands(cell) || _flow[cell] > spring) continue;
                        float h = before[cell], l = before[cell - 1], r = before[cell + 1], u = before[cell - _size], d = before[cell + _size];
                        float steep = Math.Max(MathF.Abs(r - l), MathF.Abs(d - u)) / (2f * _metres);
                        h += ((l + r + u + d) * .25f - h) * (steep < .8f ? .7f : .15f);
                        _height[cell] = _stand == null ? h : Math.Max(h, _stand[cell]);
                    }
                });
            }
        }

        /// Whether a hollow between small hills stays a lake: a few do, here and there. The rest have been drained, as what runs out of a lake cuts down through whatever holds it in.
        private bool Undrained(int cell) => Spot(cell & (_size - 1), cell / _size, _from.Metres * 10, _world.Seed + 171) > .42f;

        /// Cuts ways out of the hollows that aren't lakes in the bigger land, along the way that water runs over from them. Without this, land that's nearly
        /// flat would be a third lakes, as the small hills on it are steeper than it is. The square's edges can't be cut through, so some beside them stay.
        public bool Overflow()
        {
            bool any = false;
            var seen = new bool[_height.Length];
            var open = new bool[_height.Length];
            var hollow = new List<int>();
            var way = new List<int>();
            var ice = new IceTop(_from);
            // From the lowest up, so that whatever they run into has been opened already.
            for (int i = 0; i < _land; i++)
            {
                int first = _order[i];
                if (seen[first] || _level[first] <= _height[first] + .4f) continue;
                hollow.Clear();
                hollow.Add(first);
                seen[first] = true;
                int deepest = first;
                bool known = false;
                for (int k = 0; k < hollow.Count; k++)
                {
                    int cell = hollow[k];
                    known |= Stands(cell);
                    if (_height[cell] < _height[deepest] || _height[cell] == _height[deepest] && cell < deepest) deepest = cell;
                    for (int side = 0; side < CubeGrid.Ways; side++)
                        if (Next(cell, side) is var n && n >= 0 && !seen[n] && !_sea[n] && _level[n] > _height[n] + .4f) { seen[n] = true; hollow.Add(n); }
                }
                if (known || Undrained(deepest) || Buried(deepest, ice)) continue;

                // As far as somewhere lower, or somewhere that has to stay as it is.
                way.Clear();
                float to = float.NaN, top = float.MinValue;
                for (int cell = deepest; float.IsNaN(to) && _down[cell] != PlanetLand.Nowhere;)
                {
                    cell += _offsets[_down[cell]];
                    float its = _sea[cell] ? 0f : open[cell] ? _height[cell] : _level[cell];
                    if (_sea[cell] || _held[cell] || Stands(cell) || Shut(cell) || OnEdge(cell) || its < _height[deepest]) to = its;
                    else { way.Add(cell); top = Math.Max(top, _height[cell]); }
                }
                if (float.IsNaN(to) || way.Count == 0) continue;
                if (top - _height[deepest] > Gorge)
                {
                    Shuts(deepest);
                    any = true;
                    continue;
                }
                float from = Math.Max(_height[deepest], to + way.Count * _metres * 1e-5f), fall = (from - to) / (way.Count + 1);
                if (from > _level[deepest] - .2f) continue;
                for (int k = 0; k < way.Count; k++)
                    if (Math.Max(from - fall * (k + 1), Floor(way[k])) is var bed && bed < _height[way[k]]) { _height[way[k]] = bed; _cut[way[k]] = true; }
                foreach (int cell in hollow) open[cell] = true;
                any = true;
            }
            return any;
        }

        /// Hollows on the edge can't be filled, as the square over the edge wouldn't know how high. So the trickles that run into them sink there,
        /// unless a stream comes in: see Breach.
        public void Drain()
        {
            foreach (var (from, to, step) in Hollows())
            {
                bool stream = false;
                for (int cell = from; cell != to + step; cell += step) stream |= _streams.Contains(cell) || _led[cell] != PlanetLand.Nowhere;
                if (stream) continue;
                for (int cell = from; cell != to + step; cell += step) if (Lowest(cell, step)) Sink(cell);
            }
        }

        /// The stretches of the edges where water would stand, but not in a lake: their first and last points, and how far it is from one to the next.
        private List<(int From, int To, int Step)> Hollows()
        {
            float least = _metres * .002f + .02f;
            var hollows = new List<(int, int, int)>();
            foreach (var (start, step) in new[] { (0, 1), ((_size - 1) * _size, 1), (0, _size), (_size - 1, _size) })
            {
                int from = -1;
                for (int i = 0; i <= _size; i++)
                {
                    int cell = start + i * step;
                    if (i < _size && !_sea[cell] && !Stands(cell) && _level[cell] > _height[cell] + least) { if (from < 0) from = cell; continue; }
                    if (from >= 0) hollows.Add((from, cell - step, step));
                    from = -1;
                }
            }
            return hollows;
        }

        private bool Lowest(int cell, int step)
        {
            int along = step == 1 ? cell & (_size - 1) : cell / _size;
            return (along == 0 || _height[cell - step] > _height[cell]) && (along == _size - 1 || _height[cell + step] >= _height[cell]);
        }

        private void Sink(int cell)
        {
            _outlet[cell] = true;
            _sunk.Add(cell);
        }

        /// Only trickles may sink. If a real stream has come of one, it has to find a way to where the bigger land has rivers cross: the square over the edge doesn't know of it.
        public void Rescue()
        {
            // What's cut for one can bring more water to another.
            for (int round = 0; round < 4 && Raise(); round++)
            {
                Route();
                Through();
                Route();
                Collect();
            }
            // A pool on the edge would stop at it. What still can't get out has to sink, unless it's part of a lake or a river, which would run off into it.
            bool any = false;
            foreach (var (from, to, step) in Hollows())
                for (int cell = from; cell != to + step; cell += step)
                    if (Lowest(cell, step) && !Backed(cell)) { Sink(cell); any = true; }
            if (!any) return;
            Route();
            Collect();
        }

        /// Whether the pool that a place is in is one with a river or one of the bigger land's lakes.
        private bool Backed(int cell)
        {
            var pool = new List<int> { cell };
            var seen = new HashSet<int> { cell };
            for (int i = 0; i < pool.Count; i++)
            {
                if (_led[pool[i]] != PlanetLand.Nowhere || Stands(pool[i])) return true;
                for (int way = 0; way < CubeGrid.Ways; way++)
                    if (Next(pool[i], way) is var n && n >= 0 && !_sea[n] && _level[n] > _height[n] && seen.Add(n)) pool.Add(n);
            }
            return false;
        }

        /// Finds the streams that sink, and has them stop doing so. Whether there were any.
        public bool Raise()
        {
            int[] streams = [.. _sunk.Where(cell => _flow[cell] > Trickle && !_low.Contains(cell)).Order()];
            foreach (int cell in streams)
            {
                _sunk.Remove(cell);
                _outlet[cell] = false;
                _streams.Add(cell);
            }
            return streams.Length > 0;
        }

        private bool Through()
        {
            bool any = false;
            foreach (var (from, to, step) in Hollows())
            {
                for (int cell = from; cell != to + step; cell += step)
                    if (Lowest(cell, step))
                    {
                        any = true;
                        // Rivers always get through.
                        bool river = _led[cell] != PlanetLand.Nowhere;
                        float most = river ? float.MaxValue : _streams.Contains(cell) ? _metres * .3f + 3f : _metres * .1f + 1f;
                        if (!Cut(cell, _height[cell], most, river ? 400_000 : 20_000) && !river) { Sink(cell); _low.Add(cell); }
                    }
            }
            return any;
        }

        /// Cuts ways out for the streams that come in at hollows on the edge, and for lakes that would stand higher than they do in the bigger land.
        public bool Breach()
        {
            bool any = Through();
            var seen = new bool[_height.Length];
            var lake = new List<int>();
            for (int start = 0; start < _height.Length && _stand != null; start++)
            {
                int first = start;
                if (seen[first] || _sea[first] || !Stands(first)) continue;
                seen[first] = true;
                lake.Clear();
                lake.Add(first);
                for (int k = 0; k < lake.Count; k++)
                    for (int way = 0; way < CubeGrid.Ways; way++)
                        if (Next(lake[k], way) is var n && n >= 0 && !seen[n] && !_sea[n] && Stands(n))
                        {
                            seen[n] = true;
                            lake.Add(n);
                            if (Before(n, first)) first = n;
                        }
                // The lowest is where it runs out.
                if (_level[first] <= _stand![first] + .05f) continue;
                any = true;
                if (!Cut(first, _stand[first], Gorge, 400_000)) foreach (int cell in lake) if (_led[cell] == PlanetLand.Nowhere && !_off.ContainsKey(cell)) Shuts(cell);
            }
            return any;
        }

        /// Cuts the easiest way out for water from a place, to somewhere lower, if it needn't be cut deeper than it may be, looking at no more than so many places. The edges stay as they are.
        private bool Cut(int start, float height, float most, int far)
        {
            var from = new Dictionary<int, int>();
            var costs = new Dictionary<int, float> { [start] = 0f };
            var queue = new PriorityQueue<int, float>();
            queue.Enqueue(start, 0f);
            int end = -1;
            var done = new HashSet<int>();
            while (end < 0 && done.Count < far && queue.TryDequeue(out int cell, out _))
            {
                if (!done.Add(cell)) continue;
                for (int side = 0; side < CubeGrid.Ways; side++)
                {
                    int next = Next(cell, side);
                    if (next < 0 || done.Contains(next)) continue;
                    // Water that comes to a river goes the river's way: cut straight across, it would only stand behind it.
                    if (_led[cell] != PlanetLand.Nowhere && _led[cell] != side) continue;
                    // Lower ground in the same hollow is no way out: water has to get past what holds it in.
                    bool lower = _sea[next] || _level[next] < height;
                    if (!lower && (OnEdge(next) || _height[next] > height + most)) continue;
                    float cost = costs[cell] + (Math.Max(_height[next] - height, 0f) + _metres * .02f) * ((side & 1) == 0 ? 1f : 1.4142f);
                    if (costs.TryGetValue(next, out float known) && known <= cost) continue;
                    (costs[next], from[next]) = (cost, cell);
                    if (lower) { end = next; break; }
                    queue.Enqueue(next, cost);
                }
            }
            if (end < 0) return false;
            var way = new List<int>();
            for (int cell = from[end]; cell != start; cell = from[cell]) way.Add(cell);
            way.Reverse();
            foreach (int cell in way)
            {
                height -= _metres * 1e-5f;
                if (Stands(cell)) continue;
                _height[cell] = Math.Min(_height[cell], Math.Max(height, Floor(cell)));
                for (int side = 0; side < CubeGrid.Ways; side++)
                    if (Next(cell, side) is var n && n >= 0 && !OnEdge(n) && !_sea[n] && !Stands(n)) _height[n] = Math.Min(_height[n], Math.Max(Math.Max(height, .02f) + _metres * .5f, Floor(n)));
            }
            return true;
        }

        private bool OnEdge(int cell) => (cell & (_size - 1)) is var column && (column == 0 || column == _size - 1 || cell < _size || cell >= _height.Length - _size);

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
                bool known = false;
                foreach (int cell in pond) known |= Stands(cell);
                if (!known && (pond.Count < smallest || deepest < 1f)) foreach (int cell in pond) _height[cell] = _level[cell];
            }
        }

        // ── the result ────────────────────────────────────────────────────────

        /// Has lakes stand level. To find the way that water runs out of one, it's been taken to stand a little higher at each point than at the next, and along a river's course more so
        /// than beside it. In the next square made from this one, that would be a higher lake in the middle of the other, with ground built up on both sides to hold it.
        private void Even(bool[] lakes)
        {
            const float most = .5f;         // metres
            // The bigger land's lakes are one wherever they reach, and any others where they're about as high.
            bool Same(int one, int two) => MathF.Abs(_level[one] - _level[two]) < most || Stands(one) && Stands(two) && MathF.Abs(_stand![one] - _stand[two]) < most;
            var seen = new bool[lakes.Length];
            var lake = new List<int>();
            for (int start = 0; start < lakes.Length; start++)
            {
                if (!lakes[start] || seen[start]) continue;
                seen[start] = true;
                lake.Clear();
                lake.Add(start);
                float lowest = float.MaxValue, stands = float.MaxValue;
                for (int k = 0; k < lake.Count; k++)
                {
                    int cell = lake[k];
                    lowest = Math.Min(lowest, _level[cell]);
                    if (Stands(cell)) stands = Math.Min(stands, _stand![cell]);
                    for (int way = 0; way < CubeGrid.Ways; way++)
                        if (Next(cell, way) is var n && n >= 0 && lakes[n] && !seen[n] && Same(n, cell))
                        {
                            seen[n] = true;
                            lake.Add(n);
                        }
                }
                // Where it runs out it's no higher than it should be, unless it couldn't get out there.
                if (stands != float.MaxValue && lowest < stands + most) lowest = stands;
                foreach (int cell in lake) if (Stands(cell) || _level[cell] < lowest + most) _level[cell] = lowest;
            }
        }

        public LandPatch Finish()
        {
            int count = _height.Length;
            var uncut = (float[])_height.Clone();
            var lakes = new bool[count];
            for (int cell = 0; cell < count; cell++) lakes[cell] = Lake(cell);
            Even(lakes);
            float[] water = Beds();
            Slope(water, lakes, uncut);
            Boulders(water, lakes);
            float[] cover = water;
            var flow = new byte[count];
            var ground = new GroundType[count];
            Parallel.For(0, _size, Limit, row =>
            {
                var (columns, rows) = Bends(new Line(_frame, row));
                var tops = new IceTop(_from);
                for (int column = 0; column < _size; column++)
                {
                    int cell = row * _size + column;
                    flow[cell] = _sea[cell] ? (byte)0 : PlanetLand.FlowToByte(_flow[cell]);
                    // The bigger land's kinds of ground, with borders that wander by as much as its points are apart.
                    var (parent, right, down) = Under(column, row, columns, rows);
                    float ice = tops.At(parent, right, down) - _height[cell];
                    uint chance = (uint)cell * 2654435761u;
                    chance = (chance ^ chance >> 15) * 0x2c1b3c6du;
                    float a = right + ((chance >> 24) / 255f - .5f) * .5f + Wander(cell, 1), b = down + ((chance >> 16 & 255) / 255f - .5f) * .5f + Wander(cell, 2);
                    int side = MathF.Abs(a) > MathF.Abs(b) ? a > .5f ? 0 : a < -.5f ? 4 : -1 : b > .5f ? 2 : b < -.5f ? 6 : -1;
                    if (side >= 0 && _from.Next(parent, side) is var beside && beside >= 0) parent = beside;
                    GroundType kind = _from.Ground(parent);

                    if (_sea[cell]) { cover[cell] = -_height[cell]; ground[cell] = kind == GroundType.Ice ? kind : GroundType.Water; continue; }
                    if (ice > .5f) { cover[cell] = ice; ground[cell] = GroundType.Ice; continue; }
                    if (lakes[cell]) { cover[cell] = Math.Max(_level[cell] - _height[cell], .1f); ground[cell] = Freezes(cell) ? GroundType.Ice : GroundType.Water; continue; }
                    float wet = water[cell];
                    if (wet > .02f) { ground[cell] = GroundType.Water; continue; }
                    cover[cell] = 0f;
                    float l = _height[column > 0 ? cell - 1 : cell], r = _height[column < _size - 1 ? cell + 1 : cell], u = _height[row > 0 ? cell - _size : cell], d = _height[row < _size - 1 ? cell + _size : cell];
                    float steep = MathF.Sqrt((r - l) * (r - l) + (d - u) * (d - u)) / (2f * _metres);
                    if (kind == GroundType.Water) kind = GroundType.Soil;
                    // On a dry world's past it's the frost that's there now.
                    else if (kind == GroundType.Ice && !_world.Past) kind = GroundType.Snow;
                    if (wet == Boulder || steep > .95f) kind = GroundType.Rock;
                    else if (wet == Sand) kind = GroundType.Sand;
                    else if (_height[cell] < 2.5f && _metres < 100f && kind != GroundType.Snow) kind = GroundType.Sand;       // a beach
                    ground[cell] = kind;
                }
            });
            // Where water leaves, it goes on to the next square.
            for (int i = 0; i < _land; i++)
            {
                int cell = _order[i], column = cell & (_size - 1), row = cell / _size;
                if (_down[cell] == PlanetLand.Nowhere && !_sunk.Contains(cell) && !Shut(cell)) _down[cell] = _off.TryGetValue(cell, out byte way) ? way : (byte)(column == 0 ? 4 : column == _size - 1 ? 0 : row == 0 ? 6 : 2);
            }
            return new LandPatch(_frame, _height, cover, flow, _down, ground, _sea, uncut);
        }

        /// From about -½ to ½, by where the ground has been worn: borders between kinds of ground follow the shape of the land.
        private float Wander(int cell, int salt) => MathF.Sin((_rise[cell] - _height[cell]) * .35f + _height[cell] * .05f * salt) * .35f;
    }
}
