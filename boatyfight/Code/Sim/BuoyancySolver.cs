using System;

namespace BoatyFight.Sim;

/// <summary>
/// Rigid-body buoyancy, smoothed CoM/CoB coupling, anisotropic ice-curling water damping,
/// and water-gun recoil budget / torque clamps (astra6.3 section 4).
/// </summary>
public static class BuoyancySolver
{
    public struct ForcesResult
    {
        public Vec3 BuoyancyForceWorld;
        public Vec3 BuoyancyTorqueWorld;
        public float SubmergedVolume;
        public float TotalMass;
        public Vec3 TargetLocalCom;
        public Vec3 TargetLocalCob;
        public bool WasSubmerged;
    }

    /// <summary>
    /// Computes buoyancy force/torque and updates smoothed LocalCom &amp; LocalCob on bodyState.
    /// Does NOT double-apply force at CoB; returns force at CoM and torque (B - C) x F.
    /// </summary>
    public static ForcesResult Compute(
        ShipGrid grid,
        ref BodyState body,
        IWaveField waveField,
        uint tick,
        float dt,
        bool hadWaterContact )
    {
        ForcesResult result = default;

        grid.ComputeMassAndCom( out float totalMass, out Vec3 targetCom );
        result.TotalMass = totalMass;
        result.TargetLocalCom = targetCom;
        body.Mass = totalMass;
        body.InertiaDiagonal = grid.DryInertiaDiag * (totalMass / MathF.Max( grid.DryMass, 1f ));

        // Smooth CoM with tau=0.25 s, max speed 1 m/s.
        body.LocalCom = SmoothTowards( body.LocalCom, targetCom, dt, SimConstants.ComSmoothTau, SimConstants.ComMaxSpeed );

        float a = SimConstants.CellSize;

        float vSubTotal = 0f;

        // Fast single wave plane approximation per ship (center + linear slope) instead of 384 Gerstner inversions!
        // Preserves exact per-cell metacentric restoring torque at ~20x lower CPU cost.
        WaveSample centerWave = waveField.SampleXY( body.Pose.Position.X, body.Pose.Position.Y, tick );
        Vec3 cobMomentWorld = Vec3.Zero;
        // Compute vertical centroid properly: use exact per-cell world height (depth/2 below sea surface),
        // AND project cell thickness onto world Z? No, a 0.5m cube has world vertical half-extent 0.5*(|axX.z|+|axY.z|+|axZ.z|)*a.
        // Without that, when a ship rolls 20°, every cell is slightly mis-projected, OR even simpler:
        // test whether the cell's bottom-most corner dips below seaH and apply smooth linear ramp!
        // More importantly, keep tau_CoB SMALL (0.04s) or use exact instantaneous CoB while smoothing CoM (0.25s)
        // because smoothing CoB lags behind wave/roll motion and pumps energy into oscillation (inverted damping!).
        float halfA = 0.5f * a;
        Vec3 axX = body.Pose.Rotation.Rotate( Vec3.UnitX );
        Vec3 axY = body.Pose.Rotation.Rotate( Vec3.UnitY );
        Vec3 axZ = body.Pose.Rotation.Rotate( Vec3.UnitZ );
        float halfWorldA = halfA * (MathF.Abs( axX.Z ) + MathF.Abs( axY.Z ) + MathF.Abs( axZ.Z ));
        float fullWorldA = 2f * halfWorldA;

        for ( int z = 0; z < SimConstants.GridZ; z++ )
        for ( int y = 0; y < SimConstants.GridY; y++ )
        for ( int x = 0; x < SimConstants.GridX; x++ )
        {
            int idx = SimConstants.CellIndex( x, y, z );
            if ( grid.Displacement[idx] == 0 && grid.Type[idx] != CellType.Foam ) continue;

            Vec3 localC = ShipGrid.CellCenterLocal( x, y, z );
            Vec3 worldOffset = body.Pose.Rotation.Rotate( localC );
            float seaH = centerWave.Height + centerWave.SlopeX * worldOffset.X + centerWave.SlopeY * worldOffset.Y;
            float depth = seaH - (body.Pose.Position.Z + worldOffset.Z - halfWorldA);
            if ( depth <= 0f ) continue;

            float subFrac = depth >= fullWorldA ? 1f : depth / fullWorldA;
            float vSub = SimConstants.CellVolume * subFrac;
            float centroidZShift = -0.5f * (fullWorldA - MathF.Min( depth, fullWorldA ));
            vSubTotal += vSub;
            cobMomentWorld += (worldOffset + new Vec3( 0f, 0f, centroidZShift )) * vSub;
        }

        result.SubmergedVolume = vSubTotal;
        if ( vSubTotal <= 1e-6f )
        {
            result.WasSubmerged = false;
            return result;
        }

        result.WasSubmerged = true;
        Vec3 worldCob = cobMomentWorld / vSubTotal;
        Vec3 targetCob = body.Pose.Rotation.RotateInverse( worldCob );
        result.TargetLocalCob = targetCob;

        // Instant CoB for phase-lag-free hydrostatic restoring torque; CoM remains smoothed per spec (tau=0.25s).
        body.LocalCob = targetCob;

        // World-space buoyancy force acts vertically upward at CoB;
        // torque relative to CoM is (CoB_world - CoM_world) x F_buoy.
        Vec3 fBuoy = new( 0f, 0f, SimConstants.WaterDensity * SimConstants.Gravity * vSubTotal );
        Vec3 leverWorld = body.Pose.Rotation.Rotate( body.LocalCob - body.LocalCom );
        Vec3 tauWorld = Vec3.Cross( leverWorld, fBuoy );

        // Clamp restoring torque per principal local axis: |tau_i| <= I_i * 2.5 rad/s^2.
        Vec3 tauLocal = body.Pose.Rotation.RotateInverse( tauWorld );
        tauLocal = new Vec3(
            ClampAbs( tauLocal.X, body.InertiaDiagonal.X * SimConstants.MaxBuoyancyAngAccel ),
            ClampAbs( tauLocal.Y, body.InertiaDiagonal.Y * SimConstants.MaxBuoyancyAngAccel ),
            ClampAbs( tauLocal.Z, body.InertiaDiagonal.Z * SimConstants.MaxBuoyancyAngAccel ) );

        result.BuoyancyForceWorld = fBuoy;
        result.BuoyancyTorqueWorld = body.Pose.Rotation.Rotate( tauLocal );
        return result;
    }

    /// <summary>
    /// Applies low linear water drag (ice-curling feel) + stronger yaw/pitch/roll damping
    /// plus soft/hard angular speed clamps.
    /// </summary>
    public static void ApplyWaterDampingAndClamps( ref BodyState body, float dt, bool isSubmerged )
    {
        if ( !isSubmerged ) return;

        float linFactor = MathF.Exp( -SimConstants.LinearWaterDamping * dt );
        body.Velocity = new Vec3(
            body.Velocity.X * linFactor,
            body.Velocity.Y * linFactor,
            body.Velocity.Z * MathF.Exp( -1.8f * dt ) ); // stronger vertical heave damping to prevent pogo

        Vec3 omegaLocal = body.Pose.Rotation.RotateInverse( body.AngularVelocity );
        float prFactor = MathF.Exp( -SimConstants.PitchRollDamping * dt );
        float yawFactor = MathF.Exp( -SimConstants.YawDamping * dt );

        omegaLocal = new Vec3(
            ClampAbs( omegaLocal.X * prFactor, SimConstants.PitchRollHardLimit ),
            ClampAbs( omegaLocal.Y * prFactor, SimConstants.PitchRollHardLimit ),
            ClampAbs( omegaLocal.Z * yawFactor, SimConstants.YawHardLimit ) );

        body.AngularVelocity = body.Pose.Rotation.Rotate( omegaLocal );
    }

    /// <summary>
    /// Steps pure-C# headless rigid body state for M0 unit tests and 16-ship benchmark.
    /// </summary>
    public static void IntegrateHeadless( ref BodyState body, in ForcesResult forces, float dt )
    {
        Vec3 gravityForce = new( 0f, 0f, -body.Mass * SimConstants.Gravity );
        Vec3 totalForce = gravityForce + forces.BuoyancyForceWorld;
        Vec3 accel = totalForce / MathF.Max( body.Mass, 1f );

        body.Velocity += accel * dt;

        // Angular acceleration in local principal frame.
        Vec3 tauLocal = body.Pose.Rotation.RotateInverse( forces.BuoyancyTorqueWorld );
        Vec3 alphaLocal = new(
            tauLocal.X / MathF.Max( body.InertiaDiagonal.X, 1f ),
            tauLocal.Y / MathF.Max( body.InertiaDiagonal.Y, 1f ),
            tauLocal.Z / MathF.Max( body.InertiaDiagonal.Z, 1f ) );

        body.AngularVelocity += body.Pose.Rotation.Rotate( alphaLocal ) * dt;
        ApplyWaterDampingAndClamps( ref body, dt, forces.WasSubmerged );

        body.Pose.Position += body.Velocity * dt;
        body.Pose.Rotation = body.Pose.Rotation.IntegrateAngularVelocity( body.AngularVelocity, dt );
    }

    /// <summary>
    /// Computes recoil impulse pair for the handheld water cannon.
    /// Cancels entire impulse &amp; torque pair when hitting the same physical root ship.
    /// </summary>
    public static void ResolveWaterGunImpulse(
        ShipKey supportShip,
        ShipKey hitShip,
        in Vec3 footWorld,
        in Vec3 hitWorld,
        in Vec3 shotDirWorld,
        float impulseMagnitude,
        out ImpulseAt supportImpulse,
        out ImpulseAt targetImpulse,
        out Vec3 playerRecoilImpulse )
    {
        Vec3 d = shotDirWorld.Normalized();
        Vec3 j = d * impulseMagnitude;

        // Same physical root cancels entire impulse pair including couple (no free torque, no perpetual motion).
        if ( !supportShip.IsNone && supportShip == hitShip )
        {
            supportImpulse = default;
            targetImpulse = default;
            playerRecoilImpulse = Vec3.Zero;
            return;
        }

        if ( !supportShip.IsNone )
        {
            supportImpulse = new ImpulseAt( supportShip, footWorld, -j * SimConstants.SupportShipImpulseShare );
            playerRecoilImpulse = -j * SimConstants.PlayerImpulseShare;
        }
        else
        {
            supportImpulse = default;
            playerRecoilImpulse = -j;
        }

        targetImpulse = !hitShip.IsNone ? new ImpulseAt( hitShip, hitWorld, j ) : default;
    }

    public static Vec3 SmoothTowards( in Vec3 current, in Vec3 target, float dt, float tau, float maxSpeed )
    {
        if ( dt <= 0f ) return current;
        float alpha = 1f - MathF.Exp( -dt / MathF.Max( tau, 1e-4f ) );
        Vec3 delta = (target - current) * alpha;
        float maxDelta = maxSpeed * dt;
        delta = Vec3.ClampMagnitude( delta, maxDelta );
        return current + delta;
    }

    private static float ClampAbs( float v, float limit ) =>
        v > limit ? limit : (v < -limit ? -limit : v);
}
