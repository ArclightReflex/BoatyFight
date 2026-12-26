using BoatyFight.Sim;

namespace BoatyFight;

/// <summary>
/// Minimal M0 Host-authoritative ship bridge wrapping a BoatyFight.Sim ShipGrid + BodyState.
/// Enforces OwnerTransfer.Fixed, NetworkFlags.NoTransformSync (self-managed snapshot pose),
/// and SyncFlags.FromHost for authority-owned properties.
/// </summary>
public sealed class BoatEntity : Component
{
    [Sync( SyncFlags.FromHost )] public uint ShipKeyRaw { get; set; }
    [Sync( SyncFlags.FromHost )] public uint TopologyRev { get; set; }
    [Sync( SyncFlags.FromHost )] public float TotalWaterCells { get; set; }

    public ShipGrid Grid { get; private set; } = new();
    public BodyState SimBody;
    public bool WasSubmerged { get; private set; }

    private GerstnerWaveField _waves = GerstnerWaveField.CreatePreset( SeaState.Swell, 2026u );
    private uint _tick;

    protected override void OnAwake()
    {
        if ( GameObject.Network.Active )
        {
            GameObject.Network.SetOwnerTransfer( OwnerTransfer.Fixed );
            GameObject.Network.Flags |= NetworkFlags.NoTransformSync;
        }

        Grid.BuildBoxBoat( openTop: true, addCenterBulkhead: true );
        Grid.ComputeMassAndCom( out float m, out Vec3 com );
        var simPos = SimUnits.ToSimPos( WorldPosition );
        SimBody = new BodyState
        {
            Pose = new BodyPose { Position = simPos, Rotation = SimUnits.ToSimRot( WorldRotation ) },
            Mass = m,
            LocalCom = com,
            LocalCob = com,
            InertiaDiagonal = Grid.DryInertiaDiag,
        };
    }

    protected override void OnFixedUpdate()
    {
        if ( !Networking.IsHost ) return;

        float dt = SimConstants.FixedDt;
        // NOTE: In play mode before Networking spawns a host-client session, Networking.IsHost is true.
        // We step SimBody using SimConstants.FixedDt and sync WorldPosition/WorldRotation.
        // Also ensure fixed boat dt matches ProjectSettings/TickRate=30 Hz.
        if ( (_tick % SimConstants.CaRotationSlots) == (int)(new ShipKey( ShipKeyRaw ).Slot % SimConstants.CaRotationSlots) )
        {
            CaFloodSolver.Step( Grid, in SimBody.Pose, _waves, _tick, SimConstants.CaKDefault );
        }

        var forces = BuoyancySolver.Compute( Grid, ref SimBody, _waves, _tick, dt, WasSubmerged );
        WasSubmerged = forces.WasSubmerged;
        BuoyancySolver.IntegrateHeadless( ref SimBody, in forces, dt );

        WorldPosition = SimUnits.ToEnginePos( in SimBody.Pose.Position );
        WorldRotation = SimUnits.ToEngineRot( in SimBody.Pose.Rotation );

        TopologyRev = Grid.TopologyRev;
        TotalWaterCells = (float)Grid.SumWaterVolume();
        _tick++;
    }
}
