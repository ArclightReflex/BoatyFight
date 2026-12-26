using System;
using BoatyFight.Sim;

namespace BoatyFight;

/// <summary>
/// High-gravity blind-fire cannon shell projectile. Punches breaches into BoatEntity hulls
/// and triggers wave-making splashes + macro overtopping water packets when hitting the sea.
/// </summary>
public sealed class CannonShellProjectile : Component
{
    public Vec3 SimPos;
    public Vec3 SimVel;
    public ShipKey OwnerShip;
    private float _lifeSeconds;

    protected override void OnAwake()
    {
        var mr = Components.GetOrCreate<ModelRenderer>();
        mr.Model = Model.Load( "models/dev/sphere.vmdl" );
        mr.Tint = new Color( 0.12f, 0.12f, 0.14f );
        GameObject.WorldScale = Vector3.One * 0.34f; // intentionally oversized shell silhouette!
    }

    public void Launch( ShipKey owner, in Vec3 startMeters, in Vec3 dirWorld )
    {
        OwnerShip = owner;
        SimPos = startMeters;
        SimVel = dirWorld.Normalized() * FixedCannonState.MuzzleSpeed;
        WorldPosition = SimUnits.ToEnginePos( in SimPos );
    }

    protected override void OnFixedUpdate()
    {
        float dt = SimConstants.FixedDt;
        _lifeSeconds += dt;
        if ( _lifeSeconds > 8f )
        {
            GameObject.Destroy();
            return;
        }

        Vec3 prevPos = SimPos;
        FixedCannonState.StepBallistic( ref SimPos, ref SimVel, dt );
        Vec3 step = SimPos - prevPos;
        float dist = step.Length;

        if ( dist > 1e-4f )
        {
            Vec3 dir = step / dist;
            foreach ( var boat in BoatEntity.AllBoats )
            {
                if ( !boat.IsValid() || boat.Key == OwnerShip ) continue;
                if ( GridQueries.RaycastSolid( boat.Grid, in boat.SimBody.Pose, in prevPos, in dir, dist, out _, out Vec3 hitW ) )
                {
                    boat.ApplyBlastDamageWorld( in hitW, radiusMeters: 1.15f, maxDamage: 240, out int breached );
                    boat.QueueImpulseAtWorld( in hitW, dir * 1800f );
                    Log.Info( $"[Cannon] Direct hit on {boat.Key}! Breached {breached} cells (sunk={boat.IsSunk})." );
                    GameObject.Destroy();
                    return;
                }
            }
        }

        var ocean = OceanSurface.Current;
        if ( ocean != null )
        {
            float seaH = ocean.WaveField.SampleXY( SimPos.X, SimPos.Y, ocean.SimTick ).Height;
            if ( SimPos.Z <= seaH )
            {
                // Splash near an enemy boat -> artificial wave overtopping adds water packets into open deck!
                foreach ( var boat in BoatEntity.AllBoats )
                {
                    if ( !boat.IsValid() ) continue;
                    float dx = boat.SimBody.Pose.Position.X - SimPos.X;
                    float dy = boat.SimBody.Pose.Position.Y - SimPos.Y;
                    float d = MathF.Sqrt( dx * dx + dy * dy );
                    if ( d < 7.5f )
                    {
                        float strength = (1f - d / 7.5f) * 1.4f;
                        int idx = GridQueries.FindNearestHoldableCell( boat.Grid, new Vec3( 0f, 0f, 0.75f ) );
                        if ( idx >= 0 )
                            boat.Grid.AddWaterToCell( idx, strength, isOvertop: true );
                        boat.QueueImpulseAtWorld(
                            boat.SimBody.Pose.Position,
                            new Vec3( dx / MathF.Max( d, 0.5f ), dy / MathF.Max( d, 0.5f ), 0.35f ).Normalized() * (1400f * strength) );
                    }
                }
                Log.Info( $"[Cannon] Splash at ({SimPos.X:F1}, {SimPos.Y:F1}) — overtopping wave created!" );
                GameObject.Destroy();
                return;
            }
        }

        WorldPosition = SimUnits.ToEnginePos( in SimPos );
    }
}
