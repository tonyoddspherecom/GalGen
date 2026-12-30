using System.Runtime.CompilerServices;
using UniverseGen.Models;

namespace UniverseGen.Generation;

/// <summary>
/// Makes the land of a whole planet with real rivers. It starts from the same heights as <see cref="WorldGenerator"/>, so
/// it's the same planet, and then:
///
/// 1. finds which way water runs from everywhere, over the lips of basins and on until it reaches the sea;
/// 2. adds up the rain, to see how much runs through each place;
/// 3. wears the land down where the most water runs, against its slow rise: that makes valleys, with ridges between them;
/// 4. goes back to 1, as the water now runs differently.
///
/// That's done on a coarse globe first, then on finer and finer ones, so great rivers are settled before small ones join them.
/// Last come glaciers, deltas, lakes and ice sheets.
/// </summary>
public sealed class LandGenerator
{
    /// <summary>Whether water runs on a planet: without seas there's nowhere for it to come from.</summary>
    public static bool HasRivers(StarSystemBody planet) =>
        planet.Type is not (BodyType.AsteroidBelt or BodyType.GasGiant or BodyType.IceGiant) && new WorldGenerator.World(planet).Sea == SeaType.Water;

    /// <param name="size">Cells along each side of the cube's six faces: a power of two, at least 64.</param>
    /// <param name="passes">How many times to wear the land down at each size.</param>
    /// <param name="threads">How many processors to use, where there's a use for more than one.</param>
    /// <param name="progress">Told how much is done, from 0 to 1.</param>
    /// <returns>Null for a planet without rivers.</returns>
    public PlanetLand? Generate(StarSystemBody planet, int size, int passes = 5, int threads = 1, IProgress<float>? progress = null, CancellationToken cancellationToken = default)
    {
        if (size < 64 || !int.IsPow2(size)) throw new ArgumentOutOfRangeException(nameof(size), "Must be a power of two, and at least 64.");
        ArgumentOutOfRangeException.ThrowIfLessThan(passes, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(threads, 1);
        return HasRivers(planet) ? Make(new WorldGenerator.World(planet), size, passes, threads, progress, cancellationToken) : null;
    }

    internal static PlanetLand Make(WorldGenerator.World world, int size, int passes, int threads, IProgress<float>? progress, CancellationToken cancellationToken)
    {
        // Each size is four times the work of the one before.
        double done = 0, total = 0;
        for (int s = size; s >= 64; s /= 2) total += (double)s * s * (passes + 3);
        total += (double)size * size * 8;
        void Did(int s, double steps) { cancellationToken.ThrowIfCancellationRequested(); progress?.Report((float)Math.Min((done += (double)s * s * steps) / total, 1)); }

        Work? work = null;
        for (int s = 64; s <= size; s *= 2)
        {
            work = new Work(world, new CubeGrid(s), threads, work);
            Did(s, 3);
            for (int pass = 0; pass < passes; pass++)
            {
                work.Route();
                work.Collect();
                work.Wear();
                Did(s, 1);
            }
        }
        work!.Route();
        work.FillPonds();
        work.Collect();
        work.Glaciers();
        work.Drown();
        Did(size, 2);
        work.Deltas();
        work.Route();
        work.Collect();
        Did(size, 2);
        PlanetLand land = work.Finish();
        Did(size, 4);
        return land;
    }

    /// How hard rivers wear at the land against its rise: how far upstream, in km, a river of 1 m³/s feels a drop.
    internal const float Bite = 5f;
    /// Metres of rain a year, less what goes straight back into the air, for how wet a place is from 0 to 1.
    internal static float RunoffOf(float rain) => rain * rain * 3.6f;
    /// How many metres of water a lake loses to the air in a year, by how many kelvin it is there and how wet, from 0 to 1.
    internal static float Dries(float heat, float rain) => 1.7f * Math.Clamp((heat - 268f) / 32f, .03f, 1.5f) * (1f - .6f * rain);

    /// The planet at one size.
    private sealed class Work
    {
        private const int None = -1;
        /// Metres a year that dry off open water, in the warmth of the Earth's tropics.
        private const float SecondsInYear = 3.156e7f;
        /// The steepest slopes hold at this: metres up for each metre along.
        private const float Steepest = .35f;

        private readonly WorldGenerator.World _world;
        private readonly CubeGrid _grid;
        private readonly int _threads;
        private readonly float _km;             // across a cell
        private readonly float[] _rise;         // where the land would be if nothing wore it down, in metres
        private readonly byte[] _mountain, _edge, _rain;
        private readonly float[] _height;       // where it is
        private readonly float[] _level;        // the height of the water there, or of the ground if it's dry
        private readonly bool[] _sea;
        private readonly byte[] _down;          // the way water runs on
        private int[] _order = [];              // land, so that everywhere comes after where its water goes
        private int _land;                      // how much of _order is in use
        private readonly float[] _flow;         // m³/s

        /// <param name="coarser">The same planet at half the size, already worn, or null for the first.</param>
        public Work(WorldGenerator.World world, CubeGrid grid, int threads, Work? coarser)
        {
            (_world, _grid, _threads) = (world, grid, threads);
            int count = grid.Count, size = grid.Size;
            _km = world.RadiusKm * MathF.Sqrt(4f * MathF.PI / count);
            _rise = new float[count];
            _mountain = new byte[count];
            _edge = new byte[count];
            _rain = new byte[count];
            _sea = new bool[count];
            _down = new byte[count];
            _flow = new float[count];
            _level = new float[count];
            Parallel.For(0, PlanetSurface.Faces * size, Limit, row => _world.Row(_grid, row, _rise, _mountain, _edge, _rain));
            FindSea(_rise);

            if (coarser == null) _height = (float[])_rise.Clone();
            else
            {
                // What the coarser one wore away is worn away here too, and the detail it couldn't show is added.
                _height = new float[count];
                // Bent a little each time, as the coarser one's valleys can only run eight ways, and would show as long straight lines.
                Parallel.For(0, PlanetSurface.Faces * size, Limit, row =>
                {
                    var from = new int[size];
                    _world.Bent(_grid, row, coarser._km / _world.RadiusKm, from);
                    for (int i = 0, cell = row * size; i < size; i++, cell++)
                        _height[cell] = _sea[cell] ? _rise[cell] : Math.Max(_rise[cell] - coarser.Worn(from[i], size), .1f);
                });
            }
        }

        private ParallelOptions Limit => new() { MaxDegreeOfParallelism = _threads };

        /// How much this one wore away at a cell of one twice the size, smoothly between its own cells.
        private float Worn(int fine, int fineSize)
        {
            int column = fine & (fineSize - 1), row = fine / fineSize & (fineSize - 1), face = fine / fineSize / fineSize;
            int cell = _grid.Index(face, column / 2, row / 2);
            // Ways 0, 2, 4 and 6 are right, down, left and up, and the odd ones are the diagonals between.
            int across = (column & 1) == 1 ? 0 : 4, down = (row & 1) == 1 ? 2 : 6;
            int diagonal = (across, down) switch { (0, 2) => 1, (4, 2) => 3, (4, 6) => 5, _ => 7 };
            float Of(int c) => c == None || _sea[c] ? 0f : _rise[c] - _height[c];
            float here = Of(cell);
            int corner = _grid.Next(cell, diagonal);
            return here * .5625f + (Of(_grid.Next(cell, across)) + Of(_grid.Next(cell, down))) * .1875f + (corner == None ? here : Of(corner)) * .0625f;
        }

        /// Sea is what's below sea level, except in small hollows cut off from the rest: those can hold lakes.
        private void FindSea(float[] heights)
        {
            var seen = new bool[heights.Length];
            var queue = new List<int>();
            int smallest = Math.Max(heights.Length / 8000, 4);
            Array.Clear(_sea);
            for (int start = 0; start < heights.Length; start++)
            {
                if (seen[start] || heights[start] >= 0f) continue;
                queue.Clear();
                queue.Add(start);
                seen[start] = true;
                for (int i = 0; i < queue.Count; i++)
                    for (int way = 0; way < CubeGrid.Ways; way += 2)
                    {
                        int next = _grid.Next(queue[i], way);
                        if (seen[next] || heights[next] >= 0f) continue;
                        seen[next] = true;
                        queue.Add(next);
                    }
                if (queue.Count >= smallest) foreach (int cell in queue) _sea[cell] = true;
            }
        }

        // ── water ─────────────────────────────────────────────────────────────

        /// <summary>
        /// Finds which way water runs from everywhere. Works inland from the sea, always from the lowest place reached so far, so
        /// a basin is reached over the lowest part of its rim; everything lower than that inside it is under water,
        /// up to the rim's height.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        public void Route()
        {
            var heap = new Heap(1 << 16);
            var reached = new bool[_height.Length];
            var settled = new bool[_height.Length];
            Array.Fill(_down, PlanetLand.Nowhere);
            int land = 0;
            foreach (bool sea in _sea) if (!sea) land++;
            if (_order.Length < land) _order = new int[land];
            for (int cell = 0; cell < _height.Length; cell++)
            {
                if (_sea[cell]) { _level[cell] = 0f; reached[cell] = settled[cell] = true; continue; }
                for (int way = 0; way < CubeGrid.Ways; way++)
                {
                    int next = _grid.Next(cell, way);
                    if (next == None || !_sea[next]) continue;
                    _level[cell] = Math.Max(_height[cell], .01f);
                    reached[cell] = true;
                    heap.Push(_level[cell], cell);
                    break;
                }
            }
            _land = 0;
            while (heap.Count > 0)
            {
                int cell = heap.Pop();
                float level = _level[cell], steepest = -1f;
                settled[cell] = true;
                _order[_land++] = cell;
                for (int way = 0; way < CubeGrid.Ways; way++)
                {
                    int next = _grid.Next(cell, way);
                    if (next == None) continue;
                    if (settled[next])
                    {
                        // Not quite always the steepest way, as there are only eight to choose from: rivers would run dead straight.
                        uint chance = ((uint)cell * 8u + (uint)way) * 2654435761u;
                        chance = (chance ^ chance >> 15) * 0x2c1b3c6du;
                        float drop = (level - _level[next]) * ((way & 1) == 0 ? 1f : .7071f) * (.6f + (chance >> 24) * .0031f);
                        if (drop > steepest) (steepest, _down[cell]) = (drop, (byte)way);
                    }
                    else if (!reached[next])
                    {
                        reached[next] = true;
                        // Over still water, a little uphill all the way, by an uneven amount so that paths across it wander.
                        uint chance = (uint)next * 2654435761u;
                        _level[next] = Math.Max(_height[next], level + .002f + (chance >> 24) * .00004f);
                        heap.Push(_level[next], next);
                    }
                }
            }
            for (int i = 0; i < _land; i++) Join(_order[i]);
        }

        /// Has a river that would cross another join it instead. One can run aslant between two cells and another aslant the other way between them, and each
        /// would carry on by itself. The one that's going to the higher cell goes to the lower one with the other.
        private void Join(int one)
        {
            int way = _down[one];
            if ((way & 1) == 0) return;
            int to = _grid.Next(one, way), before = _grid.Next(one, way - 1), after = _grid.Next(one, way + 1 & 7);
            foreach (var (two, other) in ((int, int)[])[(before, after), (after, before)])
            {
                if (two == None || other == None || _sea[two] || _grid.Next(two, _down[two]) != other) continue;
                if (_level[to] <= _level[other] && _level[to] < _level[two]) _down[two] = Toward(two, to);
                else if (_level[other] < _level[one]) _down[one] = Toward(one, other);
                return;
            }
        }

        private byte Toward(int cell, int next)
        {
            byte way = 0;
            while (_grid.Next(cell, way) != next) way++;
            return way;
        }

        /// Whether a cell has a lake on it.
        private bool Lake(int cell) => !_sea[cell] && _level[cell] > _height[cell] + 3f;

        /// Adds up the rain that runs through each place, less what dries off lakes on the way.
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        public void Collect()
        {
            float cellSize = _world.RadiusKm * _world.RadiusKm * 1e6f / SecondsInYear;
            for (int i = 0; i < _land; i++) _flow[_order[i]] = 0f;
            for (int i = _land - 1; i >= 0; i--)
            {
                int cell = _order[i];
                float area = _grid.Area(cell) * cellSize, rain = _rain[cell] / 255f;
                float flow = _flow[cell] + RunoffOf(rain) * area;
                if (Lake(cell)) flow = Math.Max(flow - Dries(cell) * area, 0f);
                _flow[cell] = flow;
                int next = _grid.Next(cell, _down[cell]);
                if (!_sea[next]) _flow[next] += flow;
            }
        }

        private float Dries(int cell)
        {
            float heat = _world.Heat(_grid.Direction(cell).Y, Math.Max(_level[cell], 0f));
            return LandGenerator.Dries(heat, _rain[cell] / 255f);
        }

        /// Fills hollows too small to matter with mud: a few cells of water each would be all over the place, and most such lakes don't last.
        public void FillPonds()
        {
            const float smallest = 900f;        // km²
            var seen = new bool[_height.Length];
            var pond = new List<int>();
            for (int i = 0; i < _land; i++)
            {
                if (seen[_order[i]] || _level[_order[i]] <= _height[_order[i]]) continue;
                pond.Clear();
                pond.Add(_order[i]);
                seen[_order[i]] = true;
                for (int k = 0; k < pond.Count; k++)
                    for (int way = 0; way < CubeGrid.Ways; way++)
                        if (_grid.Next(pond[k], way) is var n && n != None && !seen[n] && !_sea[n] && _level[n] > _height[n]) { seen[n] = true; pond.Add(n); }
                if (pond.Count * _km * _km < smallest) foreach (int cell in pond) _height[cell] = _level[cell];
            }
        }

        // ── wear ──────────────────────────────────────────────────────────────

        /// <summary>
        /// Wears the land down to where its rise and its rivers balance. The more water, the further upstream a drop is felt, so great
        /// rivers run almost level a long way inland, and small ones fall steeply from the ridges.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        public void Wear()
        {
            for (int i = 0; i < _land; i++)
            {
                int cell = _order[i], way = _down[cell], next = _grid.Next(cell, way);
                float below = _level[next], km = (way & 1) == 0 ? _km : _km * 1.4142f;
                if (_height[cell] <= below)
                {
                    // Under a lake, which slowly fills with mud.
                    _level[cell] = below + .001f;
                    _height[cell] += (below - _height[cell]) * .06f;
                    continue;
                }
                float bite = Bite * MathF.Sqrt(_flow[cell]) / km;
                float height = (_rise[cell] + bite * below) / (1f + bite);
                height = Math.Min(height, below + Steepest * km * 1000f);
                _height[cell] = _level[cell] = Math.Max(height, below + .01f);
            }
        }

        // ── ice ───────────────────────────────────────────────────────────────

        /// <summary>
        /// Digs out the valleys that glaciers filled in the last ice age, when it was some way colder: deep, wide and flat-floored.
        /// By the sea they're dug below it, and it comes in: those are fjords. Inland, they're left holding long lakes.
        /// </summary>
        public void Glaciers()
        {
            const float colder = 9f;
            var dug = new float[_height.Length];
            int reach = Math.Clamp((int)MathF.Round(7f / _km), 0, 4);
            var ring = new List<int>();
            var next = new List<int>();
            for (int i = 0; i < _land; i++)
            {
                int cell = _order[i];
                // Ice only cuts deep where there's a slope to pull it down.
                if (_flow[cell] < 25f || Lake(cell) || _world.Heat(_grid.Direction(cell).Y, _rise[cell]) > _world.Freezing + colder) continue;
                float around = 0f;
                for (int way = 0; way < CubeGrid.Ways; way++)
                    if (_grid.Next(cell, way) is var n && n != None) around = Math.Max(around, _height[n] - _height[cell]);
                float depth = Math.Min(Math.Min(MathF.Sqrt(_flow[cell]) * 22f, 700f), around * .8f);
                if (depth < 30f) continue;
                dug[cell] = Math.Max(dug[cell], depth);
                ring.Clear();
                ring.Add(cell);
                for (int step = 1; step <= reach; step++)
                {
                    float share = 1f - (float)(step * step) / ((reach + 1) * (reach + 1));
                    next.Clear();
                    foreach (int c in ring)
                        for (int way = 0; way < CubeGrid.Ways; way += 2)
                            if (_grid.Next(c, way) is var n && !_sea[n] && dug[n] < depth * share) { dug[n] = depth * share; next.Add(n); }
                    ring.Clear();
                    ring.AddRange(next);
                }
            }
            for (int cell = 0; cell < dug.Length; cell++) if (dug[cell] > 0f) _height[cell] -= dug[cell];
            // What was dug below sea level, and can be reached from the sea, is sea now.
            var queue = new Queue<int>();
            for (int cell = 0; cell < _sea.Length; cell++) if (_sea[cell]) queue.Enqueue(cell);
            while (queue.TryDequeue(out int cell))
                for (int way = 0; way < CubeGrid.Ways; way += 2)
                    if (_grid.Next(cell, way) is var n && !_sea[n] && dug[n] > 0f && _height[n] < -5f) { _sea[n] = true; queue.Enqueue(n); }
        }

        /// Lets the sea into the lowest valleys: it has risen since the rivers wore them, with the melting of the ice.
        public void Drown()
        {
            const float risen = 40f;
            int furthest = Math.Clamp((int)(90f / _km), 1, 60);
            var reached = new List<int>();
            for (int cell = 0; cell < _sea.Length; cell++) if (_sea[cell]) reached.Add(cell);
            var next = new List<int>();
            for (int step = 0; step < furthest && reached.Count > 0; step++)
            {
                next.Clear();
                foreach (int cell in reached)
                    for (int way = 0; way < CubeGrid.Ways; way += 2)
                    {
                        int n = _grid.Next(cell, way);
                        // Great rivers bring enough mud to have filled theirs again; the rest are shallower further in.
                        if (_sea[n] || _flow[n] > 1500f || _height[n] > risen * (1f - (float)step / furthest)) continue;
                        _sea[n] = true;
                        _height[n] = Math.Min(_height[n] - risen, -2f);
                        next.Add(n);
                    }
                (reached, next) = (next, reached);
            }
        }

        // ── deltas ────────────────────────────────────────────────────────────

        /// Builds out the coast where great rivers drop their mud, over whatever sea is shallow enough to fill.
        public void Deltas()
        {
            var mouths = new List<int>();
            for (int i = 0; i < _land; i++)
                if (!_sea[_order[i]] && _flow[_order[i]] > 1500f && _sea[_grid.Next(_order[i], _down[_order[i]])]) mouths.Add(_order[i]);
            var heap = new Heap(256);
            var seen = new HashSet<int>();
            foreach (int mouth in mouths)
            {
                // The area grows with the river; the Nile's and Mississippi's are some 25,000 km².
                float budget = Math.Min(MathF.Pow(_flow[mouth] / 15000f, .7f) * 25000f, 90000f) / (_km * _km);
                heap.Clear();
                seen.Clear();
                seen.Add(mouth);
                heap.Push(0f, mouth);
                float mud = budget * 45f, top = 0f;
                while (heap.Count > 0 && mud > 0f)
                {
                    int cell = heap.Pop();
                    if (_sea[cell])
                    {
                        float needed = -_height[cell];
                        if (needed > 130f) continue;
                        mud -= needed + 5f;
                        _sea[cell] = false;
                        _height[cell] = _rise[cell] = .5f;
                    }
                    top++;
                    for (int way = 0; way < CubeGrid.Ways; way++)
                        if (_grid.Next(cell, way) is var n && n != None && _sea[n] && seen.Add(n))
                        {
                            // Further out in some directions than others, as its branches have shifted.
                            uint chance = ((uint)n ^ 0x5bd1e995u) * 2654435761u;
                            heap.Push(top * .15f - _height[n] * .05f + (chance >> 24) * .02f, n);
                        }
                }
            }
        }

        // ── the result ────────────────────────────────────────────────────────

        public PlanetLand Finish()
        {
            int count = _grid.Count, size = _grid.Size;
            var heights = new short[count];
            var cover = new ushort[count];
            var flow = new byte[count];
            var ground = new GroundType[count];
            var (lakes, dry) = Lakes();
            float[] ice = Ice();
            Parallel.For(0, PlanetSurface.Faces * size, Limit, row =>
            {
                _world.RowGround(_grid, row, _height, _mountain, _edge, _rain, _sea, ground);
                for (int cell = row * size, end = cell + size; cell < end; cell++)
                {
                    float height = _height[cell];
                    heights[cell] = (short)MathF.Floor(Math.Clamp(height, short.MinValue, short.MaxValue));
                    if (ice[cell] > 0f)
                    {
                        cover[cell] = (ushort)ice[cell];
                        ground[cell] = GroundType.Ice;
                    }
                    else if (_sea[cell]) cover[cell] = (ushort)Math.Max(-height, 1f);
                    else if (dry[cell])
                    {
                        // The salt of a lake that isn't there, unless snow lies on it.
                        if (ground[cell] is not (GroundType.Snow or GroundType.Ice)) ground[cell] = GroundType.Dust;
                    }
                    else if (!float.IsNaN(lakes[cell]))
                    {
                        // To the same whole metre all over it.
                        cover[cell] = (ushort)Math.Max(MathF.Ceiling(lakes[cell]) - heights[cell], 1f);
                        ground[cell] = _world.Heat(_grid.Direction(cell).Y, lakes[cell]) < 262f ? GroundType.Ice : GroundType.Water;
                    }
                    if (!_sea[cell]) flow[cell] = PlanetLand.FlowToByte(_flow[cell]);
                }
            });
            return new PlanetLand(_grid, _world.Sea, _world.Rock, _world.RadiusKm, heights, cover, flow, _down, ground);
        }

        /// <summary>
        /// Finds how high the water stands on each lake, which is level, and NaN where there's none. The lakes that lose more to the air than their rivers bring shrink until the two
        /// balance, and nothing flows out of those. Also gives where that leaves dry lake bed.
        /// </summary>
        private (float[] Tops, bool[] Dry) Lakes()
        {
            var tops = new float[_grid.Count];
            Array.Fill(tops, float.NaN);
            var dry = new bool[_grid.Count];
            var seen = new bool[_grid.Count];
            var lake = new List<int>();
            float cellSize = _world.RadiusKm * _world.RadiusKm * 1e6f / SecondsInYear;
            // Lowest first, so a lake is always met at its outlet.
            for (int i = 0; i < _land; i++)
            {
                int outlet = _order[i];
                if (seen[outlet] || !Lake(outlet)) continue;
                lake.Clear();
                lake.Add(outlet);
                seen[outlet] = true;
                for (int k = 0; k < lake.Count; k++)
                    for (int way = 0; way < CubeGrid.Ways; way++)
                        if (_grid.Next(lake[k], way) is var n && n != None && !seen[n] && Lake(n)) { seen[n] = true; lake.Add(n); }
                // Every point was taken to be a little higher than the next, to find the way that water runs out.
                foreach (int cell in lake) tops[cell] = _level[outlet];
                if (_flow[outlet] > 0f) continue;

                // What reaches it: the rain on it, and every river that runs in.
                float into = 0f;
                foreach (int cell in lake)
                {
                    float rain = _rain[cell] / 255f;
                    into += RunoffOf(rain) * _grid.Area(cell) * cellSize;
                    for (int way = 0; way < CubeGrid.Ways; way++)
                        if (_grid.Next(cell, way) is var n && n != None && !_sea[n] && !Lake(n) && _grid.Next(n, _down[n]) == cell) into += _flow[n];
                }
                lake.Sort((a, b) => _height[a] != _height[b] ? _height[a].CompareTo(_height[b]) : a.CompareTo(b));
                int full = 0;
                for (; full < lake.Count && into > 0f; full++) into -= Dries(lake[full]) * _grid.Area(lake[full]) * cellSize;
                float level = _height[lake[Math.Min(full, lake.Count - 1)]];
                foreach (int cell in lake)
                {
                    _flow[cell] = 0f;
                    dry[cell] = _height[cell] >= level;
                    tops[cell] = dry[cell] ? float.NaN : level;
                }
            }
            return (tops, dry);
        }

        /// <summary>
        /// How thick the ice is on land cold enough to keep it. Ice piles up until it's steep enough to creep, so a sheet is a dome: steep
        /// at its edge, and nearly level in the middle, some three kilometres thick on a continent.
        /// </summary>
        private float[] Ice()
        {
            var ice = new float[_grid.Count];
            var top = new float[_grid.Count];
            var settled = new bool[_grid.Count];
            var cold = new bool[_grid.Count];
            var heap = new Heap(1 << 12);
            float creep = 11f / Math.Max(_world.Gravity, .1f);      // slope times thickness, in metres, that sets it moving
            Parallel.For(0, _grid.Count / _grid.Size, Limit, row =>
            {
                for (int cell = row * _grid.Size, end = cell + _grid.Size; cell < end; cell++)
                    cold[cell] = !_sea[cell] && _world.Heat(_grid.Direction(cell).Y, _height[cell]) < _world.Freezing - 10f;
            });
            float Thickness(float from, float ground, float metres)
            {
                float down = from - ground;
                return (down + MathF.Sqrt(down * down + 4f * metres * creep)) / 2f;
            }
            Array.Fill(top, float.MaxValue);
            float Settled(int cell) => settled[cell] ? top[cell] : float.MaxValue;
            for (int cell = 0; cell < cold.Length; cell++)
            {
                if (!cold[cell]) continue;
                for (int way = 0; way < CubeGrid.Ways; way++)
                    if (_grid.Next(cell, way) is var n && n != None && !cold[n])
                    {
                        float height = _height[cell] + Thickness(Math.Max(_height[n], 0f), _height[cell], _km * 500f);
                        if (height < top[cell]) top[cell] = height;
                    }
                if (top[cell] < float.MaxValue) heap.Push(top[cell], cell);
            }
            while (heap.Count > 0)
            {
                int cell = heap.Pop();
                if (settled[cell]) continue;
                settled[cell] = true;
                // Peaks stick out of it.
                float thick = top[cell] - _height[cell];
                ice[cell] = thick > 25f ? Math.Min(thick, 5000f) : 0f;
                for (int way = 0; way < CubeGrid.Ways; way++)
                {
                    int n = _grid.Next(cell, way);
                    if (n == None || !cold[n] || settled[n]) continue;
                    float metres = _km * ((way & 1) == 0 ? 1000f : 1414f), height = _height[n] + Thickness(top[cell], _height[n], metres);
                    if ((way & 1) == 0)
                    {
                        // Where it's reached from two sides, it slopes both ways: otherwise a dome would come out with eight flat sides.
                        float Side(int one, int other) => Math.Min(Settled(_grid.Next(n, one)), Settled(_grid.Next(n, other)));
                        float across = Side(0, 4), down = Side(2, 6), low = Math.Min(across, down), apart = Math.Abs(across - down);
                        if (apart < float.MaxValue)
                            for (int again = 0; again < 5; again++)
                            {
                                float climb = creep * metres / Math.Max(height - _height[n], 1f);
                                float two = apart < climb ? (across + down + MathF.Sqrt(2f * climb * climb - apart * apart)) / 2f : low + climb;
                                height = (height + Math.Max(two, _height[n] + 1f)) / 2f;
                            }
                    }
                    if (height >= top[n]) continue;
                    top[n] = height;
                    heap.Push(height, n);
                }
            }
            return ice;
        }
    }
}
