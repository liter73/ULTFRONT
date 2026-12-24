using System;

namespace Ultfront.Simulation.Colony;

/// <summary>
/// Physics of one vertical column in SI units, temperatures in Celsius. Every exchange returns what one side loses and the
/// other gains, so energy and water have no hidden sources. Sources of the formulas are listed in docs/rules/climate.md.
/// </summary>
internal static class ColumnPhysics
{
    public const double Kelvin = 273.15, Sigma = 5.670374419e-8, AirHeat = 1004.64, DryGas = 287.05;
    public const double Vaporization = 2.5e6, Fusion = 3.34e5;
    /// <summary>Water column over near-surface mixing ratio: air density times the 2.1 km scale height of vapour, kg/m².</summary>
    public const double VaporMass = 2500, VaporScale = 2100;
    private const double ReferencePa = 101325;

    public static double Lapse(double gravity) => gravity / AirHeat * .66;
    public static double Planck(double celsius)
    {
        double t = celsius + Kelvin, square = t * t;
        return Sigma * square * square;
    }

    /// <summary>Saturation vapour pressure over water, Pa (Tetens).</summary>
    public static double SaturationPa(double celsius)
    {
        double t = Math.Max(-150, celsius);
        return 610.8 * Math.Exp(17.27 * t / (t + 237.3));
    }
    public static double Saturated(double celsius, double pressure) => .622 * SaturationPa(celsius) / pressure;
    /// <summary>Relative growth of saturation per kelvin: Clausius-Clapeyron.</summary>
    public static double SaturationSlope(double celsius) => 4098 / Math.Pow(Math.Max(-150, celsius) + 237.3, 2);

    // Temperature drop from the surface to 500 hPa along the saturated adiabat.
    private static readonly double[] Adiabat = Adiabats();
    private static double[] Adiabats()
    {
        var table = new double[161];
        for (int i = 0; i < table.Length; i++)
        {
            const int steps = 64;
            double start = i - 90 + Kelvin, t = start, p = ReferencePa, ratio = Math.Exp(-Math.Log(2) / steps);
            for (int k = 0; k < steps; k++)
            {
                double r = Saturated(t - Kelvin, p);
                t -= Math.Log(2) / steps * (DryGas * t + Vaporization * r) /
                    (AirHeat + Vaporization * Vaporization * r * .622 / (DryGas * t * t));
                p *= ratio;
            }
            table[i] = start - t;
        }
        return table;
    }
    public static double AdiabaticDrop(double celsius)
    {
        double x = Math.Clamp(celsius + 90, 0, 159.999);
        int i = (int)x;
        return Adiabat[i] + (Adiabat[i + 1] - Adiabat[i]) * (x - i);
    }

    /// <summary>
    /// Grey optical depth of the lower and upper half of the air mass (Byrne and O'Gorman 2013):
    /// well-mixed gases plus water vapour, which stays almost entirely below 500 hPa.
    /// </summary>
    public static (double Lower, double Upper) OpticalDepth(double greenhouse, double pressure, double gravity, double water)
    {
        const double aloft = .073; // exp(-5.5 km / 2.1 km)
        double mixed = 1.4 * greenhouse * .5 * pressure / ReferencePa, vapor = 1997.9 * gravity / ReferencePa * water;
        return (mixed + vapor * (1 - aloft), mixed + vapor * aloft);
    }

    /// <summary>Flux leaving a grey layer whose source varies linearly with optical depth.</summary>
    public static double Through(double entering, double sourceIn, double sourceOut, double depth)
    {
        double transmitted = Math.Exp(-depth);
        double mean = depth < 1e-6 ? 1 : (1 - transmitted) / depth;
        return entering * transmitted + sourceOut - sourceIn * transmitted - (sourceOut - sourceIn) * mean;
    }

    /// <summary>Fluxes between a surface and the air, W/m² and kg/m²/s, after an implicit change of the surface temperature.</summary>
    public readonly record struct Exchange(double Change, double Sensible, double Evaporation, double Emission, double Storage);

    /// <param name="absorbed">Sunlight and downward heat radiation taken by the surface.</param>
    /// <param name="inertia">Heat capacity over the time step, W/m²/K.</param>
    /// <param name="supply">Heat conducted from below at the old temperature.</param>
    /// <param name="wetness">Share of the evaporation from open water.</param>
    public static Exchange Surface(double celsius, double airCelsius, double vapor, double pressure, double drag, double wetness,
        double latent, double absorbed, double inertia, double supply)
    {
        double emission = Planck(celsius), emissionSlope = 4 * emission / (celsius + Kelvin);
        double saturated = Saturated(celsius, pressure), slope = saturated * SaturationSlope(celsius);
        if (saturated <= vapor) wetness = 0;
        double sensible = AirHeat * drag * (celsius - airCelsius), evaporation = drag * wetness * (saturated - vapor);
        double net = absorbed + supply - emission - sensible - latent * evaporation;
        double change = net / (inertia + emissionSlope + AirHeat * drag + latent * drag * wetness * slope);
        if (wetness > 0 && evaporation + drag * wetness * slope * change < 0)
            return Surface(celsius, airCelsius, vapor, pressure, drag, 0, latent, absorbed, inertia, supply);
        return new(change, sensible + AirHeat * drag * change, evaporation + drag * wetness * slope * change,
            emission + emissionSlope * change, inertia * change);
    }

    /// <summary>
    /// Sunlight split between reflection, absorption in the air and the surface with repeated reflections
    /// (Donohoe and Battisti 2011). Shares of the incoming flux.
    /// </summary>
    public static (double Surface, double Air) Sunlight(double reflected, double absorbed, double albedo)
    {
        double through = 1 - reflected - absorbed, bounce = 1 / (1 - albedo * reflected);
        double surface = through * (1 - albedo) * bounce;
        double outgoing = reflected + through * through * albedo * bounce;
        return (surface, 1 - outgoing - surface);
    }
}
