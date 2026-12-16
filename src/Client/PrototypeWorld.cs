using System;
using Godot;

namespace Ultfront.Client;

public static class PrototypeWorld
{
    public static StandardMaterial3D Material(string color) => new() { AlbedoColor = new Color(color), Roughness = 0.85f };

    public static Basis SurfaceBasis(Vector3 normal)
    {
        Vector3 reference = Mathf.Abs(normal.Dot(Vector3.Up)) > 0.95f ? Vector3.Back : Vector3.Up;
        Vector3 right = reference.Cross(normal).Normalized();
        return new Basis(right, normal, right.Cross(normal).Normalized());
    }

    /// <summary>Lighting, sky and the white planet. The sun stands over the given home point (the first colony).</summary>
    public static void Build(Node3D root, PrototypeConfig config, Vector3 home)
    {
        var sky = new Sky
        {
            SkyMaterial = new ProceduralSkyMaterial
            {
                SkyTopColor = new Color("628ec4"), SkyHorizonColor = new Color("c1cde4"),
                GroundBottomColor = new Color("656e63"), GroundHorizonColor = new Color("c1cde4"),
                SkyEnergyMultiplier = 0.7f, GroundEnergyMultiplier = 0.45f,
                SunAngleMax = 4, SunCurve = 0.08f
            }
        };
        var environment = new Godot.Environment
        {
            // Keep space around the globe dark; the sky still lights and reflects in the scene.
            BackgroundMode = Godot.Environment.BGMode.Color, BackgroundColor = new Color("121d2c"),
            Sky = sky, AmbientLightSource = Godot.Environment.AmbientSource.Sky,
            AmbientLightSkyContribution = 0.55f, AmbientLightColor = new Color("97b6e0"),
            AmbientLightEnergy = config.AmbientEnergy,
            ReflectedLightSource = Godot.Environment.ReflectionSource.Sky,
            TonemapMode = Godot.Environment.ToneMapper.Agx, TonemapExposure = config.Exposure,
            TonemapAgxContrast = 1.1f,
            SsrEnabled = true, SsrMaxSteps = 64, SsrDepthTolerance = 0.15f,
            SsaoEnabled = true, SsaoRadius = 0.9f, SsaoIntensity = 0.7f,
            SsaoLightAffect = 0, SsaoDetail = 0.4f,
            // View-dependent bounce is deliberately subtle; the sky remains the stable fill.
            SsilEnabled = true, SsilRadius = 3, SsilIntensity = config.IndirectLightIntensity,
            SsilSharpness = 0.8f, SsilNormalRejection = 1
        };
        root.AddChild(new WorldEnvironment { Name = "Lighting", Environment = environment });
        Basis frame = SurfaceBasis(home);
        float elevation = Mathf.DegToRad(config.SunElevationDegrees);
        float azimuth = Mathf.DegToRad(config.SunAzimuthDegrees);
        Vector3 toSun = home * Mathf.Sin(elevation) +
            (frame.X * Mathf.Cos(azimuth) + frame.Z * Mathf.Sin(azimuth)) * Mathf.Cos(elevation);
        root.AddChild(new DirectionalLight3D
        {
            Name = "Sun", Basis = Basis.LookingAt(-toSun, home),
            LightColor = new Color("ffedd0"), LightEnergy = config.SunEnergy,
            LightAngularDistance = config.SunAngularDistance,
            ShadowEnabled = true, DirectionalShadowMaxDistance = 180,
            DirectionalShadowMode = DirectionalLight3D.ShadowMode.Parallel4Splits,
            DirectionalShadowSplit1 = 0.08f, DirectionalShadowSplit2 = 0.22f,
            DirectionalShadowSplit3 = 0.5f, DirectionalShadowBlendSplits = true,
            ShadowBias = 0.08f, ShadowNormalBias = 1.5f
        });
        root.AddChild(new MeshInstance3D
        {
            Name = "WhitePlanet", Mesh = new SphereMesh
            { Radius = config.Radius, Height = config.Radius * 2, RadialSegments = 384, Rings = 192 },
            MaterialOverride = Material("f6f6f2")
        });
    }
}
