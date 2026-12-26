using BoatyFight.Sim;

namespace BoatyFight;

/// <summary>
/// Unit &amp; math bridge between BoatyFight.Sim (meters, kg, s, rad) and s&amp;box (inches).
/// </summary>
public static class SimUnits
{
    public const float InchesPerMeter = SimConstants.InchesPerMeter; // 39.37008
    public const float MetersPerInch = 1.0f / InchesPerMeter;

    public static Vector3 ToEnginePos( in Vec3 meters ) =>
        new( meters.X * InchesPerMeter, meters.Y * InchesPerMeter, meters.Z * InchesPerMeter );

    public static Vec3 ToSimPos( in Vector3 inches ) =>
        new( inches.x * MetersPerInch, inches.y * MetersPerInch, inches.z * MetersPerInch );

    public static Rotation ToEngineRot( in Quat q ) =>
        new( q.X, q.Y, q.Z, q.W );

    public static Quat ToSimRot( in Rotation r ) =>
        new( r.x, r.y, r.z, r.w );
}
