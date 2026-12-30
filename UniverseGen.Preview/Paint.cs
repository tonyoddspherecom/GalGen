using System.Runtime.InteropServices;
using UniverseGen.Models;

namespace UniverseGen.Preview;

/// <summary>One way to turn the library's numbers into colours. Pixels are red, green, blue and alpha, a byte each.</summary>
internal static class Paint
{
    /// Points along each side of a globe's six faces.
    public const int GlobeSize = 384;

    private readonly record struct Colour(float R, float G, float B)
    {
        public Colour(int hex) : this(hex >> 16, hex >> 8 & 255, hex & 255) { }
        public static Colour operator *(Colour c, float f) => new(c.R * f, c.G * f, c.B * f);
        public Colour To(Colour other, float t) => new(R + t * (other.R - R), G + t * (other.G - G), B + t * (other.B - B));
        public uint Pixel => 0xFF000000 | (uint)Math.Clamp(B, 0, 255) << 16 | (uint)Math.Clamp(G, 0, 255) << 8 | (uint)Math.Clamp(R, 0, 255);
    }

    // ── galaxies ────────────────────────────────────────────────────────────

    /// A glow where stars are too many to tell apart, with some of them standing out of it. Old stars are yellow, and young ones blue.
    public static byte[] Galaxy(Galaxy galaxy)
    {
        GalaxyParams p = galaxy.Params;
        var old = new Colour(0xFFD9A0);
        Colour young = p.Type == GalaxyType.Elliptical ? old : p.Type == GalaxyType.Irregular ? new(0x9CC4FF) : p.Age switch { GalaxyAge.Young => new(0x8FBCFF), GalaxyAge.Mature => new(0xB9B4F5), _ => new(0xE9BE94) };
        int size = galaxy.Width;
        var pixels = new uint[size * size];
        Parallel.For(0, size, y =>
        {
            for (int x = 0; x < size; x++)
            {
                float density = galaxy.GetDensity(x, y), nx = 2f * x / size - 1f, ny = 2f * y / size - 1f;
                float bulge = p.Type == GalaxyType.Irregular ? 0f : MathF.Exp(-(nx * nx + ny * ny) / (3f * p.BulgeFactor * p.BulgeFactor));
                float light = 1.3f * density * MathF.Sqrt(density);
                uint chance = Scatter(x, y);
                if ((chance & 0xFFFF) < 9000f * density) light += .2f + .6f * (chance >> 24) / 255f;
                pixels[y * size + x] = (young.To(old, bulge) * light).Pixel;
            }
        });
        return MemoryMarshal.AsBytes<uint>(pixels).ToArray();
    }

    private static uint Scatter(int x, int y)
    {
        uint h = (uint)x * 0x9E3779B1 ^ (uint)y * 0x85EBCA77;
        h = (h ^ h >> 15) * 0x2C1B3C6D;
        h = (h ^ h >> 12) * 0x297A2D39;
        return h ^ h >> 15;
    }

    // ── planets ─────────────────────────────────────────────────────────────

    /// Six faces, one under another, in the order that <see cref="PlanetSurface"/> has them. Slopes are lit, but not the globe: the page does that as it turns.
    public static byte[] Globe(PlanetSurface surface)
    {
        int size = surface.Size;
        var pixels = new uint[PlanetSurface.Faces * size * size];
        short[] heights = surface.Heights;
        float highest = Math.Max(500f, heights.Max(h => (int)h)), lowest = Math.Min(-500f, heights.Min(h => (int)h));
        // Slopes show the same however rough the planet is.
        float steep = 40f / (highest - lowest);
        Parallel.For(0, PlanetSurface.Faces * size, row =>
        {
            int face = row / size, r = row % size;
            for (int c = 0; c < size; c++)
            {
                int i = surface.Index(face, c, r);
                float height = heights[i];
                GroundType ground = surface.Ground[i];
                Colour colour = Ground(ground, surface.Rock);
                if (ground == GroundType.Water) colour = colour.To(new(0x0A2348), MathF.Sqrt(Math.Clamp(height / lowest, 0f, 1f)));
                else if (ground is GroundType.Lava or GroundType.HotGas) { }   // they glow, whichever way they face
                else
                {
                    int across = heights[surface.Index(face, Math.Min(c + 1, size - 1), r)] - heights[surface.Index(face, Math.Max(c - 1, 0), r)];
                    int down = heights[surface.Index(face, c, Math.Min(r + 1, size - 1))] - heights[surface.Index(face, c, Math.Max(r - 1, 0))];
                    colour *= Math.Clamp(1f + steep * .1f * (across + down), .6f, 1.35f) * (.9f + .2f * Math.Clamp(height / highest, 0f, 1f));
                }
                pixels[i] = colour.Pixel;
            }
        });
        return MemoryMarshal.AsBytes<uint>(pixels).ToArray();
    }

    private static Colour Ground(GroundType ground, RockType rock) => ground switch
    {
        GroundType.Rock => Rock(rock),
        GroundType.Dust => Rock(rock).To(new(0xC9C2B8), .25f),
        GroundType.Sand => Rock(rock).To(new(0xE3C48A), rock == RockType.Silicate ? .75f : .35f),
        GroundType.Soil => new(0x84694B),
        GroundType.Grass => new(0x6F8F47),
        GroundType.Forest => new(0x3A6035),
        GroundType.Snow => new(0xF1F5F8),
        GroundType.Ice => new(0xCFE2EE),
        GroundType.Water => new(0x2F75AD),
        GroundType.Lava => new(0xFF7A22),
        GroundType.AmmoniaCloud => new(0xE6D8BF),
        GroundType.SulphideCloud => new(0xAD7B4F),
        GroundType.WaterCloud => new(0xEDF1F4),
        GroundType.MethaneCloud => new(0xD8ECF4),
        GroundType.MineralCloud => new(0x8D7F78),
        GroundType.HotGas => new(0xB4401F),
        GroundType.Haze => new(0xCFC4AC),
        GroundType.ClearGas => new(0x5F95CE),
        GroundType.StormCloud => new(0xBE6246),
        _ => new(0x808080),
    };

    private static Colour Rock(RockType rock) => rock switch
    {
        RockType.Basalt => new(0x5E5C5E),
        RockType.IronOxide => new(0xA85B38),
        RockType.Carbon => new(0x3B3837),
        RockType.Sulphur => new(0xD9C058),
        RockType.Tholins => new(0x9B5F48),
        _ => new(0x938A7F),
    };
}
