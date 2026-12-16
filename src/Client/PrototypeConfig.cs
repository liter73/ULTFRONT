using System;
using System.IO;
using System.Text.Json;
using Godot;

namespace Ultfront.Client;

public sealed class PrototypeConfig
{
    public required double PlanetCircumference { get; set; }
    public required float CameraMinDistance { get; set; }
    public required float CameraStartDistance { get; set; }
    public required float CameraMaxScreenFraction { get; set; }
    public required float CameraFieldOfView { get; set; }
    public required float CameraMaxTiltDegrees { get; set; }
    public required float CameraTiltSpeedDegrees { get; set; }
    public required float DragThresholdPixels { get; set; }
    /// <summary>Lowest camera altitude above the surface, clear of the tallest colony model.</summary>
    public required float CameraSafeAltitude { get; set; }
    public required float SunEnergy { get; set; }
    public required float SunElevationDegrees { get; set; }
    public required float SunAzimuthDegrees { get; set; }
    public required float SunAngularDistance { get; set; }
    public required float AmbientEnergy { get; set; }
    public required float Exposure { get; set; }
    public required float IndirectLightIntensity { get; set; }
    public float Radius => (float)(PlanetCircumference / (2 * Math.PI));

    public const string ConfigPath = "res://config/prototype.json";
    // A missing, misspelled or unknown parameter is an error, never a silent zero.
    private static readonly JsonSerializerOptions Strict = new()
    {
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow,
        AllowTrailingCommas = false
    };

    public static PrototypeConfig Load() => Parse(Godot.FileAccess.GetFileAsString(ConfigPath));

    public static PrototypeConfig Parse(string json)
    {
        PrototypeConfig config;
        try
        {
            config = JsonSerializer.Deserialize<PrototypeConfig>(json, Strict) ?? throw new InvalidDataException("Missing prototype config.");
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException($"Invalid {ConfigPath}: {exception.Message}", exception);
        }
        config.Validate();
        return config;
    }

    public void Validate()
    {
        if (!double.IsFinite(PlanetCircumference) || PlanetCircumference <= 0 ||
            !float.IsFinite(Radius) || Radius < 50 ||
            !Positive(CameraMinDistance) || CameraMinDistance > Radius / 4 ||
            !Positive(CameraStartDistance) || CameraStartDistance < CameraMinDistance ||
            !float.IsFinite(CameraMaxScreenFraction) || CameraMaxScreenFraction < 0.1f || CameraMaxScreenFraction > 0.9f ||
            !float.IsFinite(CameraFieldOfView) || CameraFieldOfView < 20 || CameraFieldOfView > 100 ||
            !float.IsFinite(CameraMaxTiltDegrees) || CameraMaxTiltDegrees < 0 || CameraMaxTiltDegrees > 75 ||
            !Positive(CameraTiltSpeedDegrees) || !Positive(DragThresholdPixels) ||
            !Positive(CameraSafeAltitude) || CameraSafeAltitude > CameraMinDistance ||
            !Positive(SunEnergy) || SunEnergy > 8 ||
            !InRange(SunElevationDegrees, 10, 80) || !InRange(SunAzimuthDegrees, 0, 360) ||
            !InRange(SunAngularDistance, 0, 5) || !InRange(AmbientEnergy, 0, 2) ||
            !InRange(Exposure, 0.25f, 2) || !InRange(IndirectLightIntensity, 0, 2))
            throw new InvalidDataException("Invalid prototype parameters in config/prototype.json.");
    }

    private static bool InRange(float value, float min, float max) => float.IsFinite(value) && value >= min && value <= max;
    private static bool Positive(float value) => float.IsFinite(value) && value > 0;
}
