using System;

namespace BoatyFight.Sim;

public readonly struct GerstnerBand
{
    public readonly float DirX;
    public readonly float DirY;
    public readonly float Wavelength; // meters
    public readonly float Amplitude;  // meters
    public readonly float Steepness;  // Q in [0..1] contribution
    public readonly float PhaseOffset;

    public readonly float K;     // 2*pi / wavelength
    public readonly float Omega; // sqrt(g * k)

    public GerstnerBand( float dirX, float dirY, float wavelength, float amplitude, float steepness, float phaseOffset )
    {
        float len = MathF.Sqrt( dirX * dirX + dirY * dirY );
        if ( len < 1e-6f ) { dirX = 1f; dirY = 0f; len = 1f; }
        DirX = dirX / len;
        DirY = dirY / len;
        Wavelength = wavelength;
        Amplitude = amplitude;
        Steepness = steepness;
        PhaseOffset = phaseOffset;
        K = (2f * MathF.PI) / wavelength;
        Omega = MathF.Sqrt( SimConstants.Gravity * K );
    }
}

/// <summary>
/// Deterministic 3-band low-steepness Gerstner ocean field (total steepness &lt;= 0.35).
/// Zero allocations. CPU authoritative source; client shader mirrors the same 3 bands.
/// </summary>
public sealed class GerstnerWaveField : IWaveField
{
    public const int BandCount = 3;

    public readonly GerstnerBand Band0;
    public readonly GerstnerBand Band1;
    public readonly GerstnerBand Band2;
    public readonly float TotalSteepness;
    public readonly float MaxAmplitude;

    public GerstnerWaveField( in GerstnerBand b0, in GerstnerBand b1, in GerstnerBand b2 )
    {
        // Enforce astra6.3 steepness cap: sum(Q_i) <= 0.35 so inverse Jacobian always converges cleanly.
        float sumQ = b0.Steepness + b1.Steepness + b2.Steepness;
        float scale = sumQ > 0.35f ? 0.35f / sumQ : 1.0f;

        Band0 = ScaleSteepness( in b0, scale );
        Band1 = ScaleSteepness( in b1, scale );
        Band2 = ScaleSteepness( in b2, scale );
        TotalSteepness = Band0.Steepness + Band1.Steepness + Band2.Steepness;
        MaxAmplitude = Band0.Amplitude + Band1.Amplitude + Band2.Amplitude;
    }

    private static GerstnerBand ScaleSteepness( in GerstnerBand b, float scale ) =>
        new( b.DirX, b.DirY, b.Wavelength, b.Amplitude, b.Steepness * scale, b.PhaseOffset );

    public static GerstnerWaveField CreatePreset( SeaState seaState, uint seed )
    {
        // Deterministic angle jitter from seed.
        float baseAngle = ((seed & 0xFFFFu) / 65536.0f) * (2f * MathF.PI);
        float p0 = (((seed >> 16) & 0xFFu) / 256.0f) * (2f * MathF.PI);
        float p1 = (((seed >> 24) & 0xFFu) / 256.0f) * (2f * MathF.PI);
        float p2 = ((seed * 2654435761u >> 24) / 256.0f) * (2f * MathF.PI);

        float ampScale = seaState switch
        {
            SeaState.Calm => 0.35f,
            SeaState.Swell => 1.0f,
            SeaState.Storm => 1.85f,
            _ => 1.0f,
        };

        float qScale = seaState switch
        {
            SeaState.Calm => 0.35f,
            SeaState.Swell => 0.75f,
            SeaState.Storm => 1.0f,
            _ => 0.75f,
        };

        var b0 = new GerstnerBand( MathF.Cos( baseAngle ), MathF.Sin( baseAngle ), 38f, 0.55f * ampScale, 0.16f * qScale, p0 );
        var b1 = new GerstnerBand( MathF.Cos( baseAngle + 1.05f ), MathF.Sin( baseAngle + 1.05f ), 21f, 0.30f * ampScale, 0.12f * qScale, p1 );
        var b2 = new GerstnerBand( MathF.Cos( baseAngle - 1.35f ), MathF.Sin( baseAngle - 1.35f ), 11f, 0.14f * ampScale, 0.07f * qScale, p2 );
        return new GerstnerWaveField( in b0, in b1, in b2 );
    }

    public static GerstnerWaveField CreateFlat()
    {
        var z = new GerstnerBand( 1f, 0f, 30f, 0f, 0f, 0f );
        return new GerstnerWaveField( in z, in z, in z );
    }

    public WaveSample SampleXY( float worldX, float worldY, uint tick )
    {
        return SampleXY( worldX, worldY, tick * SimConstants.FixedDt );
    }

    /// <summary>
    /// Evaluates height and surface slope at displaced world (X, Y) using 5 fixed Newton iterations
    /// to invert the horizontal Gerstner displacement.
    /// </summary>
    public WaveSample SampleXY( float worldX, float worldY, float t )
    {
        if ( MaxAmplitude <= 1e-6f )
            return new WaveSample( 0f, 0f, 0f );

        // Initial guess: rest point = query point.
        float rx = worldX;
        float ry = worldY;

        for ( int iter = 0; iter < 5; iter++ )
        {
            EvaluateDisplacementAndJacobian( rx, ry, t, out float dx, out float dy, out float jxx, out float jxy, out float jyy );
            float fx = (rx + dx) - worldX;
            float fy = (ry + dy) - worldY;

            float det = jxx * jyy - jxy * jxy;
            if ( det < 1e-4f ) break;
            float invDet = 1f / det;
            rx -= (jyy * fx - jxy * fy) * invDet;
            ry -= (-jxy * fx + jxx * fy) * invDet;
        }

        EvaluateHeightAndSlope( rx, ry, t, out float h, out float dhdx, out float dhdy );
        return new WaveSample( h, dhdx, dhdy );
    }

    private void EvaluateDisplacementAndJacobian(
        float rx, float ry, float t,
        out float dx, out float dy,
        out float jxx, out float jxy, out float jyy )
    {
        dx = 0f; dy = 0f;
        jxx = 1f; jxy = 0f; jyy = 1f;
        AccumDisp( in Band0, rx, ry, t, ref dx, ref dy, ref jxx, ref jxy, ref jyy );
        AccumDisp( in Band1, rx, ry, t, ref dx, ref dy, ref jxx, ref jxy, ref jyy );
        AccumDisp( in Band2, rx, ry, t, ref dx, ref dy, ref jxx, ref jxy, ref jyy );
    }

    private static void AccumDisp(
        in GerstnerBand b, float rx, float ry, float t,
        ref float dx, ref float dy,
        ref float jxx, ref float jxy, ref float jyy )
    {
        if ( b.Amplitude <= 1e-6f ) return;
        float phase = b.K * (b.DirX * rx + b.DirY * ry) - b.Omega * t + b.PhaseOffset;
        float c = MathF.Cos( phase );
        float s = MathF.Sin( phase );
        // Horizontal displacement magnitude <= Q / K keeps Jacobian strictly positive definite.
        float horiz = b.Steepness / b.K;
        dx += b.DirX * horiz * c;
        dy += b.DirY * horiz * c;

        float qS = b.Steepness * s;
        jxx -= qS * b.DirX * b.DirX;
        jxy -= qS * b.DirX * b.DirY;
        jyy -= qS * b.DirY * b.DirY;
    }

    private void EvaluateHeightAndSlope( float rx, float ry, float t, out float h, out float dhdx, out float dhdy )
    {
        h = 0f;
        float dHdrx = 0f, dHdry = 0f;
        float jxx = 1f, jxy = 0f, jyy = 1f;
        float dummyDx = 0f, dummyDy = 0f;

        AccumFull( in Band0, rx, ry, t, ref h, ref dHdrx, ref dHdry, ref dummyDx, ref dummyDy, ref jxx, ref jxy, ref jyy );
        AccumFull( in Band1, rx, ry, t, ref h, ref dHdrx, ref dHdry, ref dummyDx, ref dummyDy, ref jxx, ref jxy, ref jyy );
        AccumFull( in Band2, rx, ry, t, ref h, ref dHdrx, ref dHdry, ref dummyDx, ref dummyDy, ref jxx, ref jxy, ref jyy );

        // Transform rest-space gradient to displaced world XY gradient via J^-T.
        float det = jxx * jyy - jxy * jxy;
        if ( det > 1e-4f )
        {
            float invDet = 1f / det;
            dhdx = (jyy * dHdrx - jxy * dHdry) * invDet;
            dhdy = (-jxy * dHdrx + jxx * dHdry) * invDet;
        }
        else
        {
            dhdx = dHdrx;
            dhdy = dHdry;
        }
    }

    private static void AccumFull(
        in GerstnerBand b, float rx, float ry, float t,
        ref float h, ref float dHdrx, ref float dHdry,
        ref float dx, ref float dy,
        ref float jxx, ref float jxy, ref float jyy )
    {
        if ( b.Amplitude <= 1e-6f ) return;
        float phase = b.K * (b.DirX * rx + b.DirY * ry) - b.Omega * t + b.PhaseOffset;
        float c = MathF.Cos( phase );
        float s = MathF.Sin( phase );

        h += b.Amplitude * s;
        float akc = b.Amplitude * b.K * c;
        dHdrx += akc * b.DirX;
        dHdry += akc * b.DirY;

        float horiz = b.Steepness / b.K;
        dx += b.DirX * horiz * c;
        dy += b.DirY * horiz * c;

        float qS = b.Steepness * s;
        jxx -= qS * b.DirX * b.DirX;
        jxy -= qS * b.DirX * b.DirY;
        jyy -= qS * b.DirY * b.DirY;
    }

    /// <summary>
    /// Evaluates surface directly at a rest point (useful for comparing against client vertex shader).
    /// </summary>
    public Vec3 EvaluateRestPoint( float rx, float ry, float t )
    {
        float h = 0f, dx = 0f, dy = 0f;
        EvalBandRest( in Band0, rx, ry, t, ref dx, ref dy, ref h );
        EvalBandRest( in Band1, rx, ry, t, ref dx, ref dy, ref h );
        EvalBandRest( in Band2, rx, ry, t, ref dx, ref dy, ref h );
        return new Vec3( rx + dx, ry + dy, h );
    }

    private static void EvalBandRest( in GerstnerBand b, float rx, float ry, float t, ref float dx, ref float dy, ref float h )
    {
        if ( b.Amplitude <= 1e-6f ) return;
        float phase = b.K * (b.DirX * rx + b.DirY * ry) - b.Omega * t + b.PhaseOffset;
        float c = MathF.Cos( phase );
        float s = MathF.Sin( phase );
        float horiz = b.Steepness / b.K;
        dx += b.DirX * horiz * c;
        dy += b.DirY * horiz * c;
        h += b.Amplitude * s;
    }
}
