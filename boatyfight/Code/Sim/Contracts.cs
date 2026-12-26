using System;

namespace BoatyFight.Sim;

/// <summary>
/// Frozen M0 constants &amp; contracts from astra6.3 review.
/// </summary>
public static class SimConstants
{
    public const ushort ProtocolVersion = 1;
    public const ushort GridVersion = 1;

    // Fixed grid layout: 24 forward (+X) x 12 left (+Y) x 6 up (+Z) = 1728 addresses.
    public const int GridX = 24;
    public const int GridY = 12;
    public const int GridZ = 6;
    public const int CellCount = GridX * GridY * GridZ; // 1728
    public const int MaxSolidCells = 800;
    public const int MaxCoarseBoxesPerShip = 64;
    public const int MaxBuoyancyClusters = 24;
    public const int MaxShips = 16;
    public const int MaxDynamicDebris = 16;
    public const int MaxProjectiles = 64;
    public const int MaxWaterPackets = 128;

    // Physical units (meters, kg, seconds, radians).
    public const float CellSize = 0.5f; // a = 0.5 m
    public const float CellVolume = CellSize * CellSize * CellSize; // 0.125 m^3
    public const float WaterDensity = 1000.0f; // kg/m^3
    public const float WaterMassPerFullCell = WaterDensity * CellVolume; // 125 kg
    public const float Gravity = 9.81f;
    public const float InchesPerMeter = 39.37008f;

    // Timing.
    public const int TickHz = 30;
    public const float FixedDt = 1.0f / TickHz; // 33.333 ms
    public const int PoseSendHz = 15;
    public const int CaHz = 10;
    public const int CaRotationSlots = 3; // 6/5/5 rotation for 16 ships at 30 Hz
    public const int WaterFrameHz = 2;

    // CA stability limits (astra6.3 section 4).
    public const float MaxWaterPerCell = 1.5f;
    public const float OverpressureSlope = 2.0f; // L <= 2
    public const float CaKDefault = 0.035f; // 0.35 s^-1 * 0.1 s
    public const float CaKMax = 1.0f / 24.0f; // ~0.0416667
    public const float CaMaxFluxPerEdge = 0.12f;

    // Buoyancy / rigid body coupling clamps (astra6.3 section 4).
    public const float ComSmoothTau = 0.25f;
    public const float CobSmoothTau = 0.12f;
    public const float ComMaxSpeed = 1.0f;
    public const float CobMaxSpeed = 2.0f;
    public const float MaxBuoyancyAngAccel = 2.5f; // rad/s^2 per principal axis
    public const float LinearWaterDamping = 0.06f; // s^-1
    public const float YawDamping = 1.6f; // s^-1
    public const float PitchRollDamping = 0.9f; // s^-1
    public const float WaterGunMaxDeltaVPerSec = 1.5f; // m/s per s (cumulative per ship)
    public const float WaterGunMaxDeltaOmegaPerSec = 1.2f; // rad/s per s
    public const float YawSoftLimit = 0.9f; // rad/s
    public const float YawHardLimit = 1.4f; // rad/s
    public const float PitchRollHardLimit = 2.0f; // rad/s
    public const float SupportShipImpulseShare = 0.95f;
    public const float PlayerImpulseShare = 0.05f;

    // Network water frame format (astra6.3 section 2).
    public const int WaterFrameHeaderBytes = 16;
    public const int WaterFramePayloadBytes = CellCount / 2; // 864 bytes (4-bit nibbles)
    public const int WaterFrameTotalBytes = WaterFrameHeaderBytes + WaterFramePayloadBytes; // 880 bytes

    // Grid indexing: x + 24*(y + 12*z).
    public static int CellIndex( int x, int y, int z ) => x + GridX * (y + GridY * z);

    public static bool InBounds( int x, int y, int z ) =>
        (uint)x < GridX && (uint)y < GridY && (uint)z < GridZ;

    public static void IndexToCoord( int idx, out int x, out int y, out int z )
    {
        x = idx % GridX;
        int t = idx / GridX;
        y = t % GridY;
        z = t / GridY;
    }
}

/// <summary>
/// Packs a 0..15 slot index and 28-bit generation into a single u32. Value 0 means "no ship".
/// </summary>
public readonly struct ShipKey : IEquatable<ShipKey>
{
    public readonly uint Value;

    public static readonly ShipKey None = new( 0 );

    public ShipKey( uint value )
    {
        Value = value;
    }

    public static ShipKey Create( int slot, uint generation )
    {
        if ( (uint)slot >= SimConstants.MaxShips ) throw new ArgumentOutOfRangeException( nameof( slot ) );
        if ( generation == 0 ) throw new ArgumentOutOfRangeException( nameof( generation ), "Generation must be >= 1." );
        return new ShipKey( ((generation & 0x0FFFFFFFu) << 4) | ((uint)slot & 0xFu) );
    }

    public bool IsNone => Value == 0;
    public int Slot => (int)(Value & 0xFu);
    public uint Generation => Value >> 4;

    public bool Equals( ShipKey other ) => Value == other.Value;
    public override bool Equals( object obj ) => obj is ShipKey o && Equals( o );
    public override int GetHashCode() => (int)Value;
    public static bool operator ==( ShipKey a, ShipKey b ) => a.Value == b.Value;
    public static bool operator !=( ShipKey a, ShipKey b ) => a.Value != b.Value;
    public override string ToString() => IsNone ? "ShipKey(None)" : $"ShipKey(slot={Slot},gen={Generation})";
}

/// <summary>
/// Wrap-safe modular comparison for u32 tick, sequence, and topology revision counters.
/// </summary>
public static class SeqMath
{
    public static bool IsNewer( uint a, uint b ) => (int)(a - b) > 0;
    public static bool IsNewerOrEqual( uint a, uint b ) => (int)(a - b) >= 0;
    public static int Diff( uint a, uint b ) => (int)(a - b);
}

public interface ISimulationClock
{
    uint Tick { get; }
    float TimeSeconds { get; }
    float FixedDt { get; }
}

public readonly struct WaveSample
{
    public readonly float Height;
    public readonly float SlopeX; // dh/dx
    public readonly float SlopeY; // dh/dy

    public WaveSample( float height, float slopeX, float slopeY )
    {
        Height = height;
        SlopeX = slopeX;
        SlopeY = slopeY;
    }

    public Vec3 Normal => new Vec3( -SlopeX, -SlopeY, 1f ).Normalized();
}

public interface IWaveField
{
    WaveSample SampleXY( float worldX, float worldY, uint tick );
    WaveSample SampleXY( float worldX, float worldY, float timeSeconds );
}

public struct BodyPose
{
    public Vec3 Position;
    public Quat Rotation;
}

public struct BodyState
{
    public BodyPose Pose;
    public Vec3 Velocity;
    public Vec3 AngularVelocity;
    public float Mass;
    public Vec3 LocalCom;
    public Vec3 LocalCob;
    public Vec3 InertiaDiagonal; // principal axis approximation in local space
}

public struct SupportState
{
    public ShipKey Ship;
    public ushort CellIndex;
    public uint TopologyRev;
    public Vec3 LocalFoot;
    public Vec3 RelativeVelocity;
    public byte UnboundCooldownTicks;
    public byte GraceTicks;
}

[Flags]
public enum InputButtons : ushort
{
    None = 0,
    Jump = 1 << 0,
    PrimaryFire = 1 << 1,   // Water cannon charge/release
    SecondaryPump = 1 << 2, // Pump/recharge water tank
    Interact = 1 << 3,      // Pick up / load cannon shell / operate cannon
    UseCannon = 1 << 4,     // Fire fixed cannon
}

public struct InputCmd
{
    public uint Seq;
    public uint Tick;
    public float MoveX; // -1..1
    public float MoveY; // -1..1
    public float AimYaw;
    public float AimPitch;
    public InputButtons Buttons;
}

public readonly struct ImpulseAt
{
    public readonly ShipKey Ship;
    public readonly Vec3 WorldPoint;
    public readonly Vec3 Impulse;

    public ImpulseAt( ShipKey ship, Vec3 worldPoint, Vec3 impulse )
    {
        Ship = ship;
        WorldPoint = worldPoint;
        Impulse = impulse;
    }
}

/// <summary>
/// Double-precision water ledger (in cell-volume units, 1 unit = 0.125 m^3 = 125 kg)
/// for verifying mass conservation across sea, tank, bursts, overtopping, and detached blocks.
/// </summary>
public struct WaterLedger
{
    public double SeaInflow;
    public double SeaOutflow;
    public double PumpToTank;
    public double TankToWorld;
    public double SpillBurst;
    public double OvertopAdded;
    public double LostWithDetached;

    public double ExpectedDelta =>
        SeaInflow - SeaOutflow - PumpToTank + SpillBurst + OvertopAdded - LostWithDetached;

    public void Reset()
    {
        this = default;
    }
}

public enum CellType : byte
{
    Empty = 0,
    Hull = 1,
    Bulkhead = 2,
    Foam = 3,
    Scupper = 4,
    Cannon = 5,
    AmmoRack = 6,
    Core = 7,
    WaterTank = 8,
}

[Flags]
public enum CellFaceFlags : byte
{
    None = 0,
    PosX = 1 << 0,
    NegX = 1 << 1,
    PosY = 1 << 2,
    NegY = 1 << 3,
    PosZ = 1 << 4,
    NegZ = 1 << 5,
    All = 0x3F,
}

public readonly struct MatchConfig
{
    public readonly ushort Protocol;
    public readonly ushort GridVersion;
    public readonly uint Seed;
    public readonly int TickHz;
    public readonly SeaState SeaState;

    public MatchConfig( uint seed, SeaState seaState = SeaState.Swell, int tickHz = SimConstants.TickHz )
    {
        Protocol = SimConstants.ProtocolVersion;
        GridVersion = SimConstants.GridVersion;
        Seed = seed;
        SeaState = seaState;
        TickHz = tickHz;
    }
}

public enum SeaState : byte
{
    Calm = 0,
    Swell = 1,
    Storm = 2,
}
