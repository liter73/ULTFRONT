using Godot;

namespace Ultfront.Client;

// A transported surface frame avoids latitude clamps and up-vector singularities at poles.
public sealed class PlanetCamera
{
    public Camera3D Camera { get; }
    public Vector3 Normal { get; private set; } = Vector3.Back;
    public Vector3 North { get; private set; } = Vector3.Up;
    public float Height { get; private set; }
    public float TargetHeight { get; private set; }
    public float Tilt { get; private set; }
    public float TargetTilt { get; private set; }
    private readonly PrototypeConfig _config;
    public float MaxHeight(Vector2 viewport)
    {
        // Godot KeepHeight: diameter / viewport height = configured fraction.
        // Also respect narrow portrait windows, keeping the globe fully visible.
        float fraction = _config.CameraMaxScreenFraction * Mathf.Min(1, viewport.X / Mathf.Max(1, viewport.Y));
        float angle = Mathf.Atan(Mathf.Tan(Mathf.DegToRad(Camera.Fov / 2)) * fraction);
        return _config.Radius / Mathf.Sin(angle) - _config.Radius;
    }

    private readonly Globe _globe;
    public PlanetCamera(PrototypeConfig config, Camera3D camera, Globe globe)
    {
        _config = config;
        _globe = globe;
        Camera = camera;
        camera.Fov = config.CameraFieldOfView;
        camera.Near = 0.08f;
        camera.Far = config.Radius * 30;
        Height = TargetHeight = config.CameraStartDistance;
    }

    public void Focus(Vector3 normal)
    {
        Normal = normal.Normalized();
        Vector3 candidate = Mathf.Abs(Normal.Dot(Vector3.Up)) < 0.95f ? Vector3.Up : Vector3.Back;
        North = (candidate - Normal * Normal.Dot(candidate)).Normalized();
        Height = TargetHeight = _config.CameraStartDistance;
        Tilt = TargetTilt = 0;
    }

    public void Drag(Vector2 pixels, float sensitivity, Vector2 viewport)
    {
        float scale = Mathf.Clamp(2 * Height * Mathf.Tan(Mathf.DegToRad(Camera.Fov / 2)) /
            (Mathf.Max(1, viewport.Y) * _config.Radius), 0.000008f, 0.012f) * sensitivity;
        RotateFrame(new Quaternion(North, -pixels.X * scale));
        Vector3 right = North.Cross(Normal).Normalized();
        RotateFrame(new Quaternion(right, -pixels.Y * scale));
    }

    private void RotateFrame(Quaternion rotation)
    {
        Normal = (rotation * Normal).Normalized();
        Vector3 north = rotation * North;
        North = (north - Normal * north.Dot(Normal)).Normalized();
    }

    public void Zoom(float steps, float sensitivity, bool invert, Vector2 viewport)
    {
        TargetHeight = Mathf.Clamp(TargetHeight * Mathf.Exp(steps * (invert ? -1 : 1) * 0.18f * sensitivity),
            _config.CameraMinDistance, MaxHeight(viewport));
    }

    public void ChangeTilt(float seconds)
    {
        TargetTilt = Mathf.Clamp(TargetTilt + seconds * Mathf.DegToRad(_config.CameraTiltSpeedDegrees),
            0, Mathf.DegToRad(_config.CameraMaxTiltDegrees));
    }

    public void Update(double delta, Vector2 viewport)
    {
        float maximum = MaxHeight(viewport);
        TargetHeight = Mathf.Clamp(TargetHeight, _config.CameraMinDistance, maximum);
        float blend = 1 - Mathf.Exp(-14 * (float)delta);
        Height = Mathf.Lerp(Height, TargetHeight, blend);
        Height = Mathf.Clamp(Height, _config.CameraMinDistance, maximum);
        Tilt = Mathf.Lerp(Tilt, TargetTilt, blend);
        float overview = Mathf.SmoothStep(_config.Radius * 0.3f, _config.Radius * 2, Height);
        float angle = Tilt * (1 - overview);
        // Keep the entire camera above the tallest configured tree, not just the white sphere.
        float safeAngle = Mathf.Acos(Mathf.Clamp(_config.CameraSafeAltitude / Height, 0, 1));
        angle = Mathf.Min(angle, safeAngle);
        Vector3 center = Normal * Mathf.Lerp(_globe.RadiusAt(ColonyView.ToDir(Normal)),_config.Radius,overview);
        Vector3 offset = Normal * Mathf.Cos(angle) - North * Mathf.Sin(angle);
        Camera.Position = center + offset * Height;
        Vector3 lookAt = center * (1 - overview);
        Camera.LookAt(lookAt, North);
        // Minimum actual altitude is >= CameraSafeAltitude, always > near plane.
    }
}
