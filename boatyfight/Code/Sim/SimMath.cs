using System;

namespace BoatyFight.Sim;

/// <summary>
/// Pure C# value-type math to avoid any collision with s&amp;box global Vector3/Rotation
/// and to keep BoatyFight.Sim 100% engine-free.
/// Right-handed Source axes: +X forward, +Y left, +Z up. Units: meters, kg, seconds, radians.
/// </summary>
public readonly struct Vec3 : IEquatable<Vec3>
{
    public readonly float X;
    public readonly float Y;
    public readonly float Z;

    public static readonly Vec3 Zero = new( 0f, 0f, 0f );
    public static readonly Vec3 UnitX = new( 1f, 0f, 0f );
    public static readonly Vec3 UnitY = new( 0f, 1f, 0f );
    public static readonly Vec3 UnitZ = new( 0f, 0f, 1f );

    public Vec3( float x, float y, float z )
    {
        X = x;
        Y = y;
        Z = z;
    }

    public float LengthSq => X * X + Y * Y + Z * Z;
    public float Length => MathF.Sqrt( LengthSq );

    public Vec3 Normalized()
    {
        float len = Length;
        return len > 1e-6f ? new Vec3( X / len, Y / len, Z / len ) : Zero;
    }

    public static float Dot( in Vec3 a, in Vec3 b ) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;

    public static Vec3 Cross( in Vec3 a, in Vec3 b ) => new(
        a.Y * b.Z - a.Z * b.Y,
        a.Z * b.X - a.X * b.Z,
        a.X * b.Y - a.Y * b.X );

    public static Vec3 ClampMagnitude( in Vec3 v, float maxMag )
    {
        float sq = v.LengthSq;
        if ( sq <= maxMag * maxMag ) return v;
        float s = maxMag / MathF.Sqrt( sq );
        return new Vec3( v.X * s, v.Y * s, v.Z * s );
    }

    public static Vec3 operator +( in Vec3 a, in Vec3 b ) => new( a.X + b.X, a.Y + b.Y, a.Z + b.Z );
    public static Vec3 operator -( in Vec3 a, in Vec3 b ) => new( a.X - b.X, a.Y - b.Y, a.Z - b.Z );
    public static Vec3 operator -( in Vec3 a ) => new( -a.X, -a.Y, -a.Z );
    public static Vec3 operator *( in Vec3 a, float s ) => new( a.X * s, a.Y * s, a.Z * s );
    public static Vec3 operator *( float s, in Vec3 a ) => new( a.X * s, a.Y * s, a.Z * s );
    public static Vec3 operator /( in Vec3 a, float s ) => new( a.X / s, a.Y / s, a.Z / s );

    public bool Equals( Vec3 other ) => X == other.X && Y == other.Y && Z == other.Z;
    public override bool Equals( object obj ) => obj is Vec3 o && Equals( o );
    public override int GetHashCode() => HashCode.Combine( X, Y, Z );
    public override string ToString() => $"({X:F3}, {Y:F3}, {Z:F3})";
}

public readonly struct Vec2
{
    public readonly float X;
    public readonly float Y;

    public static readonly Vec2 Zero = new( 0f, 0f );

    public Vec2( float x, float y )
    {
        X = x;
        Y = y;
    }

    public static float Dot( in Vec2 a, in Vec2 b ) => a.X * b.X + a.Y * b.Y;
    public static Vec2 operator +( in Vec2 a, in Vec2 b ) => new( a.X + b.X, a.Y + b.Y );
    public static Vec2 operator -( in Vec2 a, in Vec2 b ) => new( a.X - b.X, a.Y - b.Y );
    public static Vec2 operator *( in Vec2 a, float s ) => new( a.X * s, a.Y * s );
}

public readonly struct Quat
{
    public readonly float X;
    public readonly float Y;
    public readonly float Z;
    public readonly float W;

    public static readonly Quat Identity = new( 0f, 0f, 0f, 1f );

    public Quat( float x, float y, float z, float w )
    {
        X = x;
        Y = y;
        Z = z;
        W = w;
    }

    public static Quat FromAxisAngle( in Vec3 axis, float radians )
    {
        Vec3 n = axis.Normalized();
        float half = 0.5f * radians;
        float s = MathF.Sin( half );
        return new Quat( n.X * s, n.Y * s, n.Z * s, MathF.Cos( half ) );
    }

    /// <summary>Intrinsic Z(yaw) - Y(pitch) - X(roll) rotation in right-handed +X fwd, +Y left, +Z up.</summary>
    public static Quat FromEulerRad( float rollX, float pitchY, float yawZ )
    {
        float hr = 0.5f * rollX, hp = 0.5f * pitchY, hy = 0.5f * yawZ;
        float cr = MathF.Cos( hr ), sr = MathF.Sin( hr );
        float cp = MathF.Cos( hp ), sp = MathF.Sin( hp );
        float cy = MathF.Cos( hy ), sy = MathF.Sin( hy );

        return new Quat(
            sr * cp * cy - cr * sp * sy,
            cr * sp * cy + sr * cp * sy,
            cr * cp * sy - sr * sp * cy,
            cr * cp * cy + sr * sp * sy );
    }

    public Quat Conjugate() => new( -X, -Y, -Z, W );

    public Quat Normalized()
    {
        float len = MathF.Sqrt( X * X + Y * Y + Z * Z + W * W );
        return len > 1e-6f ? new Quat( X / len, Y / len, Z / len, W / len ) : Identity;
    }

    public Vec3 Rotate( in Vec3 v )
    {
        // v + 2*q.xyz x (q.xyz x v + w*v)
        var qv = new Vec3( X, Y, Z );
        var t = Vec3.Cross( qv, v ) * 2f;
        return v + t * W + Vec3.Cross( qv, t );
    }

    public Vec3 RotateInverse( in Vec3 v ) => Conjugate().Rotate( v );

    public static Quat operator *( in Quat a, in Quat b ) => new(
        a.W * b.X + a.X * b.W + a.Y * b.Z - a.Z * b.Y,
        a.W * b.Y - a.X * b.Z + a.Y * b.W + a.Z * b.X,
        a.W * b.Z + a.X * b.Y - a.Y * b.X + a.Z * b.W,
        a.W * b.W - a.X * b.X - a.Y * b.Y - a.Z * b.Z );

    public Quat IntegrateAngularVelocity( in Vec3 omegaWorld, float dt )
    {
        float speed = omegaWorld.Length;
        if ( speed < 1e-7f ) return this;
        var dq = FromAxisAngle( omegaWorld / speed, speed * dt );
        return (dq * this).Normalized();
    }
}
