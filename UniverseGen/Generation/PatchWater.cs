using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using UniverseGen.Models;
using V = System.Runtime.Intrinsics.Vector256<float>;

namespace UniverseGen.Generation;

public sealed partial class PatchGenerator
{
    /// Which way water runs over a square, and how high it stands. It's most of the work of making one, and what takes time in it is
    /// going back and forth across memory, so it goes from each point to those next to it wherever it can.
    private sealed partial class Work
    {
        private const byte Reached = 1, Leads = 2, Waits = 4;
        /// What Collect marks rivers' courses with. Sort leaves every point as 255, and Fill starts again from nothing.
        private const byte Full = 8;
        private readonly byte[] _state;

        /// <summary>Works out how high water stands everywhere, which way it runs from each point, and an order to go through the points in.</summary>
        /// <remarks>In the order, each point comes after all of those next to it that are lower: that's all that anything needs.</remarks>
        public void Route()
        {
            int land = Fill();
            Parallel.For(0, _size, Limit, Point);
            if (land < _land) for (int cell = 0; cell < _level.Length; cell++) if (float.IsPositiveInfinity(_level[cell])) _level[cell] = Surface(cell);
            Parallel.For(0, _size - 1, Limit, Join);
            Sort();
        }

        /// How high water stands at a point if it has to run off over one that it stands so high at. Never so little higher that a float can't tell the difference.
        private float Over(float level, int cell, float rise)
        {
            uint chance = (uint)cell * 2654435761u;
            return level + Math.Max(rise, level * 2.5e-7f) * (1f + (chance >> 24) * .02f) + 1e-5f;
        }

        /// <summary>How high water stands: on slopes as high as the ground, and in hollows as high as the lowest way out.</summary>
        /// <remarks>
        /// Works inland from the sea, and from where water leaves. Going uphill, a point's level is the height of its ground whichever way it's
        /// reached from, so that comes first. Only going down into a hollow has to wait until nothing lower is left.
        /// </remarks>
        /// <returns>How many points water can run off from.</returns>
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private int Fill()
        {
            _land = 0;
            foreach (bool sea in _sea) if (!sea) _land++;
            if (_order.Length < _land) _order = new int[_land];
            // For now the order holds points to go on from: at the front those to go uphill from, and at the back those that had lower ground beside them.
            int[] list = _order;
            int uphill = 0, later = _land, reached = 0;
            var heap = new Heap(1 << 12);
            for (int cell = 0; cell < _level.Length; cell++)
            {
                if (_sea[cell]) { _level[cell] = 0f; _state[cell] = Reached; continue; }
                // Only the sea is at nothing at all.
                _level[cell] = Surface(cell) is var surface && surface == 0f ? 1e-7f : surface;
                _state[cell] = _led[cell] != PlanetLand.Nowhere ? Leads : (byte)0;
            }
            // Water runs off into the sea, and over the edges.
            void Begin(int cell, float lowest)
            {
                if ((_state[cell] & Reached) != 0) return;
                _level[cell] = Math.Max(_level[cell], lowest);
                _state[cell] |= Reached;
                reached++;
                list[uphill++] = cell;
            }
            if (_land < _sea.Length)
                for (int cell = 0; cell < _sea.Length; cell++)
                {
                    if (!_sea[cell]) continue;
                    bool within = Inner(cell);
                    for (int way = 0; way < CubeGrid.Ways; way++)
                        if ((within ? cell + _offsets[way] : Next(cell, way)) is var next && next >= 0 && !_sea[next]) Begin(next, .01f);
                }
            for (int cell = 0; cell < _outlet.Length; cell += cell >= _size && cell < _outlet.Length - _size && (cell & (_size - 1)) == 0 ? _size - 1 : 1)
                if (_outlet[cell] && !_sea[cell]) Begin(cell, float.MinValue);
            for (int cell = 0; _shut != null && cell < _shut.Length; cell++) if (_shut[cell]) Begin(cell, float.MinValue);
            // Every point with water beside one without.
            void Edge()
            {
                if (reached == _land) return;
                ReadOnlySpan<byte> state = _state;
                for (int cell = 0; cell < _state.Length; cell++)
                {
                    // Eight at a time, where there's nothing to do.
                    if ((cell & 7) == 0 && (BitConverter.ToUInt64(state.Slice(cell, 8)) & 0x0101010101010101) == 0x0101010101010101) { cell += 7; continue; }
                    if ((_state[cell] & Reached) != 0) continue;
                    for (int way = 0; way < CubeGrid.Ways; way++)
                    {
                        if (Next(cell, way) is var next && (next < 0 || _sea[next] || (_state[next] & (Reached | Waits)) != Reached)) continue;
                        if (_state[cell] == Leads && cell + _offsets[_led[cell]] != next) continue;
                        _state[next] |= Waits;
                        heap.Push(_level[next], next);
                    }
                }
            }
            float rise = _metres * 2e-6f;
            bool slopes = true;             // first all that can be reached by only going uphill
            while (true)
            {
                bool waited = false;
                int cell;
                if (uphill > 0) cell = list[--uphill];
                else
                {
                    if (slopes)
                    {
                        slopes = false;
                        Edge();
                    }
                    // By now others may have reached what was beside them.
                    for (; later < _land; later++) if (Open(list[later])) heap.Push(_level[list[later]], list[later]);
                    if (heap.Count == 0) break;
                    cell = heap.Pop();
                    waited = true;
                }
                float level = _level[cell];
                // Anything higher than this is a slope, without working out just how much higher it has to be.
                float sure = level + Math.Max(rise, level * 2.5e-7f) * 6.2f + 1e-4f;
                bool below = false, inside = Inner(cell);
                for (int way = 0; way < CubeGrid.Ways; way++)
                {
                    int next = inside ? cell + _offsets[way] : Next(cell, way);
                    if (next < 0) continue;
                    byte its = _state[next];
                    if ((its & Reached) != 0) continue;
                    // Water on a river's course can only go on along it.
                    if (its == Leads && next + _offsets[_led[next]] != cell) continue;
                    float over = 0f;
                    if (_level[next] > sure || _level[next] >= (over = Over(level, next, rise))) list[uphill++] = next;
                    else if (waited)
                    {
                        _level[next] = over;
                        heap.Push(over, next);
                    }
                    else { below = true; continue; }
                    _state[next] = (byte)(its | Reached);
                    reached++;
                }
                if (below && !slopes) list[--later] = cell;
            }
            if (reached < _land)
                for (int cell = 0; cell < _level.Length; cell++) if ((_state[cell] & Reached) == 0) _level[cell] = float.PositiveInfinity;
            return reached;
        }

        /// Whether water could still go from a point to any beside it.
        private bool Open(int cell)
        {
            for (int way = 0; way < CubeGrid.Ways; way++)
                if (Next(cell, way) is var next && next >= 0 && (_state[next] & Reached) == 0 && (_state[next] != Leads || next + _offsets[_led[next]] == cell)) return true;
            return false;
        }

        /// Not on the edge of the square.
        private bool Inner(int cell) => (uint)((cell & (_size - 1)) - 1) < (uint)(_size - 2) && (uint)(cell - _size) < (uint)(_level.Length - 2 * _size);

        /// Finds which way water runs from each point of a row: down the steepest way, give or take a little, or it would run in straight lines.
        /// Also counts how many of the points beside each are lower, for Sort.
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private void Point(int row)
        {
            int start = row * _size, end = start + _size;
            if (row == 0 || row == _size - 1)
            {
                for (int cell = start; cell < end; cell++) PointOne(cell);
                return;
            }
            PointOne(start);
            int at = start + 1;
            var numbers = Vector256.Create(0u, 1u, 2u, 3u, 4u, 5u, 6u, 7u);
            for (; at + 8 < end; at += 8)
            {
                V level = Vector256.Create(_level, at), steepest = V.Zero;
                Vector256<int> down = Vector256.Create((int)PlanetLand.Nowhere), lower = Vector256<int>.Zero;
                Vector256<uint> cells = (Vector256.Create((uint)at) + numbers) * 8u;
                for (int way = 0; way < CubeGrid.Ways; way++)
                {
                    int next = at + _offsets[way];
                    V its = Vector256.Create(_level, next);
                    Vector256<uint> chance = (cells + Vector256.Create((uint)way)) * 2654435761u;
                    chance = (chance ^ chance >>> 15) * 0x2c1b3c6du;
                    V drop = (level - its) * ((way & 1) == 0 ? 1f : .7071f) * (Vector256.Create(.6f) + Vector256.ConvertToSingle((chance >>> 24).AsInt32()) * .0031f);
                    V more = Vector256.GreaterThan(drop, steepest);
                    steepest = Vector256.ConditionalSelect(more, drop, steepest);
                    down = Vector256.ConditionalSelect(more.AsInt32(), Vector256.Create(way), down);
                    V first = _offsets[way] < 0 ? Vector256.LessThanOrEqual(its, level) : Vector256.LessThan(its, level);
                    // The sea needn't be waited for.
                    lower -= Vector256.AndNot(first, Vector256.Equals(its, V.Zero)).AsInt32();
                }
                for (int i = 0; i < 8; i++)
                {
                    int cell = at + i;
                    if (_sea[cell]) { _down[cell] = PlanetLand.Nowhere; continue; }
                    if (_outlet[cell] || Shut(cell) || _led[cell] != PlanetLand.Nowhere || float.IsPositiveInfinity(_level[cell])) { PointOne(cell); continue; }
                    _down[cell] = (byte)down[i];
                    _state[cell] = (byte)lower[i];
                }
            }
            for (; at < end; at++) PointOne(at);
        }

        /// The same for one point, of any kind.
        private void PointOne(int cell)
        {
            _down[cell] = PlanetLand.Nowhere;
            if (_sea[cell]) return;
            bool shut = Shut(cell);
            float level = _level[cell], steepest = 0f;
            byte lower = 0;
            for (int way = 0; way < CubeGrid.Ways; way++)
            {
                int next = Next(cell, way);
                if (next < 0) continue;
                if (!_sea[next] && Before(next, cell)) lower++;
                if (float.IsPositiveInfinity(level) || (shut || _outlet[cell]) && !_sea[next]) continue;
                uint chance = ((uint)cell * 8u + (uint)way) * 2654435761u;
                chance = (chance ^ chance >> 15) * 0x2c1b3c6du;
                float drop = (level - _level[next]) * ((way & 1) == 0 ? 1f : .7071f) * (.6f + (chance >> 24) * .0031f);
                if (drop > steepest) (steepest, _down[cell]) = (drop, (byte)way);
            }
            if (_led[cell] is var led && led != PlanetLand.Nowhere && !float.IsPositiveInfinity(level) && cell + _offsets[led] is var to && (_sea[to] || Before(to, cell))) _down[cell] = led;
            _state[cell] = lower;
        }

        /// Has streams join that would cross. One can run aslant between two points and another aslant the other way between them, and each would carry
        /// on by itself. The one that's going to the higher point goes to the lower one with the other. Each way aslant is in just one square of four points,
        /// so it makes no difference which of them comes first.
        private void Join(int row)
        {
            for (int cell = row * _size, end = cell + _size - 1; cell < end; cell++)
            {
                int right = cell + 1, below = cell + _size, across = below + 1;
                bool falls = _down[cell] == 1, climbs = !falls && _down[across] == 5;
                if (!falls && !climbs) continue;
                bool left = _down[right] == 3;
                if (!left && _down[below] != 7) continue;
                var (one, to) = falls ? (cell, across) : (across, cell);
                var (two, other) = left ? (right, below) : (below, right);
                // Rivers keep to their courses, and nothing runs uphill.
                bool oneCan = _led[one] == PlanetLand.Nowhere && _level[other] < _level[one], twoCan = _led[two] == PlanetLand.Nowhere && _level[to] < _level[two];
                if (twoCan && (!oneCan || !Before(other, to))) _down[two] = Toward(two, to);
                else if (oneCan) _down[one] = Toward(one, other);
            }
        }

        private byte Toward(int cell, int next)
        {
            byte way = 0;
            while (_offsets[way] != next - cell) way++;
            return way;
        }

        /// Puts the points in order. It follows on from each point to those beside it as soon as nothing lower is left there, so it seldom goes far across memory.
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private void Sort()
        {
            const byte Done = 255;
            int[] order = _order;
            // Points that are ready wait at the back of the same list.
            int done = 0, ready = _land;
            for (int start = 0; start < _level.Length; start++)
            {
                if (_state[start] != 0 || _sea[start]) continue;
                _state[start] = Done;
                order[--ready] = start;
                while (ready < _land)
                {
                    int cell = order[ready++];
                    order[done++] = cell;
                    float level = _level[cell];
                    bool inside = Inner(cell);
                    for (int way = 0; way < CubeGrid.Ways; way++)
                    {
                        int next = inside ? cell + _offsets[way] : Next(cell, way);
                        if (next < 0 || !(_level[next] > level || _level[next] == level && next > cell) || _sea[next]) continue;
                        if (--_state[next] != 0) continue;
                        _state[next] = Done;
                        order[--ready] = next;
                    }
                }
            }
        }

        private bool Before(int one, int two) => _level[one] < _level[two] || _level[one] == _level[two] && one < two;
    }
}
