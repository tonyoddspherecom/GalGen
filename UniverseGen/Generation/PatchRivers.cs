using System.Runtime.Intrinsics;
using UniverseGen.Models;

namespace UniverseGen.Generation;

public sealed partial class PatchGenerator
{
    /// What rivers do to a square: the courses they take, the flat ground beside them, their beds, sandbanks, and the boulders in the steep ones.
    private sealed partial class Work
    {
        /// A short straight piece of a river, from one place to another in columns and rows.
        private readonly record struct Reach(float Column, float Row, float ToColumn, float ToRow, float Height, float ToHeight, float Flow)
        {
            /// How sharply it turns here: half its width over the radius of the turn. More than 0 is to the right.
            public float Turn { get; init; }
            /// The same at its far end.
            public float ToTurn { get; init; }
            /// From 0 where it's too steep to wander to 1 on flat ground.
            public float Gentle { get; init; }
            /// How high the lake stands that it has just run out of, if it has.
            public float Lake { get; init; }
            /// How much of its water it gathers here, from streams too small to follow. Where a river begins, that's all of it.
            public float More { get; init; }

            /// How far a place is from it on the ground, how high the river is at the nearest part of it and how sharply it turns there, and how far away the place is, less than 0 if to the left.
            public (float Away, float Height, float Turn, float Side) At(float column, float row, (float Across, float Lean, float Down) shape)
            {
                float dr = ToRow - Row, dc = (ToColumn - Column) * shape.Across + dr * shape.Lean, y = row - Row, x = (column - Column) * shape.Across + y * shape.Lean;
                dr *= shape.Down;
                y *= shape.Down;
                float length = MathF.Max(dc * dc + dr * dr, 1e-6f);
                float t = Math.Clamp((x * dc + y * dr) / length, 0f, 1f), side = (dc * y - dr * x) / MathF.Sqrt(length);
                x -= dc * t;
                y -= dr * t;
                float away = MathF.Sqrt(x * x + y * y);
                return (away, Height + (ToHeight - Height) * t, Turn + (ToTurn - Turn) * t, side < 0f ? -away : away);
            }
        }

        private readonly (float Across, float Lean, float Down) _shape;

        /// How far it is on the ground, in average steps between points.
        private double Far(double columns, double rows)
        {
            double x = columns * _shape.Across + rows * _shape.Lean, y = rows * _shape.Down;
            return Math.Sqrt(x * x + y * y);
        }

        private readonly List<Reach> _reaches = [];
        /// River beds and the flat ground beside them, which nothing else wears.
        private readonly bool[] _held;
        /// The way on for water on a river's course, which it has to take; or Nowhere.
        private readonly byte[] _led;
        /// How much water runs at each place on a river's course in the bigger land. It's about as much here, whichever way the streams that feed it run, or squares side by side
        /// wouldn't agree on what goes from one to the other.
        private readonly Dictionary<int, float> _full = [];
        /// How much of that a river gathers there.
        private readonly Dictionary<int, float> _more = [];
        /// Where rivers come in at an edge.
        private readonly HashSet<int> _enters = [];
        /// The ways that rivers go off the square.
        private readonly Dictionary<int, byte> _off = [];

        /// The bigger land's rivers that are big enough to follow: smaller ones find their own way.
        private float Least => Math.Max(.05f, (float)(_from.Metres * _from.Metres * 3 / SecondsInYear));

        /// The biggest stream that may end in a hollow on the edge: a smaller square made from this one wouldn't follow it, so nobody sees that it goes no further.
        private float Trickle => Math.Max(.05f, (float)(_finest * _finest * 3 / SecondsInYear));

        /// Metres from one bend of a river to the next but one, which goes with its width.
        private float Bend(float flow) => 11f * Winding(flow);

        /// The width that a river's bends go by: its own, but at the finest step the narrowest streams bend as ones wide enough to show do, or their banks would be jagged.
        private float Winding(float flow) => _finest < 2.5 ? Math.Max(Width(flow), 2f * (float)_finest) : Width(flow);

        /// How far bends of a length are this square's to add, from 0 to 1. Longer ones are in the bigger land already, and shorter ones wouldn't show.
        private float Ours(float bend)
        {
            static float Shows(float bend, double metres) => Math.Clamp((float)(bend / metres - 8) / 4f, 0f, 1f);
            return Shows(bend, _finest) * (1f - Shows(bend, _from.Metres));
        }

        private float Spot(double column, double row, double length, int seed)
        {
            var (x, y, z) = _frame.Place(column, row);
            double u = x / length, v = y / length, w = z / length, fu = Math.Floor(u), fv = Math.Floor(v), fw = Math.Floor(w);
            return SphereNoise.NoiseFrom(Vector256.Create((int)fu), Vector256.Create((int)fv), Vector256.Create((int)fw),
                Vector256.Create((float)(u - fu)), Vector256.Create((float)(v - fv)), Vector256.Create((float)(w - fw)), seed)[0];
        }

        /// Smooth noise with features of any length, made of the two nearest powers of two, so that it changes smoothly as the length does.
        private float SpotOf(double column, double row, float length, int seed)
        {
            float power = MathF.Log2(length), low = MathF.Floor(power), t = power - low;
            return Spot(column, row, Math.Pow(2, low), seed + (int)low * 31) * (1f - t) + Spot(column, row, Math.Pow(2, low + 1), seed + (int)low * 31 + 31) * t;
        }

        /// Works out the courses of the bigger land's rivers, and has the ground fall all the way along them. They depend only on where they are
        /// on the planet and not on the square, so that they meet from one square to the next.
        private void Valleys()
        {
            HashSet<int> under = Under();
            float least = Least, wide = (float)(_from.Metres / _metres);
            var places = new Dictionary<int, (double Column, double Row)>();
            var crosses = new Dictionary<int, bool>();
            var smooth = new Dictionary<int, (double Column, double Row)>();
            var gentle = new Dictionary<int, float>();
            var ways = new Dictionary<int, (double Column, double Row)[]>();
            var rounds = new Dictionary<(int Cell, int Part), (double Column, double Row)>();

            // Upstream first.
            var ends = new Dictionary<int, int>();
            var seen = new HashSet<int>();
            foreach (int cell in under.Where(Runs).OrderByDescending(ToEnd).ThenBy(c => c))
            {
                int next = Onward(cell);
                var way = Way(cell);
                float flow = _from.Flow(cell), came = Math.Min(Came(cell), flow), h0 = Top(cell), h1 = _from.Sea(next) ? Math.Min(h0, 0f) : Math.Min(Top(next), h0), half = Width(flow) / 2f / _metres;
                float had = came;
                for (int i = 0; i < way.Length; i++)
                {
                    var (c0, r0) = Round(cell, i);
                    var (c1, r1) = i + 1 < way.Length ? Round(cell, i + 1) : Runs(next) ? Round(next, 0) : Walk(cell, i, 1);
                    float s = i / (float)way.Length, e = (i + 1f) / way.Length;
                    // It gathers more water as it goes.
                    float gathered = Math.Max(came + (flow - came) * e * e, Math.Min(flow, .05f));
                    float turn = Turn(cell, i, half), toTurn = i + 1 < way.Length ? Turn(cell, i + 1, half) : Runs(next) ? Turn(next, 0, half) : turn;
                    _reaches.Add(new Reach((float)c0, (float)r0, (float)c1, (float)r1, h0 + (h1 - h0) * s, h0 + (h1 - h0) * e, gathered) { Turn = turn, ToTurn = toTurn, Gentle = Gentle(cell), Lake = Out(cell), More = Math.Max(gathered - had, 0f) });
                    had = gathered;
                }
            }
            foreach (int cell in under)
                if (Stops(cell) && Inside(cell, out double column, out double row)) _stops.Add((int)Math.Round(row) * _size + (int)Math.Round(column));
            Lower(wide);

            // By which way it's going a width and a half back, and the same on.
            float Turn(int cell, int part, float half)
            {
                var (column, row) = Way(cell)[part];
                var back = Along(cell, part, -1, Math.Max(half * 3f, 2f));
                var on = Along(cell, part, 1, Math.Max(half * 3f, 2f));
                double ay = row - back.Row, ax = (column - back.Column) * _shape.Across + ay * _shape.Lean, by = on.Row - row, bx = (on.Column - column) * _shape.Across + by * _shape.Lean;
                ay *= _shape.Down;
                by *= _shape.Down;
                double a = Math.Sqrt(ax * ax + ay * ay), b = Math.Sqrt(bx * bx + by * by);
                return a * b < 1e-6 ? 0f : (float)(Math.Atan2(ax * by - ay * bx, ax * bx + ay * by) / ((a + b) / 2) * half);
            }

            // A place on a river, with the corners taken off.
            (double Column, double Row) Round(int cell, int part)
            {
                if (rounds.TryGetValue((cell, part), out var known)) return known;
                var (column, row) = Way(cell)[part];
                float far = Width(_from.Flow(cell)) / _metres * .75f;
                if (far > 1f)
                {
                    column *= 3;
                    row *= 3;
                    for (int k = 1; k <= 2; k++)
                    {
                        var (a, b) = (Along(cell, part, -1, far * k), Along(cell, part, 1, far * k));
                        column += (a.Column + b.Column) * (3 - k);
                        row += (a.Row + b.Row) * (3 - k);
                    }
                    column /= 9;
                    row /= 9;
                }
                return rounds[(cell, part)] = (column, row);
            }

            // Through a lake a river goes along the top. Along the bottom, it would cut the shores down to there.
            float Top(int cell) => _from.Lake(cell) is var lake && lake > _from.Height(cell) ? lake : _from.Height(cell);

            // The lake that a river is in, or was in a little way back.
            float Out(int cell)
            {
                float lake = float.MinValue;
                for (int k = 0; k < 4 && cell >= 0; k++, cell = Upstream(cell)) if (_from.Lake(cell) is var its && its > lake) lake = its;
                return lake;
            }

            int ToEnd(int cell)
            {
                var passed = new List<int>();
                seen.Clear();
                int steps = 0;
                for (; Runs(cell); cell = Onward(cell))
                {
                    if (ends.TryGetValue(cell, out steps)) break;
                    // Two squares that each think the other is downhill: it ends there.
                    if (!seen.Add(cell)) break;
                    passed.Add(cell);
                }
                for (int i = passed.Count - 1; i >= 0; i--) ends[passed[i]] = ++steps;
                return steps;
            }

            bool Runs(int cell) => cell >= 0 && !_from.Sea(cell) && _from.Flow(cell) is var flow && (flow >= least || flow >= Trickle && Crosses(cell)) && Onward(cell) >= 0;

            // Whether water goes on from a cell to another square, which has to agree on where. Not only this square's edges, or squares near a corner would see it differently.
            bool Crosses(int cell)
            {
                if (crosses.TryGetValue(cell, out bool known)) return known;
                int next = Onward(cell);
                return crosses[cell] = next >= 0 && Square(cell) != Square(next);
            }

            (double, double) Square(int cell)
            {
                var (column, row) = Place(cell);
                return (Math.Floor((column + .5) / _size), Math.Floor((row + .5) / _size));
            }

            (double Column, double Row) Place(int cell)
            {
                if (!places.TryGetValue(cell, out var place)) { Inside(cell, out place.Column, out place.Row); places[cell] = place; }
                return place;
            }

            // The biggest river that runs into a cell.
            int Upstream(int cell)
            {
                int best = -1;
                for (int way = 0; way < CubeGrid.Ways; way++)
                    if (_from.Next(cell, way) is var n && Runs(n) && Onward(n) == cell && (best < 0 || _from.Flow(n) > _from.Flow(best))) best = n;
                return best;
            }

            // How much water the rivers that run into a cell bring.
            float Came(int cell)
            {
                float came = 0f;
                for (int way = 0; way < CubeGrid.Ways; way++)
                    if (_from.Next(cell, way) is var n && Runs(n) && Onward(n) == cell) came += _from.Flow(n);
                return came;
            }

            // The bigger land's rivers turn only by eighths of a circle. This evens them out over about their own width.
            (double Column, double Row) Smooth(int cell)
            {
                if (smooth.TryGetValue(cell, out var known)) return known;
                var (column, row) = Place(cell);
                if (Runs(cell))
                {
                    int most = Math.Clamp((int)Math.Ceiling(Width(_from.Flow(cell)) * .8 / _from.Metres), 1, 12), up = cell, down = cell;
                    double all = most + 1;
                    column *= all;
                    row *= all;
                    for (int k = 1; k <= most; k++)
                    {
                        up = Upstream(up);
                        down = Onward(down);
                        if (up < 0 || down < 0) break;
                        var (a, b) = (Place(up), Place(down));
                        double weight = most + 1 - k;
                        column += (a.Column + b.Column) * weight;
                        row += (a.Row + b.Row) * weight;
                        all += weight * 2;
                        if (!Runs(down)) break;
                    }
                    column /= all;
                    row /= all;
                }
                return smooth[cell] = (column, row);
            }

            float Gentle(int cell)
            {
                if (!Runs(cell)) return 1f;
                if (gentle.TryGetValue(cell, out float known)) return known;
                int up = cell, down = cell, steps = 0;
                for (int k = 0; k < 4; k++)
                {
                    if (Upstream(up) is var u && u >= 0) { up = u; steps++; }
                    if (Runs(down)) { down = Onward(down); steps++; }
                }
                float fall = (_from.Height(up) - Math.Max(_from.Height(down), 0f)) / (steps * 1.2f * (float)_from.Metres);
                return gentle[cell] = Math.Clamp((.02f - fall) / .014f, 0f, 1f);
            }

            // To the right of the way a river runs, broadly: what to add to go a metre that way.
            (double Column, double Row) Right(int cell)
            {
                int most = Math.Clamp((int)Math.Ceiling(Width(_from.Flow(cell)) * 8 / _from.Metres), 1, 8), up = cell, down = cell;
                for (int k = 0; k < most; k++)
                {
                    if (Upstream(up) is var u && u >= 0) up = u;
                    if (Runs(down)) down = Onward(down);
                }
                // On the ground, as columns and rows lean differently on each face: down the river, crossed with straight up.
                var (a, b, c) = (Smooth(up), Smooth(down), Smooth(cell));
                var (p, q, o) = (_frame.Place(a.Column, a.Row), _frame.Place(b.Column, b.Row), _frame.Place(c.Column, c.Row));
                double dx = q.X - p.X, dy = q.Y - p.Y, dz = q.Z - p.Z;
                double x = dy * o.Z - dz * o.Y, y = dz * o.X - dx * o.Z, z = dx * o.Y - dy * o.X, l = Math.Max(Math.Sqrt(x * x + y * y + z * z), 1e-6);
                var (column, row) = _frame.Turner(c.Column, c.Row);
                return ((x * column.X + y * column.Y + z * column.Z) / l, (x * row.X + y * row.Y + z * row.Z) / l);
            }

            // Where a river's bends move it from its even course: only sideways, or it would double back on itself.
            (double Column, double Row) Shift(double column, double row, int cell)
            {
                float width = Winding(_from.Flow(cell)), much = Ours(width * 11f) * Gentle(cell);
                if (much <= 0f || !Runs(cell)) return (0, 0);
                float far = SpotOf(column, row, width * 4.5f, _world.Seed + 1301) * width * 7.5f * much;
                var right = Right(cell);
                return (right.Column * far, right.Row * far);
            }

            // The places along a cell's piece of river, up to where the next cell's begins.
            (double Column, double Row)[] Way(int cell)
            {
                if (ways.TryGetValue(cell, out var known)) return known;
                int next = Onward(cell);
                var (from, to) = (Smooth(cell), Smooth(next));
                double length = Far(to.Column - from.Column, to.Row - from.Row);
                int parts = Math.Clamp((int)Math.Ceiling(length / Math.Max(1.5, Width(_from.Flow(cell)) * .6 / _metres)), 1, 64);
                var way = new (double, double)[parts];
                for (int i = 0; i < parts; i++)
                {
                    double t = i / (double)parts, column = from.Column + (to.Column - from.Column) * t, row = from.Row + (to.Row - from.Row) * t;
                    var (a, b) = (Shift(column, row, cell), Shift(column, row, next));
                    way[i] = (column + a.Column + (b.Column - a.Column) * t, row + a.Row + (b.Row - a.Row) * t);
                }
                return ways[cell] = way;
            }

            (double Column, double Row) Walk(int cell, int part, int way)
            {
                part += way;
                if (part >= 0 && part < Way(cell).Length) return Way(cell)[part];
                if (part < 0) return Upstream(cell) is var up && up >= 0 ? Way(up)[^1] : Way(cell)[0];
                int next = Onward(cell);
                return Runs(next) ? Way(next)[0] : Smooth(next);
            }

            // The place so many points up or down a river.
            (double Column, double Row) Along(int cell, int part, int way, float far)
            {
                var at = Way(cell)[part];
                for (int guard = 0; guard < 400 && far > 0; guard++)
                {
                    var to = Walk(cell, part, way);
                    float one = (float)Far(to.Column - at.Column, to.Row - at.Row);
                    if (one > far) return (at.Column + (to.Column - at.Column) * (far / one), at.Row + (to.Row - at.Row) * (far / one));
                    far -= one;
                    at = to;
                    part += way;
                    if (part >= 0 && part < Way(cell).Length) continue;
                    int other = part < 0 ? Upstream(cell) : Onward(cell);
                    if (!Runs(other)) break;
                    cell = other;
                    part = part < 0 ? Way(cell).Length - 1 : 0;
                }
                return at;
            }
        }

        /// The bigger land's cells that are under the square, or near enough for their rivers to reach it.
        private HashSet<int> Under()
        {
            int skip = Math.Max((int)(_from.Metres / _metres / 2), 1);
            var under = new HashSet<int>();
            for (int row = 0; row < _size + skip; row += skip)
            {
                int at = Math.Min(row, _size - 1);
                var (columns, rows) = Bends(new Line(_frame, at));
                for (int column = 0; column < _size + skip; column += skip) under.Add(Under(Math.Min(column, _size - 1), at, columns, rows).Cell);
            }
            List<int> ring = [.. under];
            for (int i = 0; i < 10; i++)
            {
                var wider = new List<int>();
                foreach (int cell in ring)
                    for (int way = 0; way < CubeGrid.Ways; way++) if (_from.Next(cell, way) is var n && n >= 0 && under.Add(n)) wider.Add(n);
                ring = wider;
            }
            return under;
        }

        /// Brings the ground down to the rivers: their beds, then where it's gentle a plain that their bends have worn flat, then the sides of the valley.
        private void Lower(float wide)
        {
            var near = new float[_height.Length];
            var which = new int[_height.Length];
            (float Bed, float Flat, float Plain) Sizes(Reach reach)
            {
                float width = Width(reach.Flow) / _metres, bed = Math.Max(width / 2f, 1f), plain = reach.Gentle * Ours(Bend(reach.Flow));
                return (bed, bed + 2.5f * width * plain, plain);
            }
            for (int i = 0; i < _reaches.Count; i++)
            {
                var (bed, flat, _) = Sizes(_reaches[i]);
                int index = i + 1;
                Near(_reaches[i], flat + wide, (at, away) =>
                {
                    away -= bed;
                    // Where two beds meet, it's the bigger river's.
                    if (which[at] == 0 || (away <= 0f && near[at] <= 0f && _reaches[which[at] - 1].Flow is var other && other != _reaches[index - 1].Flow ? _reaches[index - 1].Flow > other : away < near[at])) (near[at], which[at]) = (away, index);
                });
            }
            Parallel.For(0, _size, Limit, row =>
            {
                for (int column = 0; column < _size; column++)
                {
                    int at = row * _size + column;
                    if (which[at] == 0) continue;
                    Reach reach = _reaches[which[at] - 1];
                    var (bed, flat, plain) = Sizes(reach);
                    float past = near[at], level = reach.At(column, row, _shape).Height, height = level;
                    if (past > 0f)
                    {
                        height += Math.Min(past * _metres / Math.Max(Width(reach.Flow), _metres), 1f) * (.3f + .35f * Depth(reach.Flow)) * plain;
                        past = Math.Max(past + bed - flat, 0f);
                        height += ((plain > .05f ? past * .5f : 0f) + past * past / wide) * _metres;
                    }
                    if (_rise[at] > height) _rise[at] = height;
                    else if (near[at] > 0f) continue;
                    if (past > 0f) continue;
                    _held[at] = true;
                    _height[at] = level;        // for Banks
                    // A lake ends where a river goes by below it. Its own river runs out over its edge.
                    if (_stand != null && _stand[at] > level + 1f && reach.Lake < _stand[at] - 1f) (_stand[at], _bank![at]) = (float.MinValue, true);
                }
            });
        }

        /// Builds the ground round lakes up to where it holds them in, as valleys have been cut since. Away from there it can wear down, but no more steeply than most ground stands.
        private void Banks()
        {
            if (_stand == null || _bank is not { } bank) return;
            _bank = null;
            float along = .4f * _steeper * _metres;
            // Where it's been built up, for now.
            float[] built = _level;
            Array.Fill(built, float.MinValue);
            bool Drowned(int cell) => !bank[cell] && _rise[cell] < _stand[cell];
            void Build(int cell, float height)
            {
                if (_rise[cell] >= height) return;
                if (_rise[cell] < height - along) built[cell] = height;
                _rise[cell] = height;
            }
            for (int cell = 0; cell < _stand.Length; cell++)
            {
                if (!_held[cell] || !bank[cell] || _stand[cell] != float.MinValue) continue;
                for (int way = 0; way < CubeGrid.Ways; way++) if (Next(cell, way) is var n && n >= 0 && Drowned(n)) (bank[n], _held[n]) = (true, false);
            }
            for (int cell = 0; cell < _stand.Length; cell++) if (bank[cell]) Build(cell, _stand[cell]);
            // The ground right beside a lake is at least as high as it is. Where the bigger land is bent the most, its shore can be narrower than from one point to the next.
            for (int cell = 0; cell < _stand.Length; cell++)
                if (Drowned(cell))
                    for (int way = 0; way < CubeGrid.Ways; way++)
                        if (Next(cell, way) is var n && n >= 0 && (bank[n] || _rise[n] >= _stand[n]) && _stand[n] < _stand[cell])
                        {
                            (_stand[n], bank[n]) = (_stand[cell], true);
                            Build(n, _stand[cell]);
                        }
            // What's built up has sloping sides, under water too, or it would be a wall.
            Fall(built, along, null);
            for (int cell = 0; cell < built.Length; cell++) if (_rise[cell] < built[cell]) _rise[cell] = Math.Max(_rise[cell], _held[cell] ? Math.Min(built[cell], _height[cell]) : built[cell]);
            Fall(_stand, along, _rise);
        }

        /// Has heights spread to the points round them, falling so much for each. No higher than some others, if there are any, and those already higher stay as they are.
        private void Fall(float[] heights, float along, float[]? most)
        {
            for (int back = 0; back < 2; back++)
                for (int k = 0; k < heights.Length; k++)
                {
                    int cell = back == 0 ? k : heights.Length - 1 - k;
                    float height = heights[cell];
                    if (most != null && most[cell] < height) continue;
                    for (int i = 0; i < 4; i++)
                    {
                        int way = back == 0 ? 4 + i : i;
                        if (Next(cell, way) is var n && n >= 0) height = Math.Max(height, heights[n] - ((way & 1) == 0 ? along : along * 1.4142f));
                    }
                    heights[cell] = most == null ? height : Math.Min(height, most[cell]);
                }
        }

        /// Everywhere within so many points of a reach, and how far away it is.
        private void Near(Reach reach, float far, Action<int, float> each)
        {
            // Leaning makes the way there longer in columns and rows.
            float across = far * MathF.Sqrt(_shape.Lean * _shape.Lean + _shape.Down * _shape.Down) / (_shape.Across * _shape.Down), down = far / _shape.Down;
            int left = (int)Math.Max(Math.Min(reach.Column, reach.ToColumn) - across, 0), right = (int)Math.Min(Math.Max(reach.Column, reach.ToColumn) + across + 1, _size - 1);
            int top = (int)Math.Max(Math.Min(reach.Row, reach.ToRow) - down, 0), bottom = (int)Math.Min(Math.Max(reach.Row, reach.ToRow) + down + 1, _size - 1);
            for (int r = top; r <= bottom; r++)
                for (int c = left; c <= right; c++)
                    if (reach.At(c, r, _shape).Away is var away && away <= far) each(r * _size + c, away);
        }

        /// Marks the way that water takes along the rivers, point by point, and where they cross the square's edges.
        /// Later reaches are further down, so going over marks already made can never lead water in a circle. Where a stream comes across a much bigger river, it joins it:
        /// the river would run off along the stream's course otherwise, and stand behind its higher ground.
        private void Lead(List<(int Cell, bool In)> gates)
        {
            Array.Fill(_led, PlanetLand.Nowhere);
            var crossings = new Dictionary<int, (bool In, float Flow)>();
            var corners = new Dictionary<int, float>();
            foreach (Reach reach in _reaches)
            {
                bool Joins(int cell) => _led[cell] != PlanetLand.Nowhere && _full.TryGetValue(cell, out float its) && its > reach.Flow * 1.5f;
                int c = (int)MathF.Round(reach.Column), r = (int)MathF.Round(reach.Row), toC = (int)MathF.Round(reach.ToColumn), toR = (int)MathF.Round(reach.ToRow);
                if ((uint)c < (uint)_size && (uint)r < (uint)_size) _more[r * _size + c] = _more.GetValueOrDefault(r * _size + c) + reach.More;
                while (c != toC || r != toR)
                {
                    // Never aslant: other water could slip across between the two points.
                    bool along = Math.Abs(toC - c) >= Math.Abs(toR - r);
                    int sc = along ? Math.Sign(toC - c) : 0, sr = along ? 0 : Math.Sign(toR - r);
                    bool from = (uint)c < (uint)_size && (uint)r < (uint)_size, to = (uint)(c + sc) < (uint)_size && (uint)(r + sr) < (uint)_size;
                    int cell = r * _size + c, next = (r + sr) * _size + c + sc;
                    byte way = 0;
                    while (CubeGrid.Across[way] != sc || CubeGrid.Down[way] != sr) way++;
                    c += sc;
                    r += sr;
                    if (from && Joins(cell)) continue;
                    if (from) _full[cell] = Math.Max(_full.GetValueOrDefault(cell), reach.Flow);
                    if (from && to)
                    {
                        _led[cell] = way;
                        if (crossings.TryGetValue(cell, out var was) && !was.In)
                        {
                            crossings.Remove(cell);
                            corners.Remove(cell);
                            _off.Remove(cell);
                        }
                    }
                    else if (from)
                    {
                        _led[cell] = PlanetLand.Nowhere;
                        // It only crosses a corner.
                        if (crossings.TryGetValue(cell, out var was) && was.In) corners[cell] = reach.Flow;
                        crossings[cell] = (false, reach.Flow);
                        _off[cell] = way;
                    }
                    else if (to && !Joins(next)) crossings[next] = (true, reach.Flow);
                }
            }
            // A river that leaves one bigger square for another and comes back could still meet itself.
            var passed = new Dictionary<int, int>();
            int turn = 0;
            for (int start = 0; start < _led.Length; start++)
            {
                if (_led[start] == PlanetLand.Nowhere || passed.ContainsKey(start)) continue;
                turn++;
                int cell = start;
                while (_led[cell] != PlanetLand.Nowhere && passed.TryAdd(cell, turn)) cell += _offsets[_led[cell]];
                if (_led[cell] != PlanetLand.Nowhere && passed[cell] == turn) _led[cell] = PlanetLand.Nowhere;
            }
            foreach (var (cell, (inward, flow)) in crossings.OrderBy(x => x.Key))
            {
                if (_sea[cell]) continue;
                if (inward) _in.Add((cell, flow));
                else if (corners.TryGetValue(cell, out float through)) _in.Add((cell, through));
                if (inward || corners.ContainsKey(cell)) _enters.Add(cell);
                Gate(gates, cell, inward, (int)Math.Max(Width(flow) / _metres, 3f));
            }
        }

        /// The least water there is at each place on a river's course: what can be followed down to it from where rivers begin, or come in.
        /// Not all of a course has its river. A bend can be cut off where it meets itself, a stream can run into a bigger river that comes across it, and a river can leave its course for lower ground, or reach the sea sooner.
        /// If the rest of the course had its water all the same, there'd be twice as much where they meet again.
        private Dictionary<int, float> Followed()
        {
            var above = new Dictionary<int, (int Ways, float Water)>();
            foreach (int cell in _full.Keys)
                if (_down[cell] != PlanetLand.Nowhere && cell + _offsets[_down[cell]] is var next && _full.ContainsKey(next)) above[next] = (above.GetValueOrDefault(next).Ways + 1, 0f);
            var sure = new Dictionary<int, float>(_full.Count);
            foreach (int start in _full.Keys)
            {
                if (above.ContainsKey(start)) continue;
                // Down from each place that no river runs into, as far as where another that hasn't been followed yet comes in.
                for (int cell = start; ;)
                {
                    float full = _full[cell], its = sure[cell] = _enters.Contains(cell) ? full : Math.Min(above.GetValueOrDefault(cell).Water + _more.GetValueOrDefault(cell), full);
                    if (_down[cell] == PlanetLand.Nowhere || cell + _offsets[_down[cell]] is var next && !_full.ContainsKey(next)) break;
                    cell += _offsets[_down[cell]];
                    var to = above[cell];
                    above[cell] = to = (to.Ways - 1, to.Water + its);
                    if (to.Ways != 0) break;
                }
            }
            return sure;
        }

        /// Has rivers wear through anything that would hold them back, apart from the bigger land's lakes. Otherwise they'd stand in long pools behind every hump on their courses.
        public void Deepen()
        {
            var above = new byte[_led.Length];
            for (int cell = 0; cell < _led.Length; cell++) if (_led[cell] != PlanetLand.Nowhere) above[cell + _offsets[_led[cell]]]++;
            for (int start = 0; start < _led.Length; start++)
            {
                if (_led[start] == PlanetLand.Nowhere || above[start] != 0) continue;
                // Down from each beginning, as far as where another that hasn't been followed yet runs in.
                for (int cell = start; _led[cell] != PlanetLand.Nowhere;)
                {
                    int next = cell + _offsets[_led[cell]];
                    if (!_sea[cell] && !_sea[next] && !OnEdge(next) && !Stands(next))
                    {
                        float bed = Math.Max(Surface(cell) - _metres * 1e-5f, Floor(next));
                        if (bed < _height[next])
                        {
                            _height[next] = bed;
                            for (int way = 0; way < CubeGrid.Ways; way++)
                                if (Next(next, way) is var n && n >= 0 && !OnEdge(n) && !_sea[n] && !Stands(n) && _led[n] == PlanetLand.Nowhere) _height[n] = Math.Min(_height[n], Math.Max(bed + _metres * .5f, Floor(n)));
                        }
                    }
                    cell = next;
                    if (--above[cell] != 0) break;
                }
            }
        }

        /// Lets rivers off their courses where they'd stand well above the ground beside them. Whether any do.
        public bool Spill()
        {
            float most = .5f + _metres * .005f;
            bool Spills(int cell)
            {
                if (_led[cell] == PlanetLand.Nowhere || Stands(cell) || OnEdge(cell)) return false;
                // Out of a pool anywhere, and otherwise only over a cliff that it runs along the top of.
                float drop = _level[cell] > _height[cell] + .4f ? most : Math.Max(most + 1.5f * _metres, 3f * (_level[cell] - _level[cell + _offsets[_led[cell]]]));
                for (int way = 0; way < CubeGrid.Ways; way++) if (Next(cell, way) is var n && n >= 0 && _level[n] < _level[cell] - drop) return true;
                return false;
            }
            var spills = new List<int>();
            for (int cell = 0; cell < _led.Length; cell++)
                // The last such place in each pool along it.
                if (Spills(cell) && cell + _offsets[_led[cell]] is var next && !(_level[next] > _level[cell] - .1f && Spills(next))) spills.Add(cell);
            foreach (int cell in spills) _led[cell] = PlanetLand.Nowhere;
            return spills.Count > 0;
        }

        /// Makes a place where a river crosses the edge, with no other way out beside it.
        private void Gate(List<(int Cell, bool In)> gates, int cell, bool inward, int reach)
        {
            gates.Add((cell, inward));
            int column = cell & (_size - 1), row = cell / _size;
            for (int k = -reach; k <= reach; k++)
            {
                if (row == 0 || row == _size - 1) { if ((uint)(column + k) < (uint)_size) _outlet[cell + k] = false; }
                if (column == 0 || column == _size - 1) { if ((uint)(row + k) < (uint)_size) _outlet[cell + k * _size] = false; }
            }
        }

        // ── beds ──────────────────────────────────────────────────────────────

        /// Metres across, and deep, that a river of so many m³/s has worn its bed.
        private static float Width(float flow) => 5f * MathF.Sqrt(flow);
        private static float Depth(float flow) => .35f * MathF.Pow(flow, .4f);

        /// What Beds gives for places that aren't water.
        private const float Sand = -1f, Boulder = -2f;

        /// Cuts the beds of rivers wide enough to show, and gives how deep the water is in them.
        private float[] Beds()
        {
            var water = new float[_height.Length];
            Courses(water);
            // Then the streams that found their own way.
            for (int i = _land - 1; i >= 0; i--)
            {
                int cell = _order[i];
                float half = Width(_flow[cell]) / 2f / _metres;
                if (half < .5f || water[cell] != 0f) continue;
                int column = cell & (_size - 1), row = cell / _size, reach = (int)MathF.Ceiling(half * 1.7f);
                float depth = Depth(_flow[cell]), top = _level[cell] - (Lake(cell) ? 0f : .15f * depth);
                if (_stand != null) top = Math.Max(top, _stand[cell]);
                for (int r = Math.Max(row - reach, 0); r <= Math.Min(row + reach, _size - 1); r++)
                    for (int c = Math.Max(column - reach, 0); c <= Math.Min(column + reach, _size - 1); c++)
                    {
                        int at = r * _size + c;
                        // Not zero is a bigger river's bed, unless it's another piece of this one's.
                        if (_sea[at] || water[at] < 0f) continue;
                        float away = MathF.Sqrt((r - row) * (r - row) + (c - column) * (c - column)) / half;
                        if (away <= 1f)
                        {
                            // Not above lower ground beside it.
                            float its = Math.Min(top, _level[at]), bed = its - depth * (1f - away * away * .85f);
                            if (_height[at] <= bed) continue;
                            _height[at] = bed;
                            water[at] = Math.Max(water[at], its - bed);
                        }
                        // The banks slope up from it.
                        else if (away < 1.7f && water[at] == 0f) _height[at] = Math.Min(_height[at], top + .1f + (away - 1f) * half * _metres * .45f);
                    }
            }
            return water;
        }

        /// Whether a river has left its course here for another way, and isn't still between its banks.
        private bool Left(Reach reach, float half)
        {
            bool Gone(float column, float row) =>
                (int)MathF.Round(column) is var c && (int)MathF.Round(row) is var r && (uint)c < (uint)_size && (uint)r < (uint)_size && !_sea[r * _size + c] && _flow[r * _size + c] < reach.Flow * .5f;
            if (!Gone(reach.Column, reach.Row) && !Gone(reach.ToColumn, reach.ToRow)) return false;
            float most = 0f;
            Near(reach, half, (at, _) => most = Math.Max(most, _flow[at]));
            return most < reach.Flow * .5f;
        }

        /// The beds of the rivers that Valleys follows: deep on the outside of a bend, with a sandbank on the inside.
        private void Courses(float[] water)
        {
            var near = new float[_height.Length];
            var which = new int[_height.Length];
            for (int i = 0; i < _reaches.Count; i++)
            {
                float half = Width(_reaches[i].Flow) / 2f / _metres;
                if (half < .5f || Left(_reaches[i], half)) continue;
                int index = i + 1;
                Near(_reaches[i], half * 1.7f, (at, away) =>
                {
                    away /= half;
                    // Where a stream joins a river, the river's bed goes over the stream's.
                    bool closer = which[at] == 0 || (away <= 1f && near[at] <= 1f && _reaches[which[at] - 1].Flow is var other && other != _reaches[index - 1].Flow ? _reaches[index - 1].Flow > other : away < near[at]);
                    if (closer) (near[at], which[at]) = (away, index);
                });
            }
            Parallel.For(0, _size, Limit, row =>
            {
                for (int column = 0; column < _size; column++)
                {
                    int at = row * _size + column;
                    if (which[at] == 0 || _sea[at]) continue;
                    Reach reach = _reaches[which[at] - 1];
                    var (_, level, turn, side) = reach.At(column, row, _shape);
                    float width = Width(reach.Flow), half = width / 2f / _metres, depth = Depth(reach.Flow), away = near[at];
                    // Down with the ground, where that's lower than the bigger land has the river: it would be left standing on a wall. But not below what holds a lake in.
                    if (away <= 1f) level = Math.Min(level, _level[at]);
                    float top = level - .15f * depth;
                    if (_stand != null) top = Math.Max(top, _stand[at]);
                    if (Lake(at) && (_level[at] > top + .5f || Stands(at))) continue;
                    // Which side of the middle this is: 1 at the bank on the inside of the bend, and -1 at the one on the outside.
                    float inner = Math.Clamp(side / half, -1.7f, 1.7f) * MathF.Sign(turn);
                    float sandy = Math.Clamp((width / _metres - 5f) / 5f, 0f, 1f) * reach.Gentle, sharp = Math.Clamp(MathF.Abs(turn) * 5f - .1f, 0f, 1f) * sandy;
                    if (away <= 1f)
                    {
                        float deep = 1f - .85f * away * away - sharp * (inner > 0f ? 1.25f * Ease((inner + .05f) / .7f) : -.5f * Ease(-inner));
                        // Banks in midstream, where it's wide.
                        if (sandy > 0f && width > 20f) deep -= sandy * 1.25f * Ease((SpotOf(column, row, width * .9f, _world.Seed + 3301) - .33f) / .2f) * (1f - away * away);
                        _height[at] = deep > 0f ? top - depth * deep : top - Math.Max(deep, -.6f) * depth * .4f;
                        water[at] = depth * deep > .03f ? depth * deep : Sand;
                    }
                    else
                    {
                        float slope = .45f - .37f * sharp * Math.Clamp(inner, 0f, 1f), height = top + .1f + (sharp * Math.Clamp(inner, 0f, 1f)) * .06f * depth + (away - 1f) * half * _metres * slope;
                        if (_height[at] <= height) continue;
                        _height[at] = height;
                        if (sharp * inner > .3f && height < top + depth * .45f) water[at] = Sand;
                    }
                }
            });
        }

        /// Rivers lie a little lower than their banks, and lakes don't. Has the water slope evenly from one to the other, and not step down.
        private void Slope(float[] water, bool[] lakes, float[] uncut)
        {
            float least = Math.Min(.02f * _metres, .2f);
            // The highest first.
            var heap = new Heap(1 << 12);
            void Reach(int cell, float top)
            {
                for (int way = 0; way < CubeGrid.Ways; way++)
                {
                    int next = Next(cell, way);
                    if (next < 0 || _sea[next] || lakes[next]) continue;
                    // No higher than the ground that the bed was cut in holds it.
                    float its = Math.Min(top - ((way & 1) == 0 ? least : least * 1.4142f), Math.Min(_level[next], uncut[next] + .3f)), deep = its - _height[next];
                    if (deep <= .03f || deep <= water[next] + .01f) continue;
                    water[next] = deep;
                    heap.Push(-its, next);
                }
            }
            for (int cell = 0; cell < lakes.Length; cell++) if (lakes[cell]) Reach(cell, _level[cell]);
            while (heap.Count > 0) if (heap.Pop() is var cell) Reach(cell, _height[cell] + water[cell]);
        }

        private static float Ease(float t)
        {
            t = Math.Clamp(t, 0f, 1f);
            return t * t * (3f - 2f * t);
        }

        // ── boulders ──────────────────────────────────────────────────────────

        /// Puts boulders under cliffs, in steep streams, and here and there on hard ground.
        private void Boulders(float[] water, bool[] lakes)
        {
            if (_metres > 2.5f) return;
            // How lately something could have fallen here from a cliff.
            var fall = new byte[_height.Length];
            int less = (int)Math.Ceiling(255 * _metres / 45);
            for (int i = _land - 1; i >= 0; i--)
            {
                int cell = _order[i];
                if (_down[cell] == PlanetLand.Nowhere) continue;
                int next = cell + _offsets[_down[cell]];
                int here = (_height[cell] - _height[next]) / ((_down[cell] & 1) == 0 ? _metres : _metres * 1.4142f) > 1.1f ? 255 : fall[cell];
                if (here - less > fall[next]) fall[next] = (byte)(here - less);
            }
            // At most one in every 6 m or so, on a grid that's fixed to the planet.
            long apart = Math.Max((long)Math.Round(6 / _metres), 1), left = (long)_frame.Left, top = (long)_frame.Top;
            for (long j = top / apart; j <= (top + _size - 1) / apart; j++)
                for (long i = left / apart; i <= (left + _size - 1) / apart; i++)
                {
                    ulong rng = Mix((ulong)i * 0x9E3779B97F4A7C15 ^ (ulong)j * 0xC2B2AE3D27D4EB4F ^ (ulong)(uint)_world.Seed ^ (ulong)_frame.Square.Face << 40);
                    float One() => ((rng = Mix(rng)) >> 40) / 16777216f;
                    float column = (i * apart - left) + One() * apart, row = (j * apart - top) + One() * apart, chance = One(), big = One(), turn = One() * MathF.PI, lean = .7f + .3f * One();
                    int c = (int)MathF.Round(column), r = (int)MathF.Round(row), at = r * _size + c, edge = (int)(5 / _metres) + 1;
                    if (c < edge || r < edge || c >= _size - edge || r >= _size - edge || _sea[at] || lakes[at] || _held[at] && water[at] == 0f) continue;
                    float fallen = fall[at] / 255f, likely = .002f + .5f * fallen * fallen + (_hard[at] > 160 ? .008f : 0f);
                    if (_flow[at] > .1f)
                    {
                        // A stream that drops at least 1 in 25.
                        int to = at, steps = 0;
                        while (steps < 12 && _down[to] != PlanetLand.Nowhere) { to += _offsets[_down[to]]; steps++; }
                        if (steps > 0 && (_level[at] - _level[to]) / (steps * _metres) > .04f) likely += .45f;
                    }
                    if (chance > likely) continue;
                    float radius = (.6f + 2.1f * big * big * big) * (1f + .5f * fallen), high = radius * (.75f + .3f * lean), foot = _height[at] - radius * .25f;
                    var (sin, cos) = MathF.SinCos(turn);
                    int reach = (int)MathF.Ceiling(radius / lean / _metres);
                    for (int y = -reach; y <= reach; y++)
                        for (int x = -reach; x <= reach; x++)
                        {
                            float dx = (c + x - column) * _metres, dy = (r + y - row) * _metres, u = (dx * cos + dy * sin) * lean, v = (dy * cos - dx * sin) / lean, d = (u * u + v * v) / (radius * radius);
                            int p = at + y * _size + x;
                            if (d >= 1f || _sea[p] || lakes[p]) continue;
                            // Flat faces rather than a ball.
                            float height = foot + high * MathF.Min(MathF.Sqrt(1f - d) * 1.15f, .8f + .15f * u / radius);
                            if (height <= _height[p]) continue;
                            float wet = water[p] > 0f ? _height[p] + water[p] - height : 0f;
                            _height[p] = height;
                            water[p] = wet > .03f ? wet : Boulder;
                        }
                }

            static ulong Mix(ulong v)
            {
                v = (v ^ v >> 30) * 0xBF58476D1CE4E5B9;
                v = (v ^ v >> 27) * 0x94D049BB133111EB;
                return v ^ v >> 31;
            }
        }
    }
}
