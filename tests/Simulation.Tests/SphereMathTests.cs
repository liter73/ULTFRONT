using System.Numerics;
using Xunit;

namespace Ultfront.Simulation.Tests;

// Sphere geometry used by the camera and by screen-to-surface picking.
public sealed class SphereMathTests
{
    [Fact]
    public void AntipodalRouteAndSmallAnglesAreStable()
    {
        var halfway = SphereMath.MoveTowards(Vector3.UnitY, -Vector3.UnitY, Math.PI / 2);
        Assert.True(Math.Abs(halfway.Length() - 1) < 1e-6 && Math.Abs(halfway.Y) < 1e-5);
        Assert.True(SphereMath.Angle(Vector3.UnitZ, new Vector3(0.00001f, 0, 1)) > 0);
    }

    [Fact]
    public void RaySphereIntersection()
    {
        Assert.True(Math.Abs(SphereMath.RayIntersection(new Vector3(0, 0, 10), -Vector3.UnitZ, 2)!.Value - 8) < 1e-6);
        Assert.Null(SphereMath.RayIntersection(new Vector3(0, 0, 10), Vector3.UnitY, 2));
        Assert.Null(SphereMath.RayIntersection(new Vector3(0, 0, 10), Vector3.UnitZ, 2));
        Assert.True(Math.Abs(SphereMath.RayIntersection(Vector3.Zero, Vector3.UnitZ, 2)!.Value - 2) < 1e-6);
        Assert.True(Math.Abs(SphereMath.RayIntersection(new Vector3(2, 0, 10), -Vector3.UnitZ, 2)!.Value - 10) < 1e-6);
    }

    [Fact]
    public void ZeroVectorCannotBeNormalized() =>
        Assert.ThrowsAny<ArgumentException>(() => SphereMath.Normalize(Vector3.Zero));
}
