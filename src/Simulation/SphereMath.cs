using System;
using System.Numerics;

namespace Ultfront.Simulation;

// Geometry only: no engine, frame clock, renderer or input dependencies.
public static class SphereMath
{
    public static Vector3 Normalize(Vector3 value)
    {
        double length = Math.Sqrt((double)value.X * value.X + (double)value.Y * value.Y + (double)value.Z * value.Z);
        if (!double.IsFinite(length) || length < 1e-20)
            throw new ArgumentException("A finite nonzero direction is required.", nameof(value));
        return new Vector3((float)(value.X / length), (float)(value.Y / length), (float)(value.Z / length));
    }

    public static double Angle(Vector3 from, Vector3 to)
    {
        from = Normalize(from);
        to = Normalize(to);
        Vector3 cross = Vector3.Cross(from, to);
        double sin = Math.Sqrt((double)cross.X * cross.X + (double)cross.Y * cross.Y + (double)cross.Z * cross.Z);
        double cos = (double)from.X * to.X + (double)from.Y * to.Y + (double)from.Z * to.Z;
        return Math.Atan2(sin, cos);
    }

    public static Vector3 MoveTowards(Vector3 from, Vector3 to, double maxRadians)
    {
        if (!double.IsFinite(maxRadians) || maxRadians < 0) throw new ArgumentOutOfRangeException(nameof(maxRadians));
        from = Normalize(from);
        to = Normalize(to);
        double angle = Angle(from, to);
        if (angle <= maxRadians || angle < 1e-10) return to;
        if (maxRadians == 0) return from;
        Vector3 axis = Vector3.Cross(from, to);
        // At the antipode all great circles are equally short. Choose one reproducibly.
        if (axis.LengthSquared() < 1e-16f)
            axis = Vector3.Cross(from, Math.Abs(from.Y) < 0.9f ? Vector3.UnitY : Vector3.UnitX);
        axis = Normalize(axis);
        Vector3 tangent = Normalize(Vector3.Cross(axis, from));
        return Normalize(from * (float)Math.Cos(maxRadians) + tangent * (float)Math.Sin(maxRadians));
    }

    public static double? RayIntersection(Vector3 origin, Vector3 direction, double radius)
    {
        if (!double.IsFinite(radius) || radius <= 0) throw new ArgumentOutOfRangeException(nameof(radius));
        if (!float.IsFinite(origin.X) || !float.IsFinite(origin.Y) || !float.IsFinite(origin.Z))
            throw new ArgumentException("Ray origin must be finite.");
        direction = Normalize(direction);
        double a = (double)direction.X * direction.X + (double)direction.Y * direction.Y + (double)direction.Z * direction.Z;
        double b = (double)origin.X * direction.X + (double)origin.Y * direction.Y + (double)origin.Z * direction.Z;
        double c = (double)origin.X * origin.X + (double)origin.Y * origin.Y + (double)origin.Z * origin.Z - radius * radius;
        double discriminant = b * b - a * c;
        if (discriminant < 0) return null;
        double root = Math.Sqrt(discriminant);
        double near = (-b - root) / a;
        double far = (-b + root) / a;
        return near >= 0 ? near : far >= 0 ? far : null;
    }
}
