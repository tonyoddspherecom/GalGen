using System.Runtime.InteropServices;
using System.Security.Cryptography;
using UniverseGen.Generation;
using UniverseGen.Models;

namespace UniverseGen.Tests;

public class PatchTests
{
    private static readonly PatchGenerator Generator = new();
    private static readonly StarSystemBody Home = new("Test b", BodyType.Terrestrial, AtmosphereType.Breathable, SurfaceType.Mountainous, .8f, 1f, 1f, 288f, 1f, 0, false, true);

    private static readonly Lazy<PlanetLand> Planet = new(() => new LandGenerator().Generate(Home, 256, threads: 4)!);
    /// How many squares there are along a face, from big ones to small: with points 4 km, 400 m, 40 m and 2 m apart.
    private const int Lands = 9, Grounds = 90, Sites = 900, Banks = 9000;
    private static readonly Dictionary<LandSquare, LandPatch> Made = [];

    /// A square, and any bigger ones it's made from.
    private static LandPatch Make(LandSquare square)
    {
        if (Made.TryGetValue(square, out LandPatch? made)) return made;
        if (square.Across == Lands) return Made[square] = Generator.Generate(Home, Planet.Value, square, threads: 4);
        return Made[square] = Generator.Generate(Home, From(square), square, threads: 4);
    }

    private static LandPatch[] From(LandSquare square) => [.. square.Needs(square.Across == Banks ? Sites : square.Across / 10, 256).Select(Make)];

    /// The square there that's so many times smaller.
    private static LandSquare In(LandPatch land, int point, int across, int size = 256)
    {
        var (x, y, z) = land.Direction(point);
        return LandSquare.At(x, y, z, across, size);
    }

    /// Around a big river, about 1,000 km across.
    private static readonly Lazy<LandPatch> Land = new(() =>
    {
        PlanetLand planet = Planet.Value;
        int river = Enumerable.Range(0, planet.Grid.Count).First(c => PlanetLand.ByteToFlow(planet.Flow[c]) is > 2000 and < 4000 && planet.Heights[c] is > 100 and < 1500 && planet.Ground[c] is not (GroundType.Ice or GroundType.Water));
        var (x, y, z) = planet.Grid.Direction(river);
        return Make(LandSquare.At(x, y, z, Lands, 256));
    });
    private static readonly Lazy<LandPatch> Ground = new(() => Make(In(Land.Value, Best(Land.Value, p => Land.Value.Sea[p] ? 0 : PlanetLand.ByteToFlow(Land.Value.Flow[p])), Grounds)));
    private static readonly Lazy<LandPatch> Site = new(() => Make(In(Ground.Value, Best(Ground.Value, p => Steep(Ground.Value, p)), Sites)));
    private static int Best(LandPatch land, Func<int, float> how) => Enumerable.Range(0, land.Heights.Length).MaxBy(how);
    private static float Steep(LandPatch land, int p) => p % land.Size == 0 || land.Sea[p] || land.Ground[p] is GroundType.Ice or GroundType.Water ? 0f : MathF.Abs(land.Heights[p] - land.Heights[p - 1]);
    private static LandPatch[] All => [Land.Value, Ground.Value, Site.Value];

    private static readonly int[] Across = [1, 1, 0, -1, -1, -1, 0, 1], Down = [0, 1, 1, 1, 0, -1, -1, -1];
    private static float Top(LandPatch land, int point) => land.Sea[point] ? 0f : land.Heights[point] + land.Cover[point];

    /// The point that water goes on to, or -1 where it leaves the square or stops.
    private static int On(LandPatch land, int point)
    {
        int way = land.Downstream[point];
        if (way == PlanetLand.Nowhere) return -1;
        int x = point % land.Size + Across[way], y = point / land.Size + Down[way];
        return (uint)x < (uint)land.Size && (uint)y < (uint)land.Size ? y * land.Size + x : -1;
    }

    [Fact]
    public void Water_from_everywhere_reaches_the_sea_or_an_edge_or_dries_up()
    {
        foreach (LandPatch land in All)
        {
            var fine = new bool[land.Heights.Length];
            var way = new List<int>();
            for (int start = 0; start < fine.Length; start++)
            {
                way.Clear();
                for (int point = start; !fine[point] && !land.Sea[point]; )
                {
                    way.Add(point);
                    Assert.True(way.Count <= fine.Length, "Water runs in a circle");
                    if (On(land, point) is var on && on >= 0) { point = on; continue; }
                    int x = point % land.Size, y = point / land.Size;
                    // Inland it only stops in lakes that dry up, and at the bottom of hollows.
                    Assert.True(x == 0 || y == 0 || x == land.Size - 1 || y == land.Size - 1 || land.Downstream[point] == PlanetLand.Nowhere
                        && Enumerable.Range(0, 8).All(way => land.Heights[point] <= Top(land, (y + Down[way]) * land.Size + x + Across[way]) + .5f), $"Water stops at {x}, {y} of {land.Square}, at {land.Heights[point]} under {land.Cover[point]} of {land.Ground[point]}");
                    break;
                }
                foreach (int point in way) fine[point] = true;
            }
        }
    }

    [Fact]
    public void Streams_join_and_never_cross()
    {
        PlanetLand planet = Planet.Value;
        var lands = All.Select(l => (l.Size, Faces: 1, l.Downstream)).Append((planet.Grid.Size, 6, planet.Downstream));
        foreach (var (size, faces, ways) in lands)
            for (int point = 0; point < faces * size * size; point++)
            {
                if (point % size == size - 1 || point / size % size == size - 1) continue;
                // One aslant between two of four points, and another between the other two.
                bool one = ways[point] == 1 || ways[point + size + 1] == 5, two = ways[point + 1] == 3 || ways[point + size] == 7;
                Assert.False(one && two, $"Streams cross at {point % size}, {point / size}, of {size}");
            }
    }

    [Fact]
    public void Rivers_come_in_from_the_bigger_land()
    {
        float river = Land.Value.Flow.Max(PlanetLand.ByteToFlow);
        Assert.True(river > 1500, $"The biggest river is only {river} m³/s");
    }

    /// The points along one side of a square, and those just over the edge from them, by which are nearest.
    private static (int Here, int There)[] Edge(LandPatch one, LandPatch two, int way)
    {
        int size = one.Size;
        int[] Side(int w) => [.. Enumerable.Range(0, size).Select(i => w switch { 0 => i * size + size - 1, 4 => i * size, 2 => (size - 1) * size + i, _ => i })];
        int[] here = Side(way), there = [];
        double nearest = double.MaxValue;
        foreach (int back in new[] { 0, 2, 4, 6 })
            foreach (bool reversed in new[] { false, true })
            {
                int[] side = Side(back);
                if (reversed) Array.Reverse(side);
                double far = Apart(one, here[0], two, side[0]) + Apart(one, here[^1], two, side[^1]);
                if (far < nearest) (nearest, there) = (far, side);
            }
        return [.. here.Zip(there)];
    }

    private static double Apart(LandPatch one, int a, LandPatch two, int b)
    {
        var (x, y, z) = one.Direction(a);
        var (u, v, w) = two.Direction(b);
        return one.RadiusKm * 1000 * Math.Sqrt((x - u) * (x - u) + (y - v) * (y - v) + (z - w) * (z - w));
    }

    private static void Meet(LandPatch one, LandPatch two, int way)
    {
        int size = one.Size;
        var over = new List<float>();
        var inside = new List<float>();
        var edge = Edge(one, two, way);
        string where = $"{one.Square} and {two.Square}";
        foreach (var (a, b) in edge)
        {
            Assert.InRange(Apart(one, a, two, b), one.Metres * .6, one.Metres * 1.2);
            over.Add(MathF.Abs(Top(one, a) - Top(two, b)));
            inside.Add(MathF.Abs(Top(one, a) - Top(one, a - Down[way] * size - Across[way])));
        }
        over.Sort();
        inside.Sort();
        // The step from one to the other is like any other step.
        foreach (int part in new[] { size / 2, size * 9 / 10 })
            Assert.True(over[part] <= inside[part] * 1.6f + one.Metres * .02f, $"{over[part]} m over the edge, {inside[part]} m inside: {where}");
        // Big rivers that leave one are in the other.
        // Smaller streams than the bigger land's rivers find their own way, and can sink.
        double wide = one.Square.Across == Lands ? 25_000 : one.Metres * 10;
        float big = (float)(wide * wide * 10 / 3.156e7) * 1.5f;
        foreach (bool back in new[] { false, true })
            for (int i = 6; i < size - 6; i++)
            {
                var (from, to) = back ? (two, one) : (one, two);
                int point = back ? edge[i].There : edge[i].Here;
                float flow = PlanetLand.ByteToFlow(from.Flow[point]);
                if (from.Sea[point] || flow < big || On(from, point) >= 0) continue;
                Assert.True(Enumerable.Range(i - 6, 13).Select(k => back ? edge[k].Here : edge[k].There).Any(p => to.Sea[p] || to.Cover[p] > 0 || PlanetLand.ByteToFlow(to.Flow[p]) > flow * .2f), $"A river of {flow} m³/s stops at {i}, between {where}");
            }
    }

    [Fact]
    public void Squares_meet_in_the_same_bigger_one()
    {
        foreach (LandPatch one in new[] { Ground.Value, Site.Value })
            foreach (int way in new[] { 0, 2 }) Meet(one, Make(one.Square.Next(way)!.Value), way);
    }

    [Fact]
    public void Squares_meet_across_bigger_ones()
    {
        // The Land's corner: the Grounds and Sites on each side of it are made from different ones.
        LandSquare land = Land.Value.Square;
        LandSquare Corner(int across) => new(land.Face, (land.Column + 1) * (across / Lands) - 1, (land.Row + 1) * (across / Lands) - 1, across, 256);
        foreach (int across in new[] { Lands, Grounds, Sites })
            foreach (int way in new[] { 0, 2 }) Meet(Make(Corner(across)), Make(Corner(across).Next(way)!.Value), way);
        // Where a river crosses from one to the next.
        LandPatch one = Land.Value;
        int[] edge = [.. Enumerable.Range(8, 240).SelectMany(i => new[] { i * 256 + 255, i * 256, 255 * 256 + i, i }).Where(p => !one.Sea[p] && On(one, p) < 0 && one.Downstream[p] != PlanetLand.Nowhere)];
        int river = edge.MaxBy(p => PlanetLand.ByteToFlow(one.Flow[p])), side = river % 256 == 255 ? 0 : river % 256 == 0 ? 4 : river / 256 == 255 ? 2 : 6;
        LandPatch bank = Make(In(one, river, Grounds));
        Meet(bank, Make(bank.Square.Next(side)!.Value), side);
    }

    [Fact]
    public void Rivers_go_on_from_one_Land_to_the_next()
    {
        int cross = 0, lost = 0, sunk = 0;
        for (int at = 0; at < 36; at++)
        {
            LandPatch one = Make(new LandSquare(Land.Value.Square.Face, at % 6 + 1, at / 6 + 1, Lands, 256));
            float least = one.Metres * one.Metres * 3 / 3.156e7f * 1.5f;
            foreach (int way in new[] { 0, 2, 4, 6 })
            {
                LandPatch two = Make(one.Square.Next(way)!.Value);
                var edge = Edge(one, two, way);
                for (int i = 6; i < 250; i++)
                {
                    int point = edge[i].Here;
                    float flow = PlanetLand.ByteToFlow(one.Flow[point]);
                    if (one.Sea[point] || flow < least || On(one, point) >= 0) continue;
                    if (one.Downstream[point] == PlanetLand.Nowhere) { if (one.Ground[point] != GroundType.Ice) sunk++; continue; }
                    cross++;
                    if (!Enumerable.Range(i - 6, 13).Select(k => edge[k].There).Any(p => two.Sea[p] || PlanetLand.ByteToFlow(two.Flow[p]) > flow * .5f)) lost++;
                }
            }
        }
        // Now and then there's nowhere lower for one to go.
        Assert.True(cross > 100 && lost <= cross / 50 && sunk <= cross / 15, $"Of {cross}, {lost} are lost, and {sunk} sink");
    }

    /// Whichever way the streams that feed them run.
    [Fact]
    public void Rivers_have_as_much_water_as_in_the_bigger_land()
    {
        LandPatch big = Ground.Value, small = River.Value;
        float least = 1.5f * Math.Max(.05f, big.Metres * big.Metres * 3 / 3.156e7f);
        int rivers = 0, dry = 0;
        for (int point = 0; point < big.Flow.Length; point++)
        {
            float flow = PlanetLand.ByteToFlow(big.Flow[point]);
            var (x, y, z) = big.Direction(point);
            if (big.Sea[point] || flow < least || LandSquare.At(x, y, z, Sites, 256) != small.Square) continue;
            var (_, column, row) = CubeGrid.Locate(x, y, z);
            int c = (int)(column * Sites * 256) - small.Square.Column * 256, r = (int)(row * Sites * 256) - small.Square.Row * 256;
            // Its bends can take it some way off.
            const int near = 40;
            if (c < near || r < near || c >= 256 - near || r >= 256 - near) continue;
            rivers++;
            float most = 0f;
            for (int j = r - near; j <= r + near; j++)
                for (int i = c - near; i <= c + near; i++) most = Math.Max(most, small.Sea[j * 256 + i] ? flow : PlanetLand.ByteToFlow(small.Flow[j * 256 + i]));
            if (most < flow * .9f) dry++;
        }
        Assert.True(rivers > 3 && dry == 0, $"{dry} of {rivers} are short of water");
    }

    [Fact]
    public void Squares_meet_across_faces()
    {
        // Every edge of the cube, from both sides. Not all have land, but there's always sea or land that has to be level.
        for (int face = 0; face < 6; face++)
            foreach (int way in new[] { 0, 2, 4, 6 })
            {
                var one = new LandSquare(face, way == 0 ? Lands - 1 : way == 4 ? 0 : 4, way == 2 ? Lands - 1 : way == 6 ? 0 : 4, Lands, 256);
                Meet(Make(one), Make(one.Next(way)!.Value), way);
            }
        // The corners, where three faces meet, on ever smaller squares.
        foreach (int across in new[] { Lands, Grounds, Sites })
            for (int face = 0; face < 6; face += 3)
            {
                var one = new LandSquare(face, across - 1, 0, across, 256);
                Assert.Null(one.Next(7));
                Meet(Make(one), Make(one.Next(0)!.Value), 0);
                Meet(Make(one), Make(one.Next(6)!.Value), 6);
            }
    }

    [Fact]
    public void Every_square_is_next_to_those_next_to_it()
    {
        foreach (int across in new[] { 1, 2, 9 })
            for (int face = 0; face < 6; face++)
                for (int i = 0; i < across * across; i++)
                {
                    var square = new LandSquare(face, i % across, i / across, across, 128);
                    foreach (int way in new[] { 0, 2, 4, 6 })
                    {
                        LandSquare next = Assert.NotNull(square.Next(way));
                        Assert.Contains(square, new[] { 0, 2, 4, 6 }.Select(back => next.Next(back)!.Value));
                    }
                }
    }

    [Fact]
    public void Earth_sized_planets_have_the_usual_squares()
    {
        Assert.InRange(LandSquare.Land(6371, 1, 0, 0).Metres(6371), 450, 550);
        Assert.InRange(LandSquare.Ground(6371, 1, 0, 0).Metres(6371), 22, 28);
        LandSquare site = LandSquare.Site(6371, .3, .5, -.9);
        Assert.InRange(site.Metres(6371), .9, 1.2);
        LandSquare ground = LandSquare.Ground(6371, .3, .5, -.9);
        Assert.Contains(ground, site.Needs(ground.Across, ground.Size));
        Assert.InRange(site.Needs(ground.Across, ground.Size).Count, 1, 4);
    }

    /// Where a river runs high above steep ground beside it, that wears away. The river used to stay where it was, on top of a wall.
    [Fact]
    public void Rivers_do_not_stand_on_walls()
    {
        var steep = new StarSystemBody("e", BodyType.Terrestrial, AtmosphereType.Breathable, SurfaceType.Mountainous, 1f, 1f, 1f, 288f, 1f, 1, false, true);
        PlanetLand planet = new LandGenerator().Generate(steep, 512, 4, 8)!;
        int worst = Enumerable.Range(0, planet.Grid.Count).Where(c => !planet.InSea(c) && PlanetLand.ByteToFlow(planet.Flow[c]) > 100)
            .MaxBy(c => Enumerable.Range(0, CubeGrid.Ways).Max(w => planet.Grid.Next(c, w) is var n && n >= 0 ? planet.Heights[n] - planet.Heights[c] : 0));
        var (x, y, z) = planet.Grid.Direction(worst);
        LandPatch land = Generator.Generate(steep, planet, LandSquare.At(x, y, z, LandSquare.AcrossFace(planet.RadiusKm, LandStep.Land), 1024), 2, 8);
        // Well inside it, or it would take more than one to make the next from.
        int high = Best(land, p => p % land.Size is < 80 or > 943 || p / land.Size is < 80 or > 943 || land.Sea[p] || PlanetLand.ByteToFlow(land.Flow[p]) < 3f ? 0f
            : land.Heights[p] - Enumerable.Range(0, 25).Min(i => land.Heights[p + (i / 5 - 2) * land.Size + i % 5 - 2]));
        LandPatch ground = Generator.Generate(steep, [land], In(land, high, LandSquare.AcrossFace(planet.RadiusKm, LandStep.Ground) * 2, 512), 3, 8);
        Whole(land, (float)((ILand)planet).Metres);
        Whole(ground, land.Metres);
        for (int p = 0; p < ground.Heights.Length - ground.Size; p++)
        {
            if (p % ground.Size == ground.Size - 1) continue;
            double most = Math.Max(Math.Abs(ground.Heights[p + 1] - ground.Heights[p]), Math.Abs(ground.Heights[p + ground.Size] - ground.Heights[p])) / ground.Metres;
            Assert.True(most < 6, $"{most:0.0} metres up for each along, at {p % ground.Size}, {p / ground.Size}");
        }
    }

    /// A river that leaves its course used to run on along it as well, with twice as much water where they met again.
    [Fact]
    public void Rivers_do_not_come_from_nothing()
    {
        Whole(Land.Value, (float)((ILand)Planet.Value).Metres);
        Whole(Ground.Value, Land.Value.Metres);
        Whole(River.Value, Ground.Value.Metres);
        Whole(Site.Value, Ground.Value.Metres);
    }

    private static void Whole(LandPatch land, float from)
    {
        // Up to seven streams that are each too small to follow can meet where a river begins.
        float most = 8f * Math.Max(.05f, from * from * 3 / 3.156e7f);
        var comes = new float[land.Flow.Length];
        for (int point = 0; point < comes.Length; point++) if (On(land, point) is var on && on >= 0) comes[on] += PlanetLand.ByteToFlow(land.Flow[point]);
        for (int row = 3; row < land.Size - 3; row++)
            for (int column = 3; column < land.Size - 3; column++)
            {
                int point = row * land.Size + column;
                float flow = PlanetLand.ByteToFlow(land.Flow[point]);
                Assert.True(flow < most || comes[point] > flow * .45f, $"{flow:0.0} m³/s at {column}, {row} of {land.Square}, where {comes[point]:0.0} comes in");
            }
    }

    /// Lakes near lower ones used to take in the ground between, and stood hundreds of metres above the land beside them.
    [Theory]
    [InlineData(SurfaceType.Mountainous, 1f, 1)]
    [InlineData(SurfaceType.Oceanic, 1.1f, 0)]
    public void Lakes_do_not_hang_above_the_land_beside_them(SurfaceType surface, float orbit, int moons)
    {
        var body = new StarSystemBody("e", BodyType.Terrestrial, AtmosphereType.Breathable, surface, orbit, 1f, 1f, 288f, 1f, moons, false, true);
        PlanetLand planet = new LandGenerator().Generate(body, 512, 4, 8)!;
        ILand whole = planet;
        // Where one lake is the furthest above another that's near it.
        float Above(int cell)
        {
            float most = 0;
            for (int way = 0; way < CubeGrid.Ways; way++)
                if (planet.Grid.Next(cell, way) is var shore && shore >= 0)
                    for (int on = 0; on < CubeGrid.Ways; on++)
                        if (planet.Grid.Next(shore, on) is var other && other >= 0 && !float.IsNaN(whole.Lake(other))) most = Math.Max(most, whole.Lake(cell) - whole.Lake(other));
            return most;
        }
        int high = Enumerable.Range(0, planet.Grid.Count).Where(c => !float.IsNaN(whole.Lake(c))).MaxBy(Above);
        Assert.True(Above(high) > 100);
        var (x, y, z) = planet.Grid.Direction(high);
        LandPatch land = Generator.Generate(body, planet, LandSquare.At(x, y, z, LandSquare.AcrossFace(planet.RadiusKm, LandStep.Land), 1024), 2, 8);
        Held(land);
        Whole(land, (float)whole.Metres);
        // Well inside it, or it would take more than one to make the next from.
        high = Best(land, p => p % land.Size is < 80 or > 943 || p / land.Size is < 80 or > 943 || !IsLake(land, p) ? -1f
            : Enumerable.Range(0, 81).Max(i => p + (i / 9 - 4) * land.Size + i % 9 - 4 is var q && IsLake(land, q) ? Top(land, p) - Top(land, q) : 0f));
        LandPatch ground = Generator.Generate(body, [land], In(land, high, LandSquare.AcrossFace(planet.RadiusKm, LandStep.Ground) * 2, 512), 3, 8);
        Held(ground);
        Whole(ground, land.Metres);

        static bool IsLake(LandPatch land, int point) => !land.Sea[point] && land.Ground[point] == GroundType.Water && Top(land, point) > land.Uncut[point] + .35f;
        static void Held(LandPatch land)
        {
            int size = land.Size, lakes = 0;
            for (int row = 1; row < size - 1; row++)
                for (int column = 1; column < size - 1; column++)
                {
                    int point = row * size + column;
                    if (!IsLake(land, point)) continue;
                    lakes++;
                    for (int way = 0; way < CubeGrid.Ways; way++)
                    {
                        int beside = (row + Down[way]) * size + column + Across[way];
                        float above = land.Ground[beside] == GroundType.Ice ? 0f : Top(land, point) - Top(land, beside);
                        Assert.True(above < 1f + .1f * land.Metres, $"A lake at {column}, {row} of {land.Square} stands {above:0.0} m above the land beside it");
                    }
                }
            Assert.True(lakes > 500, $"Only {lakes} points of lakes");
        }
    }

    /// The way that water runs through a lake used to stand a little higher than the rest of it. In the next square made from that one it was a lake of its own, with walls through the other to hold it in.
    [Fact]
    public void Lakes_stand_level_and_have_no_walls_in_them()
    {
        PlanetLand planet = Planet.Value;
        ILand whole = planet;
        int lakes = 0;
        for (int cell = 0; cell < planet.Grid.Count; cell++)
        {
            if (float.IsNaN(whole.Lake(cell))) continue;
            lakes++;
            for (int way = 0; way < 4; way++)
                if (planet.Grid.Next(cell, way) is var n && n >= 0 && !float.IsNaN(whole.Lake(n))) Assert.Equal(whole.Lake(cell), whole.Lake(n));
        }
        Assert.True(lakes > 100, $"Only {lakes} cells of lakes");

        // Where the biggest river goes through one, well away from its shores.
        var (x, y, z) = planet.Grid.Direction(Enumerable.Range(0, planet.Grid.Count).MaxBy(c => Deep(whole, c, 1) > 0 ? planet.Flow[c] : -1));
        LandPatch land = Make(LandSquare.At(x, y, z, Lands, 256));
        Level(whole, land, 0);
        LandPatch ground = Make(In(land, Middle(land), Grounds));
        var from = new LandMosaic(ground.Square, From(ground.Square));
        Level(from, ground, 60);
        LandPatch site = Make(In(ground, Middle(ground), Sites));
        Level(new LandMosaic(site.Square, From(site.Square)), site, 20);

        static int Middle(LandPatch land)
        {
            int size = land.Size;
            bool Lake(int p) => !land.Sea[p] && land.Ground[p] == GroundType.Water && land.Cover[p] > 60;
            return Best(land, p => p % size is < 30 or > 225 || p / size is < 30 or > 225 || !Enumerable.Range(0, 25).All(i => Lake(p + (i / 5 - 2) * size + i % 5 - 2)) ? -1 : land.Flow[p]);
        }

        // How deep the bigger land's lake is at a cell and those near it, or 0 if they're not all of one lake.
        static float Deep(ILand from, int cell, int far)
        {
            float lake = from.Lake(cell), deep = lake - from.Height(cell);
            if (float.IsNaN(lake)) return 0f;
            for (int way = 0; way < CubeGrid.Ways; way++)
            {
                int n = cell;
                for (int k = 0; k < far; k++)
                {
                    n = from.Next(n, way);
                    if (n < 0 || from.Lake(n) != lake) return 0f;
                    deep = Math.Min(deep, lake - from.Height(n));
                }
            }
            return deep;
        }

        static void Level(ILand from, LandPatch land, float least)
        {
            int within = 0;
            for (int point = 0; point < land.Heights.Length; point++)
            {
                var (x, y, z) = land.Direction(point);
                var (face, column, row) = CubeGrid.Locate(x, y, z);
                int cell = from.Find(face, column * from.Total, row * from.Total).Cell;
                if (Deep(from, cell, least == 0 ? 1 : 2) <= least || land.Ground[point] == GroundType.Ice) continue;
                // There can be islands in the shallows.
                if (least == 0 && land.Heights[point] > from.Lake(cell) - 1) continue;
                within++;
                Assert.True(MathF.Abs(Top(land, point) - from.Lake(cell)) < .01f, $"{Top(land, point) - from.Lake(cell):0.00} m above the lake at {point % land.Size}, {point / land.Size} of {land.Square}, with {land.Cover[point]:0.0} m of water");
            }
            Assert.True(within > 200, $"Only {within} points of {land.Square} are in lakes");
        }
    }

    private static readonly Lazy<LandPatch> River = new(() => Make(In(Ground.Value, Best(Ground.Value, p => PlanetLand.ByteToFlow(Ground.Value.Flow[p])), Sites)));

    [Fact]
    public void Rivers_wander_and_stay_in_their_beds()
    {
        LandPatch land = River.Value;
        // Where the river comes in: nothing as big runs into it. It may cross the edge more than once, so the longest piece.
        float most = land.Flow.Max(PlanetLand.ByteToFlow);
        int[] big = [.. Enumerable.Range(0, land.Flow.Length).Where(p => !land.Sea[p] && PlanetLand.ByteToFlow(land.Flow[p]) > most * .7f)];
        var fed = big.Select(p => On(land, p)).ToHashSet();
        int Length(int point) { int n = 0; while ((point = On(land, point)) >= 0 && !land.Sea[point]) n++; return n; }
        int point = big.Where(p => !fed.Contains(p)).MaxBy(Length), start = point, dry = 0, steps = 0;
        double far = 0, longest = 0;
        while (On(land, point) is var next && next >= 0 && !land.Sea[point])
        {
            int way = land.Downstream[point];
            far += (way & 1) == 0 ? 1 : 1.4142;
            point = next;
            if (land.Ground[point] is not (GroundType.Water or GroundType.Ice or GroundType.Sand)) dry++;
            steps++;
            int x = point % land.Size - start % land.Size, y = point / land.Size - start / land.Size;
            longest = Math.Max(longest, Math.Sqrt(x * x + y * y));
        }
        Assert.True(steps > 60, $"Only {steps} steps");
        Assert.InRange(dry, 0, steps / 20);
        Assert.InRange(far / longest, 1.12, 4);
    }

    [Fact]
    public void Close_up_there_are_sandbanks_and_boulders()
    {
        LandPatch river = River.Value;
        LandPatch bank = Make(In(river, Best(river, p => PlanetLand.ByteToFlow(river.Flow[p])), Banks, 512));
        Assert.Contains(GroundType.Water, bank.Ground);
        Assert.InRange(bank.Ground.Count(g => g == GroundType.Sand), 200, bank.Ground.Length / 4);

        LandPatch site = Site.Value;
        LandPatch hill = Make(In(site, Best(site, p => Steep(site, p)), Banks, 512));
        // A boulder stands up from the ground on every side.
        int boulders = 0;
        for (int row = 3; row < 509; row++)
            for (int column = 3; column < 509; column++)
            {
                int at = row * 512 + column;
                float height = hill.Heights[at] - .5f;
                if (hill.Ground[at] == GroundType.Rock && height > hill.Heights[at - 3] && height > hill.Heights[at + 3] && height > hill.Heights[at - 3 * 512] && height > hill.Heights[at + 3 * 512]) boulders++;
            }
        Assert.True(boulders > 10, $"{boulders} points on boulders");
    }

    /// Small hills on flat ground make hollows everywhere. Most have been drained, so that nearly all the lakes are the bigger land's.
    [Fact]
    public void Flat_land_is_not_mostly_lakes()
    {
        PlanetLand planet = Planet.Value;
        var lakes = new List<double>();
        for (int face = 0; face < 6; face++)
            for (int at = 0; at < Lands * Lands; at++)
            {
                // Inland, dry on the planet, and flat.
                var square = new LandSquare(face, at % Lands, at / Lands, Lands, 256);
                float low = float.MaxValue, high = float.MinValue;
                bool dry = true;
                for (int i = 0; i < 64 && dry; i++)
                {
                    var (x, y, z) = CubeGrid.Direction(face, (square.Column + (i % 8 + .5) / 8) / Lands, (square.Row + (i / 8 + .5) / 8) / Lands);
                    var (f, column, row) = CubeGrid.Locate(x, y, z);
                    int cell = ((ILand)planet).Find(f, column * planet.Grid.Size, row * planet.Grid.Size).Cell;
                    dry = planet.Heights[cell] > 0 && planet.Ground[cell] is not (GroundType.Water or GroundType.Ice);
                    (low, high) = (Math.Min(low, planet.Heights[cell]), Math.Max(high, planet.Heights[cell]));
                }
                if (!dry || high - low > 1500 || lakes.Count == 4) continue;
                LandPatch land = Make(square);
                lakes.Add(Enumerable.Range(0, land.Heights.Length).Count(p =>
                {
                    if (land.Sea[p] || land.Ground[p] != GroundType.Water || Top(land, p) <= land.Uncut[p] + .35f) return false;      // rivers lie in beds
                    var (x, y, z) = land.Direction(p);
                    var (f, column, row) = CubeGrid.Locate(x, y, z);
                    return planet.Ground[((ILand)planet).Find(f, column * planet.Grid.Size, row * planet.Grid.Size).Cell] != GroundType.Water;
                }) / (double)land.Heights.Length);
            }
        Assert.NotEmpty(lakes);
        // Undrained it's .31. These squares are so small that much of each is near its edges, which can't be cut through: at full size it's a few hundredths.
        Assert.True(lakes.Average() < .18, string.Join(", ", lakes.Select(l => l.ToString("0.000"))));
    }

    /// The planet's cells that are like this and have others all round them, spread over it.
    private static IEnumerable<int> Cells(Func<PlanetLand, int, bool> like)
    {
        PlanetLand planet = Planet.Value;
        return Enumerable.Range(0, planet.Grid.Count).Select(i => (int)((long)i * 7919 % planet.Grid.Count)).Where(c => like(planet, c));
    }

    private static bool Icy(PlanetLand planet, int cell) => planet.Ground[cell] == GroundType.Ice && planet.Cover[cell] > 100 && planet.Downstream[cell] != PlanetLand.Nowhere;

    /// Ice flows until its top is even, whatever is under it.
    [Fact]
    public void Ice_is_smooth_on_top()
    {
        var (x, y, z) = Planet.Value.Grid.Direction(Cells((planet, c) => Icy(planet, c) && Enumerable.Range(0, 8).All(way => planet.Grid.Next(c, way) is var n && n >= 0 && Icy(planet, n))).First());
        LandPatch land = Make(LandSquare.At(x, y, z, Lands, 256)), ground = Make(LandSquare.At(x, y, z, Grounds, 256));
        foreach (LandPatch patch in new[] { land, ground })
        {
            int size = patch.Size, count = 0;
            double top = 0, bed = 0;
            for (int point = size; point < patch.Heights.Length - size; point++)
            {
                if (point % size is 0 or 255 || new[] { 0, 1, -1, size, -size }.Any(way => patch.Sea[point + way] || patch.Ground[point + way] != GroundType.Ice)) continue;
                double Bend(Func<int, float> height) => Math.Abs(height(point - 1) + height(point + 1) + height(point - size) + height(point + size) - 4 * height(point));
                top += Bend(p => Top(patch, p));
                bed += Bend(p => patch.Heights[p]);
                count++;
            }
            Assert.True(count > 1000, $"Only {count} points of ice");
            Assert.True(top < bed * .5, $"The top of the ice is {top / bed:0.00} as rough as the ground under it");
        }
    }

    /// So small that the planet's points are nearly as close together as a real one's.
    private static readonly StarSystemBody Small = new("Small b", BodyType.Terrestrial, AtmosphereType.Breathable, SurfaceType.Mountainous, .8f, 1f, .2f, 300f, 1f, 0, false, true);
    private static readonly Lazy<PlanetLand> SmallPlanet = new(() => new LandGenerator().Generate(Small, 256, threads: 4)!);

    /// Where the air takes more water than there is, hollows have no way out. Nothing cuts one through the hills round them.
    [Fact]
    public void Water_cuts_no_trenches_out_of_dry_hollows()
    {
        ILand planet = SmallPlanet.Value;
        foreach (var (column, row) in new[] { (3, 0), (8, 7) })
        {
            LandPatch land = Generator.Generate(Small, SmallPlanet.Value, new LandSquare(0, column, row, Lands, 256), threads: 4);
            int deep = 0;
            for (int point = 0; point < land.Heights.Length; point++)
            {
                if (land.Sea[point]) continue;
                var (x, y, z) = land.Direction(point);
                var (face, c, r) = CubeGrid.Locate(x, y, z);
                // All the planet's land within two cells.
                var near = new HashSet<int> { planet.Find(face, c * planet.Total, r * planet.Total).Cell };
                for (int ring = 0; ring < 2; ring++)
                    foreach (int cell in near.ToArray())
                        for (int way = 0; way < 8; way++) if (planet.Next(cell, way) is var n && n >= 0) near.Add(n);
                if (near.Min(planet.Height) - land.Uncut[point] > 250) deep++;
            }
            // When lakes that dry up were drained, it was over 2,000.
            Assert.True(deep < 600, $"{deep} points are far below all the land around them");
        }
    }

    [Fact]
    public void There_is_no_open_water_where_it_always_freezes()
    {
        LandPatch land = Generator.Generate(Small, SmallPlanet.Value, new LandSquare(3, 6, 4, Lands, 256), threads: 4);
        var world = new WorldGenerator.World(Small);
        // Rivers lie in beds, and still run in summer.
        Assert.DoesNotContain(Enumerable.Range(0, land.Heights.Length), p => !land.Sea[p] && land.Ground[p] == GroundType.Water && Top(land, p) > land.Uncut[p] + .35f
            && world.Heat((float)land.Direction(p).Y, Top(land, p)) < 261f);
    }

    [Fact]
    public void It_keeps_to_the_bigger_land()
    {
        foreach (var (small, big) in new[] { (Ground.Value, Land.Value), (Site.Value, Ground.Value) })
        {
            float range = big.Heights.Max() - big.Heights.Min();
            var land = new LandMosaic(small.Square, From(small.Square));
            double apart = 0;
            for (int point = 0; point < small.Heights.Length; point++)
            {
                var (x, y, z) = small.Direction(point);
                var (face, column, row) = CubeGrid.Locate(x, y, z);
                apart += Math.Abs(small.Heights[point] - land.Height(land.Find(face, column * land.Total, row * land.Total).Cell));
            }
            Assert.InRange(apart / small.Heights.Length, 0, range * .08);
        }
    }

    [Fact]
    public void It_must_be_on_the_planet_finer_and_have_all_it_needs()
    {
        LandPatch land = Land.Value;
        LandSquare square = Ground.Value.Square;
        Assert.Throws<ArgumentOutOfRangeException>(() => Generator.Generate(Home, [land], square with { Column = Grounds }));
        Assert.Throws<ArgumentOutOfRangeException>(() => Generator.Generate(Home, [land], square with { Row = -1 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => Generator.Generate(Home, From(square), square with { Size = 200 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => Generator.Generate(Home, [land], land.Square));
        Assert.Throws<ArgumentException>(() => Generator.Generate(Home, [], square));
        LandSquare corner = new(land.Square.Face, land.Square.Column * 10, land.Square.Row * 10, Grounds, 256);
        Assert.Throws<ArgumentException>(() => Generator.Generate(Home, [land], corner));
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        Assert.Throws<OperationCanceledException>(() => Generator.Generate(Home, From(square), square, cancellationToken: stop.Token));
    }

    /// The same on any number of processors, and whatever other squares it's given, and the same as it was. If you meant to change it, put the new hash here.
    [Fact]
    public void Land_does_not_change_by_accident()
    {
        static string Hash(LandPatch land)
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            hash.AppendData(MemoryMarshal.AsBytes<float>(land.Heights));
            hash.AppendData(MemoryMarshal.AsBytes<float>(land.Cover));
            hash.AppendData(land.Flow);
            hash.AppendData(land.Downstream);
            hash.AppendData(MemoryMarshal.AsBytes<GroundType>(land.Ground));
            return Convert.ToHexString(hash.GetHashAndReset())[..32];
        }
        string one = Hash(Site.Value);
        Assert.Equal(one, Hash(Generator.Generate(Home, [.. From(Site.Value.Square), .. Made.Values.Where(p => p.Square.Across == Grounds).Take(3)], Site.Value.Square, threads: 1)));
        Assert.Equal("A93410079B69441944B0AA9F05FBD4C0", one);
    }
}
