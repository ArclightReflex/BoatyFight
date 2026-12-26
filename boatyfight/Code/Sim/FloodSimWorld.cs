using System;

namespace BoatyFight.Sim;

/// <summary>
/// Headless 16-ship simulation world running at 30 Hz with 6/5/5 CA rotation (10 Hz per ship).
/// Used for unit tests, 16-ship Zero-GC benchmarks, and mirrored inside the s&amp;box host.
/// </summary>
public sealed class FloodSimWorld : ISimulationClock
{
    public const int MaxShips = SimConstants.MaxShips;

    public uint Tick { get; private set; }
    public float TimeSeconds => Tick * SimConstants.FixedDt;
    public float FixedDt => SimConstants.FixedDt;

    public readonly MatchConfig Config;
    public readonly GerstnerWaveField WaveField;
    public readonly ShipGrid[] Grids = new ShipGrid[MaxShips];
    public readonly BodyState[] Bodies = new BodyState[MaxShips];
    public readonly bool[] Active = new bool[MaxShips];
    public readonly bool[] Submerged = new bool[MaxShips];

    // Pre-allocated water frame scratch buffer (880 bytes).
    private readonly byte[] _waterFrameBuf = new byte[WaterFrameCodec.TotalBytes];

    // Telemetry.
    public int LastTickCaShipsUpdated { get; private set; }
    public int LastTickWaterFramesSent { get; private set; }

    public FloodSimWorld( MatchConfig config )
    {
        Config = config;
        WaveField = GerstnerWaveField.CreatePreset( config.SeaState, config.Seed );

        for ( int i = 0; i < MaxShips; i++ )
        {
            Grids[i] = new ShipGrid { Key = ShipKey.Create( i, 1 ) };
        }
    }

    public ShipKey SpawnBoxBoat( int slot, uint generation, in Vec3 position, bool openTop, bool addBulkhead )
    {
        var key = ShipKey.Create( slot, generation );
        var grid = Grids[slot];
        grid.Key = key;
        grid.BuildBoxBoat( openTop, addBulkhead );
        grid.ComputeMassAndCom( out float m, out Vec3 com );

        Bodies[slot] = new BodyState
        {
            Pose = new BodyPose { Position = position, Rotation = Quat.Identity },
            Velocity = Vec3.Zero,
            AngularVelocity = Vec3.Zero,
            Mass = m,
            LocalCom = com,
            LocalCob = com,
            InertiaDiagonal = grid.DryInertiaDiag,
        };
        Active[slot] = true;
        Submerged[slot] = false;
        return key;
    }

    public void Step()
    {
        float dt = SimConstants.FixedDt;
        int rotBucket = (int)(Tick % SimConstants.CaRotationSlots);
        int caCount = 0;
        int frameCount = 0;

        // 1. CA 10 Hz rotation: 6 / 5 / 5 ships per tick at 30 Hz.
        for ( int i = 0; i < MaxShips; i++ )
        {
            if ( !Active[i] ) continue;
            if ( (i % SimConstants.CaRotationSlots) == rotBucket )
            {
                CaFloodSolver.Step( Grids[i], in Bodies[i].Pose, WaveField, Tick, SimConstants.CaKDefault );
                caCount++;
            }
        }

        // 2. Buoyancy & rigid body integration at 30 Hz (max 24 clusters per ship).
        for ( int i = 0; i < MaxShips; i++ )
        {
            if ( !Active[i] ) continue;
            var forces = BuoyancySolver.Compute( Grids[i], ref Bodies[i], WaveField, Tick, dt, Submerged[i] );
            Submerged[i] = forces.WasSubmerged;
            BuoyancySolver.IntegrateHeadless( ref Bodies[i], in forces, dt );
        }

        // 3. Staggered 2 Hz absolute water frames (16 ships spread across 15 ticks).
        int staggerSlot = (int)(Tick % 15);
        for ( int i = staggerSlot; i < MaxShips; i += 15 )
        {
            if ( !Active[i] ) continue;
            WaterFrameCodec.Encode( Grids[i], Tick, _waterFrameBuf );
            frameCount++;
        }

        LastTickCaShipsUpdated = caCount;
        LastTickWaterFramesSent = frameCount;
        Tick++;
    }
}
