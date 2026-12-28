using System.Runtime.Intrinsics;
using UniverseGen.Models;
using V = System.Runtime.Intrinsics.Vector256<float>;

namespace UniverseGen.Generation;

/// Where the samples of one row of a <see cref="PlanetSurface"/> are, eight to a vector.
internal sealed class SphereRow(int size)
{
    private readonly float[] _x = new float[size + 7], _y = new float[size + 7], _z = new float[size + 7];
    public V[] X { get; } = new V[(size + 7) / 8];
    public V[] Y { get; } = new V[(size + 7) / 8];
    public V[] Z { get; } = new V[(size + 7) / 8];

    public void Place(int face, int row)
    {
        float b = 2f * row / (size - 1) - 1f;
        for (int i = 0; i < X.Length * 8; i++)
            (_x[i], _y[i], _z[i]) = PlanetSurface.OnCube(face, 2f * Math.Min(i, size - 1) / (size - 1) - 1f, b);
        for (int i = 0; i < X.Length; i++)
        {
            V x = Vector256.Create(_x, i * 8), y = Vector256.Create(_y, i * 8), z = Vector256.Create(_z, i * 8);
            V length = Vector256.Sqrt(x * x + y * y + z * z);
            (X[i], Y[i], Z[i]) = (x / length, y / length, z / length);
        }
    }

    /// The highest frequency of noise worth adding, for how close the samples of a surface this size are.
    public static float Finest(int size) => (size - 1) / MathF.PI;
}
