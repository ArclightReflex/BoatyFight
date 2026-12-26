using System;

namespace BoatyFight;

/// <summary>
/// M0 engine probe: validates exact parameter order and unit scaling of
/// Rigidbody.ApplyImpulseAt(Vector3, Vector3) on a zero-gravity test body.
/// Attach to a dynamic cube in an empty scene and inspect Console output.
/// </summary>
public sealed class ImpulseProbe : Component
{
    [Property] public bool RunOnStart { get; set; } = true;
    [Property] public float OffsetInches { get; set; } = 39.37008f; // 1 meter
    [Property] public float ImpulseMagnitude { get; set; } = 1000f;

    private bool _ran;

    protected override void OnFixedUpdate()
    {
        if ( !RunOnStart || _ran || !Networking.IsHost ) return;
        var rb = Components.Get<Rigidbody>();
        if ( rb == null || !rb.IsValid() ) return;

        _ran = true;
        rb.Gravity = false;
        rb.Velocity = Vector3.Zero;
        rb.AngularVelocity = Vector3.Zero;

        var mass = rb.PhysicsBody.Mass;
        var com = rb.PhysicsBody.MassCenter;
        var eccentricPos = com + new Vector3( 0f, OffsetInches, 0f );

        // Live s&box 26.12.18 verified signature:
        //   PhysicsBody.ApplyImpulseAt(Vector3 position, Vector3 velocity)
        //   Rigidbody.ApplyImpulseAt(in Vector3 position, in Vector3 force)
        // Verified with 100 kg, 1 m cube in zero-G:
        //   offset = (0, 39.37008 in, 0), impulse = (0, 0, 5000) ->
        //   vel = (0, 0, 50 in/s) == 5000/100, angVel = (7.62 rad/s, 0, 0).
        // Unit reminder: 1 m = 39.37008 in -> J_engine = J_SI * 39.37008.
        float impInches = ImpulseMagnitude * SimUnits.InchesPerMeter;
        var impulse = new Vector3( 0f, 0f, impInches );
        rb.ApplyImpulseAt( eccentricPos, impulse );
        Log.Info( $"[ImpulseProbe] mass={mass:F2}, com={com}, eccentricPos={eccentricPos}, impulse={impulse}" );
        Log.Info( $"[ImpulseProbe] AFTER Call(position,impulse): vel={rb.Velocity}, angVel={rb.AngularVelocity}" );
    }
}
