// A page for trying the library on your own computer: change a galaxy, click it to see its stars, and turn their planets round.
//   dotnet run --project UniverseGen.Preview
//   dotnet run --project UniverseGen.Preview -- --port 24751 --no-browser
// It's a look at what the library makes, not a server to build on: it hands its own page pictures and lists, and only answers this computer.
using System.Diagnostics;
using System.Numerics;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using UniverseGen.Generation;
using UniverseGen.Models;
using UniverseGen.Preview;

int port = 24750;
int at = Array.IndexOf(args, "--port");
if (at >= 0 && !(at + 1 < args.Length && int.TryParse(args[at + 1], out port) && port is > 0 and < 65536))
{
    Console.Error.WriteLine("--port needs a number after it, from 1 to 65535.");
    return 1;
}

WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
builder.Logging.ClearProviders();
builder.WebHost.ConfigureKestrel(k => k.ListenLocalhost(port));
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
WebApplication app = builder.Build();

app.Use(async (context, next) =>
{
    // By any other name, it's another website's page that's asking.
    if (context.Request.Host.Host is not ("localhost" or "127.0.0.1" or "[::1]")) { context.Response.StatusCode = 403; return; }
    context.Response.Headers.CacheControl = "no-store";
    try { await next(context); }
    catch (ArgumentException e)
    {
        context.Response.StatusCode = 400;
        await context.Response.WriteAsync(e.Message);
    }
});

foreach (var (path, file, type) in new[] { ("/", "index.html", "text/html"), ("/style.css", "style.css", "text/css"), ("/preview.js", "preview.js", "text/javascript") })
    app.MapGet(path, () => Results.Stream(typeof(Paint).Assembly.GetManifestResourceStream(file)!, type + "; charset=utf-8"));

// The galaxy from above, as pixels.
app.MapGet("/galaxy", ([AsParameters] Settings s) => Results.Bytes(Paint.Galaxy(new GalaxyGenerator().Generate(s.Params(), 720))));

app.MapGet("/about", ([AsParameters] Settings s) =>
{
    GalaxyParams p = s.Params();
    StarGenerator stars = StarGenerator.For(p);
    return new { stars = GalaxyCensus.Estimate(p, stars.ChunkSize, stars.MaxStarsPerChunk), across = 2 * p.RadiusLightYears, code = GalaxyCode.Encode(p) };
});

// The stars round a place: from its own chunk outwards, until there are a few to choose from.
app.MapGet("/stars", ([AsParameters] Settings s, float x, float z) =>
{
    GalaxyParams p = s.Params();
    StarGenerator generator = StarGenerator.For(p);
    ChunkCoord middle = generator.WorldToChunk(new Vector3(x, 0, z));
    var found = new List<(string Id, Star Star)>();
    int ring = 0;
    for (; ring <= 12 && found.Count < 12; ring++)
        for (int dx = -ring; dx <= ring; dx++)
            for (int dz = -ring; dz <= ring; dz++)
                for (int y = -1; y <= 1 && Math.Max(Math.Abs(dx), Math.Abs(dz)) == ring; y++)
                {
                    var chunk = new ChunkCoord(middle.X + dx, y, middle.Z + dz);
                    Star[] stars = generator.Generate(p, chunk).Stars;
                    for (int i = 0; i < stars.Length; i++) found.Add(($"{chunk.X}:{chunk.Y}:{chunk.Z}:{i}", stars[i]));
                }
    return new
    {
        count = found.Count, across = (2 * ring - 1) * StarGenerator.DefaultChunkLightYears,
        stars = found.OrderByDescending(f => f.Star.Luminosity).Take(30).Select(f => new { f.Id, name = StarNames.Designation(f.Star), f.Star.Class, f.Star.IsGiant, f.Star.IsSupergiant, f.Star.IsBinary, f.Star.Suns }),
    };
});

app.MapGet("/system", ([AsParameters] Settings s, string star) =>
{
    StarSystem system = SystemOf(s.Params(), star);
    return system.Bodies.Select(b => new
    {
        b.Name, b.Type, b.Atmosphere, radiusKm = b.RadiusEarth * 6371, b.TemperatureC, b.OrbitAu, b.GravitySurface, b.IsHabitable, round = WorldGenerator.HasSurface(b),
        moons = MoonsOf(system, b).Select(m => new { m.Name, m.Type, m.RadiusKm, round = WorldGenerator.HasSurface(m) }),
    });
});

// A planet or moon, as pixels for the six faces of a cube round it.
app.MapGet("/globe", ([AsParameters] Settings s, string star, int body, int? moon) =>
{
    StarSystem system = SystemOf(s.Params(), star);
    if (body < 0 || body >= system.Bodies.Length) throw new ArgumentException("That star hasn't so many planets.");
    StarSystemBody planet = system.Bodies[body];
    Moon[] moons = moon == null ? [] : MoonsOf(system, planet);
    if (moon < 0 || moon >= moons.Length) throw new ArgumentException("That planet hasn't so many moons.");
    var generator = new WorldGenerator();
    PlanetSurface? surface = moon is { } m ? generator.Generate(planet, moons[m], Paint.GlobeSize) : generator.Generate(planet, Paint.GlobeSize);
    return surface == null ? Results.NotFound() : Results.Bytes(Paint.Globe(surface));
});

string address = $"http://localhost:{port}";
try { await app.StartAsync(); }
catch (IOException)
{
    Console.Error.WriteLine($"Something else is using port {port}. Choose another with --port, such as: dotnet run --project UniverseGen.Preview -- --port {port + 1}");
    return 1;
}
Console.WriteLine($"The preview is at {address}. Ctrl+C stops it.");
if (!args.Contains("--no-browser"))
    try { Process.Start(new ProcessStartInfo(address) { UseShellExecute = true }); }
    catch (Exception e) when (e is System.ComponentModel.Win32Exception or PlatformNotSupportedException) { }   // there's no browser to open: the address is above
await app.WaitForShutdownAsync();
return 0;

// A star's id is its chunk and its number there, which is all it takes to have it again.
static StarSystem SystemOf(GalaxyParams p, string id)
{
    string[] parts = id.Split(':');
    if (parts.Length == 4 && long.TryParse(parts[0], out long x) && long.TryParse(parts[1], out long y) && long.TryParse(parts[2], out long z) && int.TryParse(parts[3], out int i)
        && StarGenerator.For(p).Generate(p, new ChunkCoord(x, y, z)).Stars is var stars && i >= 0 && i < stars.Length)
        return new StarSystemGenerator().Generate(stars[i], p.Age, p.Seed, StarNames.Designation(stars[i]));
    throw new ArgumentException("There's no such star in this galaxy.");
}

static Moon[] MoonsOf(StarSystem system, StarSystemBody planet) => new MoonGenerator().Generate(planet, planet.Name, system.MassSolar);

/// <summary>What the page's sliders say. The rest of a galaxy's settings are left as they come.</summary>
internal readonly record struct Settings(GalaxyType Type, GalaxyAge Age, int Arms, float ArmTightness, float ArmWidth, float BulgeFactor, float Dissipation, float BarStrength, ulong Seed)
{
    public GalaxyParams Params()
    {
        var p = new GalaxyParams
        {
            Type = Type, Age = Age, Arms = Arms, ArmTightness = ArmTightness, ArmWidth = ArmWidth, BulgeFactor = BulgeFactor, Dissipation = Dissipation, BarStrength = BarStrength, Seed = Seed,
        };
        p.Validate();
        return p;
    }
}
