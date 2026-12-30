# GalGen

A C# library that makes whole galaxies: their shape, their billions of stars, the planets and moons of every star, and the land on them, down to a point every metre. The same settings always make the same galaxy, so a game only has to keep its settings.

It's open source under the [MIT licence](LICENSE), and costs nothing to use, in games you sell too.

## Try it

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download).
```
git clone https://github.com/tonyoddspherecom/GalGen.git
cd GalGen
dotnet run --project UniverseGen.Preview
```
That opens a page in your browser. Change the galaxy with the sliders, click it to see the stars there, click a star for its planets, and click a planet to turn it round. **Use this galaxy in C#** has the code that makes the one you're looking at. If the page doesn't open by itself, the address is in the terminal.

The preview is only for looking at what the library makes, on your own computer: nobody else can reach it.

## What's here

| Project | What it is |
|---|---|
| `UniverseGen` | The library. Pure C#, with nothing but .NET 10 needed and no native code: it runs anywhere .NET does. |
| `UniverseGen.Preview` | The page above. `Program.cs` and `Paint.cs` are short, and show how to use the library and one way to draw what it makes. |
| `UniverseGen.Tests` | The tests (`dotnet test`). |

We also run an API and a website on this library, for games that aren't written in C#, or that would rather not do the work themselves. Those are a separate service, and aren't in this repository.

## Generating in your own program

```
dotnet add MyGame reference GalGen/UniverseGen
```
```csharp
using UniverseGen.Generation;
using UniverseGen.Models;

var p = new GalaxyParams { Seed = 2026, Arms = 3, RadiusLightYears = 3000, DiskThickness = 0.3f, BulgeThickness = 0.15f, HaloStrength = 0, StarDensity = 0.35f };
Galaxy map = new GalaxyGenerator().Generate(p, 512);                  // face-on density map, clusters, black hole

StarGenerator generator = StarGenerator.For(p);
StarChunk chunk = generator.Generate(p, new ChunkCoord(10, 0, -4));   // every star in a cube of 10 light years
Star star = chunk.Stars[0];
StarSystem system = new StarSystemGenerator().Generate(star, p.Age, p.Seed, StarNames.Designation(star));
Moon[] moons = new MoonGenerator().Generate(system.Bodies[0], system.Bodies[0].Name, system.MassSolar);

var sampler = new GalaxySampler(p);                                   // density and environment at any point, no stars made
long stars = GalaxyCensus.Estimate(p, generator.ChunkSize, generator.MaxStarsPerChunk);
```
Positions are normalised: the galaxy spans -1 to 1, with X and Z in its plane and Y vertical. `GalaxyParams.ToLightYears` and `ToNormalised` convert distances. A star's chunk and its number there are its permanent address.

A star's `Luminosity` is how bright it really is: 110 is as bright as the Sun, every 24 more is ten times as bright, and 0 is dark. `Star.Suns` works it out.

## The galaxy

`GalaxyParams` describes a galaxy. Its shape settings are `Type` (spiral, elliptical, lenticular, irregular), `Age`, `Arms`, `ArmTightness`, `ArmWidth`, `BulgeFactor`, `BulgeStrength`, `Dissipation`, `CoreDensity`, `ArmDensity`, `BarStrength`, `BarLength`, `FeatureDensity` and `Seed`.

A galaxy has a thin disk (a Milky Way's has a scale height of about 300 ly) and a thick one, thinning out from the centre as real disks do; a compact, flattened bulge; and a faint spherical halo. An elliptical galaxy has no disk: its stars fill a ball, flattened as its edge-on map shows. Nor does an irregular one, or a bulge: its stars fill a thick, patchy cloud. A Milky Way has about 150 billion stars, about 0.006 a cubic light year round the Sun (the real figure is about 0.004), and a fifth of them in the bulge. The tests hold it to those.

More settings, whose defaults are a Milky Way:

| Setting | Default | What it does |
|---|---|---|
| `RadiusLightYears` | 50,000 | The galaxy's radius, which is one normalised unit. |
| `DiskThickness` | 1 | Multiplies the disk's thickness or an irregular galaxy's cloud (an elliptical galaxy has neither). |
| `StarDensity` | 1 | Multiplies how many stars a region holds. Chunks roll for their fractional star rather than rounding it away, so a sparse galaxy keeps its faint scatter. |
| `BulgeThickness` | 0.6 | The bulge's height as a share of its width. An elliptical galaxy's core has the ball's shape instead, and an irregular one has no bulge. |
| `HaloStrength` | 1 | The halo of old stars round the galaxy; 0 has none. |

**A galaxy that's flat all over**, easy to read on a top-down map: a thin disk, a flattened bulge, and no halo. For example, `RadiusLightYears = 3000, DiskThickness = 0.3, BulgeThickness = 0.15, HaloStrength = 0, StarDensity = 0.35` has about 3 million stars, 99% of them within 75 ly of the plane.

`StarGenerator.For(params)` gives chunks of 10 light years at any galaxy size, so stars per cubic light year stay the same however big the galaxy. `GalaxyCensus` says how many stars a galaxy has: `Estimate` in a fraction of a second at any size, or `Count` exactly, for galaxies small enough to count. `StarGenerator.WorldToChunk` finds the chunk any point is in (chunk n is centred on n × ChunkSize).

**Galaxy codes** (`GalaxyCode`) carry all of it in 52 characters, or 94 for one whose shape settings aren't whole percents, so every code gives back exactly the galaxy it was made from.

**Planet codes** (`PlanetCode`) are the same for one solid planet or moon by itself, in 48 characters: `PlanetParams` has its size, gravity, temperature, air, type, sea, mountains, craters, rock and seed. `PlanetChoices` is for choosing only some of those: `Fill()` picks the rest from the seed, or takes them from another planet's code. `PlanetParams.Of(body)` gives those of a galaxy's planet, or of a moon by way of `WorldGenerator.AsPlanet`, and they make exactly the same one again.

`params.Fingerprint()` names exactly one galaxy: the same settings always give the same fingerprint, and any change (including to the generator's maths, through `AlgorithmVersion`) gives another. Anything generated can be cached under it for ever.

## Planet surfaces

A `PlanetSurface` follows from what its system says of the planet. Continents and mountain ranges form where plates meet; craters stay where there's no air to wear them away; seas need air and the right warmth; and rain is carried in from the sea by the wind, so there are forests on some coasts and deserts behind mountains. Plants only grow where the air can be breathed.

Gas and ice giants have clouds instead: bands, ragged where they rub together, with great storms between them. What the clouds are of goes by how cold it is up there, from ammonia and methane far out, through water, to rock and iron close in. Moons are bare: cratered, icy, or melted if they're close enough to a gas giant to be kneaded by its pull.

The `size` is samples along each side of a face, and the same planet has the same surface at any size. On one core, 64 takes about 10 ms, 128 about 30 ms and 256 about 125 ms; giants are several times quicker. `PlanetSurface.Direction` and `IndexAt` go from samples to directions and back. Faces are laid out as graphics cards lay out cube maps, except that the outer samples lie on a face's very edge.

```csharp
PlanetSurface? surface = new WorldGenerator().Generate(system.Bodies[0], 256);      // null for an asteroid belt
PlanetSurface? moonSurface = new WorldGenerator().Generate(system.Bodies[0], moons[0], 256);   // null if it's under 200 km in radius, too small to be round

// A planet of your own. What you don't choose is picked from the seed.
PlanetParams settings = new PlanetChoices { Seed = 2026, RadiusKm = 6000, Sea = 0.6f }.Fill();
string code = PlanetCode.Encode(settings);                            // 48 characters, which are the whole planet
StarSystemBody planet = settings.ToBody();
PlanetRiver[]? rivers = RiverMap.Generate(planet);                    // its great rivers, as lines to draw on its surface; null if it has none
```

## Detailed land

For games that land on planets: land with real rivers, valleys, lakes and ice, down to a point every metre. Planets and moons of bare rock without air have craters instead, from great basins down to hollows of a few metres, with boulders round the newest. Dry worlds with air have dunes that follow the winds, and fewer craters, worn down; about half of them had seas long ago, and still have the valleys, deltas and lake beds. Worlds of ice, moons too, have long cracks with ridges along them, belts of grooves, plains split into plates, and shallow craters that have slumped. Worlds of lava, moons too, have seas of it with rafts of crust, flows with rivers running down them, and cones with melt in their mouths. It only does geology. It's made in steps, each from the one before, so they always match:

| Step | Area | Points apart |
|---|---|---|
| `Planet` | all of it | 2.5 to 5.5 km |
| `Land` | about 1,000 km across | about 500 m |
| `Ground` | about 50 km across | about 25 m |
| `Site` | about 8 km across | about 1 m |

Which generator makes it goes by what has shaped the land there:

| Planet | Whole planet | Squares of it |
|---|---|---|
| `LandGenerator.HasRivers(planet)` | `LandGenerator` | `PatchGenerator` |
| `AirlessGenerator.Suits(planet)` | `AirlessGenerator` | the same |
| `IceGenerator.Suits(planet)` | `IceGenerator` | the same |
| `LavaGenerator.Suits(planet)` | `LavaGenerator` | the same |
| `DryGenerator.Suits(planet)` | `DryGenerator` | the same |

```csharp
float radius = planet.RadiusEarth * 6371;
PlanetLand whole = new LandGenerator().Generate(planet, 2048, threads: 4)!;

// A square about 1,000 km across, in a direction from the planet's centre, and one about 50 km across inside it.
var (x, y, z) = (0.3, 0.5, 0.8);
LandSquare land = LandSquare.Land(radius, x, y, z), ground = LandSquare.Ground(radius, x, y, z);
var patches = new PatchGenerator();
LandPatch[] lands = [.. ground.Needs(land.Across, land.Size).Select(square => patches.Generate(planet, whole, square, threads: 4))];
LandPatch near = patches.Generate(planet, lands, ground, threads: 4);
float metres = near.Heights[0];                                       // near.Direction(0) says where that is
```
- **A square near the edge of its bigger one** is made from the next one as well: `Needs` says which. Squares meet all the way round the planet, whichever ones they're made from.
- **It takes time**: on one core of an i7-14700K, about 45 seconds for an Earth-sized planet, 10 for a Land, 7 to 21 for a Ground, and two and a half minutes for a Site. Worlds where water never ran are much quicker, and so are squares of sea. More threads help with some of the work.
- **Memory**: a planet takes about 2 GB while it's made, and a Site about 7 GB.
- **Keep what you've made**: a planet's Lands all need the whole planet, so make that once.

## What it doesn't do

- It's only geology: there are no plants (green is only a colour), animals, buildings or roads.
- Each place has one height, so there are no caves or overhangs. There are no waterfalls either.
- Points aren't all the same distance apart, as a planet is round and squares aren't: they're up to a quarter closer together than average near the edges of a face, and a tenth further apart in its middle. `LandPatch.Direction` gives exactly where each one is.
- Where squares meet, small streams can differ a little, and now and then a river's surface steps by up to about a metre.
- Drawing is up to you.

## If the generator changes

`GalaxyMath.AlgorithmVersion` goes up whenever the same settings would make something else, and every fingerprint changes with it. So stored answers are never mistaken for the new galaxy's. The tests check that nothing changes by accident.

## Tests

`dotnet test`: the default galaxy against the real Milky Way; the scale settings; planets, moons and their surfaces; every kind of detailed land; codes that give back exactly what they were made from; and that the same settings still make the same galaxy.

## Licence

[MIT](LICENSE). Keep the licence with your copy, and use it for whatever you like.
