using System;

namespace BoatyFight.Sim;

/// <summary>
/// Handheld water gun: infinite-ammo primary weapon &amp; sole active propulsion tool.
/// Hold mouse to charge launch power; holding past MaxChargeSeconds causes a harmless
/// burst (0 HP damage) that spills water at the player's standing cell.
/// </summary>
public struct HandheldWaterGun
{
    public const float MinPulseCharge = 0.20f;
    public const float FullChargeSeconds = 2.2f;
    public const float OverchargeBurstSeconds = 2.9f;
    public const float SeaRechargeSeconds = 11.0f; // slow recharge from open sea
    public const float BilgeRechargeSeconds = 5.0f; // faster when pumping interior bilge
    public const float BurstSpillCells = 0.35f; // ~43.75 kg low-penalty water spill
    public const float MaxImpulseNs = 650.0f; // tuned for ice-curling nudge; clamped per-ship per-tick

    public float TankFill;        // [0..1]
    public float ChargeSeconds;   // active hold timer
    public bool IsCharging;

    public readonly struct FireEvent
    {
        public readonly bool Fired;
        public readonly bool Bursted;
        public readonly float Power01;
        public readonly float ImpulseNs;
        public readonly float SpillCells;
        public readonly float TankConsumed;

        public FireEvent( bool fired, bool bursted, float power01, float impulseNs, float spillCells, float tankConsumed )
        {
            Fired = fired;
            Bursted = bursted;
            Power01 = power01;
            ImpulseNs = impulseNs;
            SpillCells = spillCells;
            TankConsumed = tankConsumed;
        }
    }

    public static HandheldWaterGun CreateFull() => new() { TankFill = 1.0f };

    /// <summary>
    /// Slow recharge supporting pause/resume. Bilge suction pulls real water from ShipGrid ledger.
    /// </summary>
    public float Recharge( float dt, bool fromBilge, ShipGrid ship, int cellIdx )
    {
        if ( dt <= 0f || TankFill >= 1f ) return 0f;
        float rate = fromBilge ? (1f / BilgeRechargeSeconds) : (1f / SeaRechargeSeconds);
        float want = MathF.Min( 1f - TankFill, rate * dt );

        if ( fromBilge && ship != null )
        {
            // 1 full tank = 0.40 cell units (50 L).
            const float cellPerFullTank = 0.40f;
            float pulled = ship.PumpWaterFromCell( cellIdx, want * cellPerFullTank );
            float added = pulled / cellPerFullTank;
            TankFill = MathF.Min( 1f, TankFill + added );
            return added;
        }

        TankFill = MathF.Min( 1f, TankFill + want );
        return want;
    }

    /// <summary>
    /// Advances hold-to-charge state. Returns FireEvent when released or when overcharge bursts.
    /// </summary>
    public FireEvent UpdateCharge( bool holdFire, float dt, ShipGrid standingShip, int standingCellIdx )
    {
        if ( holdFire )
        {
            if ( !IsCharging )
            {
                if ( TankFill < MinPulseCharge )
                    return default;
                IsCharging = true;
                ChargeSeconds = 0f;
            }

            ChargeSeconds += dt;
            if ( ChargeSeconds >= OverchargeBurstSeconds )
            {
                // Harmless burst (炸膛): 0 HP damage, spills water at current cell &amp; empties charge.
                IsCharging = false;
                ChargeSeconds = 0f;
                float spend = MathF.Min( TankFill, 0.25f );
                TankFill -= spend;

                float spilled = BurstSpillCells;
                if ( standingShip != null && standingCellIdx >= 0 )
                {
                    spilled = standingShip.AddWaterToCell( standingCellIdx, BurstSpillCells, isOvertop: false );
                }
                return new FireEvent( fired: false, bursted: true, power01: 0f, impulseNs: 0f, spillCells: spilled, tankConsumed: spend );
            }
            return default;
        }

        if ( IsCharging )
        {
            float power = MathFEx.Clamp( ChargeSeconds / FullChargeSeconds, MinPulseCharge, 1f );
            float cost = MathF.Min( TankFill, 0.15f + 0.35f * power );
            IsCharging = false;
            ChargeSeconds = 0f;
            if ( TankFill < MinPulseCharge ) return default;

            TankFill -= cost;
            return new FireEvent(
                fired: true,
                bursted: false,
                power01: power,
                impulseNs: MaxImpulseNs * power,
                spillCells: 0f,
                tankConsumed: cost );
        }

        return default;
    }
}

/// <summary>
/// Heavy ship-mounted fixed cannon: requires physically carrying &amp; loading an oversized shell.
/// Fires blind-fire high-gravity parabolic projectiles with massive damage &amp; wave-making power.
/// </summary>
public struct FixedCannonState
{
    public const float ShellMassKg = 48.0f;         // heavy deck cargo affects CoM
    public const float CannonGravityScale = 1.85f;  // high-gravity blind-fire arc
    public const float MuzzleSpeed = 19.5f;         // m/s (flight ~0.9-2.4 s)
    public const float RecoilImpulseNs = 2200.0f;   // noticeable hull kick / rock
    public const float MinElevationDeg = 5.0f;
    public const float MaxElevationDeg = 68.0f;
    public const float ReloadCooldownSec = 2.0f;

    public bool HasLoadedShell;
    public float YawDeg;
    public float ElevationDeg;
    public float CooldownRemaining;

    public bool TryLoadShell()
    {
        if ( HasLoadedShell ) return false;
        HasLoadedShell = true;
        return true;
    }

    public void AdjustAim( float yawDeg, float elevationDeg )
    {
        YawDeg = yawDeg;
        ElevationDeg = MathFEx.Clamp( elevationDeg, MinElevationDeg, MaxElevationDeg );
    }

    public bool TryFire( out float recoilImpulseNs )
    {
        if ( !HasLoadedShell || CooldownRemaining > 0f )
        {
            recoilImpulseNs = 0f;
            return false;
        }

        HasLoadedShell = false;
        CooldownRemaining = ReloadCooldownSec;
        recoilImpulseNs = RecoilImpulseNs;
        return true;
    }

    public void Tick( float dt )
    {
        if ( CooldownRemaining > 0f )
            CooldownRemaining = MathF.Max( 0f, CooldownRemaining - dt );
    }

    public static void StepBallistic( ref Vec3 pos, ref Vec3 vel, float dt )
    {
        vel = new Vec3( vel.X, vel.Y, vel.Z - SimConstants.Gravity * CannonGravityScale * dt );
        pos += vel * dt;
    }
}

/// <summary>
/// Per-ship fixed-size MathF helper compatibility for net10/s&amp;box.
/// </summary>
internal static class MathFEx
{
    public static float Clamp( float v, float min, float max ) =>
        v < min ? min : (v > max ? max : v);
}
