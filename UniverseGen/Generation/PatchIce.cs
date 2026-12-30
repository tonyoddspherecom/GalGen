using UniverseGen.Models;

namespace UniverseGen.Generation;

public sealed partial class PatchGenerator
{
    /// Ice, and lakes that dry up.
    private sealed partial class Work
    {
        /// Colder than this, lakes are frozen: the same as LandGenerator's.
        private const float Frozen = 262f;

        private bool[]? _shut;                  // where water stops, as it dries up there; or null if that's nowhere
        /// Where water stops in the bigger land: in hollows that it never fills.
        private readonly List<int> _stops = [];

        private bool Shut(int cell) => _shut != null && _shut[cell];

        private void Shuts(int cell)
        {
            if (_shut == null) lock (_order) _shut ??= new bool[_rise.Length];
            _shut[cell] = true;
        }

        // ── lakes that dry up ─────────────────────────────────────────────────

        private readonly System.Collections.Concurrent.ConcurrentDictionary<int, bool> _closed = [];

        /// Whether one of the bigger land's lakes loses as much to the air as runs into it, so that nothing runs out. That shows where it would.
        private bool Closed(int lake) => _closed.GetOrAdd(lake, cell =>
        {
            for (int steps = 0; steps < 100_000; steps++)
            {
                int next = Onward(cell);
                if (next < 0) return true;
                if (_from.Sea(next) || float.IsNaN(_from.Lake(next))) break;
                cell = next;
            }
            return _from.Flow(cell) == 0f;
        });

        /// The deepest that water cuts to get out of a hollow, in metres. The hills that this land adds to the bigger land hold it in by less than that;
        /// more is a hollow of the bigger land's own, or a lake that runs out somewhere off the square.
        private float Gorge => 20f + (float)_from.Metres * .05f;

        /// Whether water stops in one of the bigger land's cells, other than in a lake or the sea: the lowest places of the hollows that are dry there.
        private bool Stops(int cell)
        {
            if (_from.Sea(cell) || !float.IsNaN(_from.Lake(cell)) || _from.Ice(cell) > 0f) return false;
            // Trickles that sink at an edge don't matter.
            if (Onward(cell) < 0 && _from.Flow(cell) >= Least) return true;
            if (_from.Flow(cell) > 0f) return false;
            float height = _from.Height(cell);
            for (int way = 0; way < CubeGrid.Ways; way++)
                if (_from.Next(cell, way) is var n && (n < 0 || _from.Height(n) < height || _from.Height(n) == height && n < cell)) return false;
            return true;
        }

        /// Water ends in the bigger land's lakes that dry up, and where its rivers stop.
        private void ShutLakes()
        {
            for (int cell = 0; _shut != null && cell < _shut.Length; cell++) if (_shut[cell] && !Stands(cell)) _shut[cell] = false;
            foreach (int stop in _stops)
            {
                // At the bottom of the hollow, which can be to one side of it here.
                int cell = stop;
                for (int low = cell; !_sea[cell]; cell = low)
                {
                    for (int way = 0; way < CubeGrid.Ways; way++) if (Next(cell, way) is var n && n >= 0 && _height[n] < _height[low]) low = n;
                    if (low == cell) break;
                }
                if (!_sea[cell]) Shuts(cell);
            }
            for (int cell = 0; _shut != null && cell < _shut.Length; cell++)
                if (_shut[cell] && (_sea[cell] || _led[cell] != PlanetLand.Nowhere || _off.ContainsKey(cell))) _shut[cell] = false;
        }

        /// Dries up the lakes in hollows of this land that lose more to the air than runs into them. Whether there were any.
        public bool Dry()
        {
            bool any = false;
            var seen = new bool[_height.Length];
            var pool = new List<int>();
            for (int i = 0; i < _land; i++)
            {
                int first = _order[i];
                if (seen[first] || _level[first] <= _height[first] + .4f) continue;
                pool.Clear();
                pool.Add(first);
                seen[first] = true;
                bool keep = false;
                float flow = 0f;
                for (int k = 0; k < pool.Count; k++)
                {
                    int cell = pool[k];
                    keep |= Stands(cell) || OnEdge(cell) || _led[cell] != PlanetLand.Nowhere;
                    flow = Math.Max(flow, _flow[cell]);
                    for (int way = 0; way < CubeGrid.Ways; way++)
                        if (Next(cell, way) is var n && n >= 0 && !seen[n] && !_sea[n] && _level[n] > _height[n]) { seen[n] = true; pool.Add(n); }
                }
                if (keep) continue;
                var (x, y, z) = _frame.Direction(first & (_size - 1), first / _size);
                if (flow * SecondsInYear >= LandGenerator.Dries(_world.Heat((float)y, Math.Max(_level[first], 0f)), _world.RainAt((float)x, (float)y, (float)z)) * pool.Count * _metres * _metres) continue;
                // What little runs in stops at the lowest places.
                foreach (int cell in pool)
                {
                    bool lowest = true;
                    for (int way = 0; way < CubeGrid.Ways && lowest; way++)
                        lowest = Next(cell, way) is var n && (n < 0 || _height[n] > _height[cell] || _height[n] == _height[cell] && n > cell);
                    if (lowest) Shuts(cell);
                }
                any = true;
            }
            return any;
        }

        private bool Freezes(int cell) => _world.Heat((float)_frame.Direction(cell & (_size - 1), cell / _size).Y, Math.Max(_level[cell], 0f)) < Frozen;

        // ── ice ───────────────────────────────────────────────────────────────

        /// <summary>
        /// How high the top of the ice is. Ice flows, so its top is smooth whatever is under it: it goes evenly from one of the bigger land's points
        /// to the next, and hills that are higher stick out of it.
        /// </summary>
        private sealed class IceTop(ILand from)
        {
            private readonly float[] _tops = new float[9];
            private int _known = -1;
            private bool _any;

            /// Metres above sea level, or NaN where there's none near. It takes a place as Under gives it.
            public float At(int cell, float right, float down)
            {
                if (cell != _known)
                {
                    _known = cell;
                    _any = false;
                    _tops[8] = Top(cell);
                    for (int way = 0; way < CubeGrid.Ways; way++) _tops[way] = from.Next(cell, way) is var next && next >= 0 ? Top(next) : _tops[8];
                }
                if (!_any) return float.NaN;
                float l = .5f * (.5f - right) * (.5f - right), r = .5f * (.5f + right) * (.5f + right), m = 1f - l - r;
                float t = .5f * (.5f - down) * (.5f - down), b = .5f * (.5f + down) * (.5f + down), c = 1f - t - b;
                return _tops[0] * r * c + _tops[1] * r * b + _tops[2] * m * b + _tops[3] * l * b + _tops[4] * l * c + _tops[5] * l * t + _tops[6] * m * t + _tops[7] * r * t + _tops[8] * m * c;
            }

            private float Top(int cell)
            {
                float ice = from.Ice(cell), ground = from.Height(cell);
                if (ice > 0f) { _any = true; return ground + ice; }
                // Where there's none it's a little way under the ground, so that it thins out before it ends.
                return Math.Max(ground, 0f) - Math.Clamp((float)from.Metres * .01f, .5f, 10f);
            }
        }

        /// Whether a place in a hollow is under ice, so that no lake could be there.
        private bool Buried(int cell, IceTop ice)
        {
            int column = cell & (_size - 1), row = cell / _size;
            var (columns, rows) = BendAt(column, row);
            var (parent, right, down) = Under(column, row, columns, rows);
            return ice.At(parent, right, down) > _height[cell] + .4f;
        }
    }
}
