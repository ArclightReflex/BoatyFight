using System;
using System.Collections.Generic;
using BoatyFight.Sim;

namespace BoatyFight;

/// <summary>
/// Host-authoritative M1 combat boat wrapping BoatyFight.Sim ShipGrid + BodyState.
/// Renders procedural culled voxel hull, dynamic flood water layer, fixed cannon barrel,
/// and oversized carryable cannon shells stored on deck.
/// </summary>
public sealed class BoatEntity : Component
{
    public static readonly List<BoatEntity> AllBoats = new();

    [Sync( SyncFlags.FromHost )] public uint ShipKeyRaw { get; set; }
    [Sync( SyncFlags.FromHost )] public uint TopologyRev { get; set; }
    [Sync( SyncFlags.FromHost )] public float TotalWaterCells { get; set; }
    [Sync( SyncFlags.FromHost )] public bool IsSunk { get; set; }
    [Property] public bool IsEnemy { get; set; }
    [Property] public bool UseCombatSkiff { get; set; } = true;
    [Property] public int InitialShellCount { get; set; } = 6;

    public ShipGrid Grid { get; private set; } = new();
    public BodyState SimBody;
    public bool WasSubmerged { get; private set; }
    public FixedCannonState Cannon;
    public int StoredShells { get; set; }

    private ModelRenderer _hullRenderer;
    private GameObject _waterVisualGo;
    private ModelRenderer _waterRenderer;
    private GameObject _cannonBarrelGo;
    private uint _lastRenderedTopoRev = uint.MaxValue;
    private int _waterVisualTick;
    private uint _localTick;
    private Vec3 _pendingLinearImpulseSi;
    private Vec3 _pendingAngularImpulseSi;
    private GerstnerWaveField _fallbackWaves = GerstnerWaveField.CreatePreset( SeaState.Swell, 2026u );

    public ShipKey Key => new( ShipKeyRaw );

    protected override void OnAwake()
    {
        if ( !AllBoats.Contains( this ) ) AllBoats.Add( this );

        if ( GameObject.Network.Active )
        {
            GameObject.Network.SetOwnerTransfer( OwnerTransfer.Fixed );
            GameObject.Network.Flags |= NetworkFlags.NoTransformSync;
        }

        if ( ShipKeyRaw == 0 )
        {
            int slot = Math.Clamp( AllBoats.Count - 1, 0, SimConstants.MaxShips - 1 );
            ShipKeyRaw = ShipKey.Create( slot, 1 ).Value;
        }

        Grid.Key = Key;
        if ( UseCombatSkiff ) Grid.BuildCombatSkiff();
        else Grid.BuildBoxBoat( openTop: true, addCenterBulkhead: true );

        Grid.ComputeMassAndCom( out float m, out Vec3 com );
        SimBody = new BodyState
        {
            Pose = new BodyPose
            {
                Position = SimUnits.ToSimPos( WorldPosition ),
                Rotation = SimUnits.ToSimRot( WorldRotation ),
            },
            Mass = m,
            LocalCom = com,
            LocalCob = com,
            InertiaDiagonal = Grid.DryInertiaDiag,
        };

        Cannon = new FixedCannonState { ElevationDeg = 28f, YawDeg = 0f, HasLoadedShell = false };
        StoredShells = InitialShellCount;

        EnsureVisualObjects();
        RefreshHullMesh();
    }

    protected override void OnStart()
    {
        // Re-apply initial colors/topology in case caller set IsEnemy/ShipKeyRaw/UseCombatSkiff right after Create<BoatEntity>().
        Grid.Key = Key;
        RefreshHullMesh();
    }

    protected override void OnDestroy()
    {
        AllBoats.Remove( this );
    }

    private void EnsureVisualObjects()
    {
        _hullRenderer = Components.GetOrCreate<ModelRenderer>();

        _waterVisualGo = new GameObject( true, "FloodWater" );
        _waterVisualGo.SetParent( GameObject, false );
        _waterRenderer = _waterVisualGo.Components.Create<ModelRenderer>();
        _waterRenderer.Tint = new Color( 0.16f, 0.58f, 0.90f, 0.78f );

        // Mount visual barrel above the fixed cannon cell (15, 5, 2).
        _cannonBarrelGo = new GameObject( true, "CannonBarrel" );
        _cannonBarrelGo.SetParent( GameObject, false );
        var barrelMr = _cannonBarrelGo.Components.Create<ModelRenderer>();
        barrelMr.Model = Model.Load( "models/dev/box.vmdl" );
        barrelMr.Tint = new Color( 0.18f, 0.20f, 0.24f );
        _cannonBarrelGo.LocalScale = new Vector3( 0.95f, 0.22f, 0.22f );
        UpdateCannonVisual();
    }

    public Vec3 GetCannonMuzzleWorldMeters()
    {
        Vec3 cannonLocal = ShipGrid.CellCenterLocal( 15, 5, 2 ) + new Vec3( 0f, 0f, 0.45f );
        Vec3 dirLocal = GetCannonFireDirLocal();
        return GridQueries.LocalToWorld( in SimBody.Pose, cannonLocal + dirLocal * 1.15f );
    }

    public Vec3 GetCannonFireDirLocal()
    {
        float yaw = Cannon.YawDeg * MathF.PI / 180f;
        float elev = Cannon.ElevationDeg * MathF.PI / 180f;
        float ce = MathF.Cos( elev );
        return new Vec3( MathF.Cos( yaw ) * ce, MathF.Sin( yaw ) * ce, MathF.Sin( elev ) ).Normalized();
    }

    public Vec3 GetCannonFireDirWorld() =>
        SimBody.Pose.Rotation.Rotate( GetCannonFireDirLocal() ).Normalized();

    public Vec3 GetAmmoRackWorldMeters() =>
        GridQueries.LocalToWorld( in SimBody.Pose, ShipGrid.CellCenterLocal( 8, 6, 2 ) + new Vec3( 0f, 0f, 0.35f ) );

    private void UpdateCannonVisual()
    {
        if ( _cannonBarrelGo == null || !_cannonBarrelGo.IsValid() ) return;
        Vec3 baseM = ShipGrid.CellCenterLocal( 15, 5, 2 ) + new Vec3( 0.35f, 0f, 0.50f );
        _cannonBarrelGo.LocalPosition = SimUnits.ToEnginePos( in baseM );
        _cannonBarrelGo.LocalRotation = Rotation.From( -Cannon.ElevationDeg, Cannon.YawDeg, 0f );
    }

    public void QueueImpulseAtWorld( in Vec3 worldPointMeters, in Vec3 impulseSi )
    {
        Vec3 worldCom = GridQueries.LocalToWorld( in SimBody.Pose, in SimBody.LocalCom );
        _pendingLinearImpulseSi += impulseSi;
        _pendingAngularImpulseSi += Vec3.Cross( worldPointMeters - worldCom, impulseSi );
    }

    public bool TryTakeShellFromRack()
    {
        if ( StoredShells <= 0 ) return false;
        StoredShells--;
        return true;
    }

    public bool ApplyBlastDamageWorld( in Vec3 worldPosMeters, float radiusMeters, ushort maxDamage, out int breached )
    {
        Vec3 local = GridQueries.WorldToLocal( in SimBody.Pose, in worldPosMeters );
        bool sunk = GridQueries.ApplyExplosionDamage( Grid, in local, radiusMeters, maxDamage, out breached, out _ );
        TopologyRev = Grid.TopologyRev;
        if ( sunk ) IsSunk = true;
        if ( breached > 0 ) RefreshHullMesh();
        return sunk;
    }

    public void RefreshHullMesh()
    {
        if ( _hullRenderer == null ) return;
        _hullRenderer.Model = VoxelMeshBuilder.BuildHullModel( Grid, IsEnemy );
        _lastRenderedTopoRev = Grid.TopologyRev;
    }

    protected override void OnFixedUpdate()
    {
        if ( !Networking.IsHost ) return;

        var ocean = OceanSurface.Current;
        var waves = ocean?.WaveField ?? _fallbackWaves;
        uint tick = ocean?.SimTick ?? _localTick;
        float dt = SimConstants.FixedDt;

        Cannon.Tick( dt );
        UpdateCannonVisual();

        // Flush queued recoil/water-gun impulses before integrating forces.
        if ( _pendingLinearImpulseSi.LengthSq > 1e-8f || _pendingAngularImpulseSi.LengthSq > 1e-8f )
        {
            float m = MathF.Max( SimBody.Mass, 1f );
            SimBody.Velocity += _pendingLinearImpulseSi / m;
            Vec3 angImpLocal = SimBody.Pose.Rotation.RotateInverse( _pendingAngularImpulseSi );
            Vec3 dOmegaLocal = new(
                angImpLocal.X / MathF.Max( SimBody.InertiaDiagonal.X, 1f ),
                angImpLocal.Y / MathF.Max( SimBody.InertiaDiagonal.Y, 1f ),
                angImpLocal.Z / MathF.Max( SimBody.InertiaDiagonal.Z, 1f ) );
            SimBody.AngularVelocity += SimBody.Pose.Rotation.Rotate( dOmegaLocal );
            _pendingLinearImpulseSi = Vec3.Zero;
            _pendingAngularImpulseSi = Vec3.Zero;
        }

        // Gentle inward current outside R=42m so low-drag ice-curling boats drift back into the fight.
        float horizDist = MathF.Sqrt( SimBody.Pose.Position.X * SimBody.Pose.Position.X + SimBody.Pose.Position.Y * SimBody.Pose.Position.Y );
        if ( horizDist > 42f )
        {
            float pull = (horizDist - 42f) * 0.08f;
            SimBody.Velocity += new Vec3(
                -SimBody.Pose.Position.X / horizDist * pull * dt,
                -SimBody.Pose.Position.Y / horizDist * pull * dt,
                0f );
        }

        if ( (tick % SimConstants.CaRotationSlots) == (int)(Key.Slot % SimConstants.CaRotationSlots) )
        {
            CaFloodSolver.Step( Grid, in SimBody.Pose, waves, tick, SimConstants.CaKDefault );
        }

        var forces = BuoyancySolver.Compute( Grid, ref SimBody, waves, tick, dt, WasSubmerged );
        WasSubmerged = forces.WasSubmerged;
        BuoyancySolver.IntegrateHeadless( ref SimBody, in forces, dt );

        WorldPosition = SimUnits.ToEnginePos( in SimBody.Pose.Position );
        WorldRotation = SimUnits.ToEngineRot( in SimBody.Pose.Rotation );

        float seaH = waves.SampleXY( SimBody.Pose.Position.X, SimBody.Pose.Position.Y, tick ).Height;
        if ( !IsSunk && GridQueries.IsShipSunk( Grid, in SimBody, seaH ) )
        {
            IsSunk = true;
            Log.Info( $"[BoatEntity] Ship {Key} (enemy={IsEnemy}) SUNK!" );
        }

        if ( Grid.TopologyRev != _lastRenderedTopoRev )
            RefreshHullMesh();

        _waterVisualTick++;
        if ( _waterVisualTick >= 4 && _waterRenderer != null )
        {
            _waterVisualTick = 0;
            _waterRenderer.Model = VoxelMeshBuilder.BuildFloodWaterModel( Grid );
        }

        TopologyRev = Grid.TopologyRev;
        TotalWaterCells = (float)Grid.SumWaterVolume();
        _localTick++;
    }
}
