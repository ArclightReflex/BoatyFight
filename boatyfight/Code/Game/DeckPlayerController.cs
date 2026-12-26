using System;
using BoatyFight.Sim;

namespace BoatyFight;

/// <summary>
/// Kinematic deck-anchored player controller for M1 1v1 testing.
/// Features:
/// - Ship-local anchor support (no dynamic friction sliding or ownership stealing)
/// - Handheld water gun (hold LMB to charge launch power; overcharge harmless burst spills water)
/// - Slow recharge with RMB (faster when standing over flooded bilge)
/// - Carryable oversized cannon shell (E to pick up from AmmoRack / load into FixedCannon, F to fire)
/// - Manual cannon elevation/yaw tuning (Q/Z or Arrow keys) for blind-fire aiming
/// </summary>
public sealed class DeckPlayerController : Component
{
    public static DeckPlayerController Local { get; private set; }

    public SupportState Support;
    public HandheldWaterGun WaterGun = HandheldWaterGun.CreateFull();
    public bool CarryingShell { get; private set; }
    public string StatusHint { get; private set; } = "";
    public float LastBurstFlash { get; private set; }

    public Vec3 SimPosMeters;
    public Vec3 SimVelMeters;
    private float _yawDeg;
    private float _pitchDeg = 0f;
    private GameObject _cameraGo;
    private GameObject _carriedShellVisual;

    protected override void OnAwake()
    {
        Local = this;
        SimPosMeters = SimUnits.ToSimPos( WorldPosition );
        _cameraGo = GameObject.Children.FirstOrDefault( c => c.Components.Get<CameraComponent>() != null );
        if ( _cameraGo == null )
        {
            _cameraGo = new GameObject( true, "PlayerCamera" );
            _cameraGo.SetParent( GameObject, false );
            var cam = _cameraGo.Components.Create<CameraComponent>();
            cam.FieldOfView = 75f;
            cam.ZNear = 4f;
            cam.ZFar = 16000f;
            cam.IsMainCamera = true;
            cam.Priority = 10;
            _cameraGo.LocalPosition = new Vector3( 0, 0, 74f );
        }

        _carriedShellVisual = new GameObject( true, "CarriedShell" );
        _carriedShellVisual.SetParent( _cameraGo, false );
        var mr = _carriedShellVisual.Components.Create<ModelRenderer>();
        mr.Model = Model.Load( "models/dev/sphere.vmdl" );
        mr.Tint = new Color( 0.14f, 0.14f, 0.16f );
        _carriedShellVisual.LocalPosition = new Vector3( 30f, 12f, -14f );
        _carriedShellVisual.LocalScale = Vector3.One * 0.28f;
        _carriedShellVisual.Enabled = false;
    }

    protected override void OnDestroy()
    {
        if ( Local == this ) Local = null;
    }

    protected override void OnUpdate()
    {
        var look = Input.AnalogLook;
        _yawDeg += look.yaw;
        _pitchDeg = Math.Clamp( _pitchDeg + look.pitch, -80f, 80f );
        if ( LastBurstFlash > 0f ) LastBurstFlash = MathF.Max( 0f, LastBurstFlash - Time.Delta );

        if ( _cameraGo != null )
        {
            _cameraGo.LocalRotation = Rotation.From( _pitchDeg, 0f, 0f );
            WorldRotation = Rotation.From( 0f, _yawDeg, 0f );
        }
        if ( _carriedShellVisual != null )
            _carriedShellVisual.Enabled = CarryingShell;
    }

    protected override void OnFixedUpdate()
    {
        float dt = SimConstants.FixedDt;
        if ( Support.UnboundCooldownTicks > 0 ) Support.UnboundCooldownTicks--;

        BoatEntity supportBoat = FindBoat( Support.Ship );

        // 1. Move in ship-local frame if supported, else world space.
        Vector3 moveInput = Input.AnalogMove;
        float speed = CarryingShell ? 2.4f : 3.6f; // heavy shell slows movement slightly
        Rotation lookYaw = Rotation.From( 0f, _yawDeg, 0f );
        Vector3 wishWorld = (lookYaw * new Vector3( moveInput.x, moveInput.y, 0f )).Normal;
        Vec3 wishMeters = new( wishWorld.x * speed, wishWorld.y * speed, 0f );

        if ( supportBoat != null && Support.UnboundCooldownTicks == 0 )
        {
            Vec3 worldFoot = GridQueries.LocalToWorld( in supportBoat.SimBody.Pose, in Support.LocalFoot );
            // Advance relative foot along deck.
            Vec3 nextFoot = worldFoot + wishMeters * dt;
            if ( GridQueries.TryFindDeckSupport( supportBoat.Grid, in supportBoat.SimBody.Pose, in nextFoot, out ushort cellIdx, out Vec3 newLocal, out _ ) )
            {
                Support.CellIndex = cellIdx;
                Support.LocalFoot = newLocal;
                Support.TopologyRev = supportBoat.Grid.TopologyRev;
                SimPosMeters = GridQueries.LocalToWorld( in supportBoat.SimBody.Pose, in newLocal );
                SimVelMeters = GridQueries.GetPointVelocity( in supportBoat.SimBody, in SimPosMeters );
            }
            else
            {
                // Stepped off edge or deck cell breached -> unbind & inherit deck point velocity once.
                SimVelMeters = GridQueries.GetPointVelocity( in supportBoat.SimBody, in worldFoot ) + wishMeters * 0.4f;
                Support.Ship = ShipKey.None;
                Support.UnboundCooldownTicks = 3;
            }

            if ( Input.Pressed( "Jump" ) )
            {
                SimVelMeters = GridQueries.GetPointVelocity( in supportBoat.SimBody, in SimPosMeters ) + new Vec3( 0f, 0f, 4.6f );
                Support.Ship = ShipKey.None;
                Support.UnboundCooldownTicks = 3;
            }
        }
        else
        {
            // Airborne / swimming
            SimVelMeters = new Vec3(
                SimVelMeters.X * 0.94f + wishMeters.X * 0.12f,
                SimVelMeters.Y * 0.94f + wishMeters.Y * 0.12f,
                SimVelMeters.Z - SimConstants.Gravity * dt );

            var ocean = OceanSurface.Current;
            float seaH = ocean != null ? ocean.WaveField.SampleXY( SimPosMeters.X, SimPosMeters.Y, ocean.SimTick ).Height : 0f;
            if ( SimPosMeters.Z < seaH - 0.35f )
            {
                SimPosMeters = new Vec3( SimPosMeters.X, SimPosMeters.Y, seaH - 0.35f );
                SimVelMeters = new Vec3( SimVelMeters.X, SimVelMeters.Y, MathF.Max( SimVelMeters.Z, 0f ) );
                if ( Input.Pressed( "Jump" ) )
                    SimVelMeters = new Vec3( SimVelMeters.X, SimVelMeters.Y, 4.2f );
            }

            SimPosMeters += SimVelMeters * dt;

            // Try to land on any boat deck if off jump cooldown.
            if ( Support.UnboundCooldownTicks == 0 )
            {
                foreach ( var boat in BoatEntity.AllBoats )
                {
                    if ( !boat.IsValid() || boat.IsSunk ) continue;
                    if ( GridQueries.TryFindDeckSupport( boat.Grid, in boat.SimBody.Pose, in SimPosMeters, out ushort cellIdx, out Vec3 localFoot, out _ ) )
                    {
                        Support.Ship = boat.Key;
                        Support.CellIndex = cellIdx;
                        Support.TopologyRev = boat.Grid.TopologyRev;
                        Support.LocalFoot = localFoot;
                        SimPosMeters = GridQueries.LocalToWorld( in boat.SimBody.Pose, in localFoot );
                        supportBoat = boat;
                        break;
                    }
                }
            }
        }

        WorldPosition = SimUnits.ToEnginePos( in SimPosMeters );

        // 2. Water gun recharge (RMB) or hold-to-charge fire (LMB).
        Vec3 aimOrigin = SimPosMeters + new Vec3( 0f, 0f, 1.45f );
        Rotation aimRot = Rotation.From( _pitchDeg, _yawDeg, 0f );
        Vec3 aimDir = new( aimRot.Forward.x, aimRot.Forward.y, aimRot.Forward.z );
        aimDir = aimDir.Normalized();

        if ( Input.Down( "Attack2" ) )
        {
            bool nearBilge = false;
            int bilgeCell = -1;
            if ( supportBoat != null )
            {
                bilgeCell = GridQueries.FindNearestHoldableCell( supportBoat.Grid, in Support.LocalFoot );
                if ( bilgeCell >= 0 && supportBoat.Grid.Water[bilgeCell] > 0.02 )
                    nearBilge = true;
            }
            WaterGun.Recharge( dt, nearBilge, supportBoat?.Grid, bilgeCell );
        }

        int burstCell = supportBoat != null ? GridQueries.FindNearestHoldableCell( supportBoat.Grid, in Support.LocalFoot ) : -1;
        var fireEv = WaterGun.UpdateCharge( Input.Down( "Attack1" ), dt, supportBoat?.Grid, burstCell );
        if ( fireEv.Bursted )
        {
            LastBurstFlash = 1.0f;
            StatusHint = "WATER GUN BURST! (0 dmg, water spilled!)";
            Log.Info( $"[WaterGun] Overcharge burst! Spilled {fireEv.SpillCells:F2} cells at standing cell." );
        }
        else if ( fireEv.Fired )
        {
            FireWaterGun( supportBoat, in aimOrigin, in aimDir, fireEv.ImpulseNs );
        }

        // 3. Oversized cannon shell pickup / load / blind-fire controls.
        UpdateCannonInteraction( supportBoat );
    }

    private void FireWaterGun( BoatEntity supportBoat, in Vec3 originM, in Vec3 dirM, float impulseNs )
    {
        ShipKey hitShip = ShipKey.None;
        Vec3 hitWorld = originM + dirM * 18f;
        BoatEntity targetBoat = null;
        int hitCell = -1;
        float bestDist = 18f;

        foreach ( var boat in BoatEntity.AllBoats )
        {
            if ( !boat.IsValid() ) continue;
            if ( GridQueries.RaycastSolid( boat.Grid, in boat.SimBody.Pose, in originM, in dirM, bestDist, out int cIdx, out Vec3 hp ) )
            {
                float d = (hp - originM).Length;
                if ( d < bestDist )
                {
                    bestDist = d;
                    hitWorld = hp;
                    hitShip = boat.Key;
                    targetBoat = boat;
                    hitCell = cIdx;
                }
            }
        }

        BuoyancySolver.ResolveWaterGunImpulse(
            supportBoat != null ? supportBoat.Key : ShipKey.None,
            hitShip,
            in SimPosMeters,
            in hitWorld,
            in dirM,
            impulseNs,
            out var supportImp,
            out var targetImp,
            out var playerRecoil );

        if ( supportBoat != null && !supportImp.Ship.IsNone )
            supportBoat.QueueImpulseAtWorld( in supportImp.WorldPoint, in supportImp.Impulse );

        if ( targetBoat != null && !targetImp.Ship.IsNone )
        {
            targetBoat.QueueImpulseAtWorld( in targetImp.WorldPoint, in targetImp.Impulse );
            // Splashing enemy deck adds a small amount of water into nearest holdable cell.
            Vec3 localHit = GridQueries.WorldToLocal( in targetBoat.SimBody.Pose, in hitWorld );
            int wCell = GridQueries.FindNearestHoldableCell( targetBoat.Grid, in localHit );
            if ( wCell >= 0 ) targetBoat.Grid.AddWaterToCell( wCell, 0.14f, isOvertop: true );
        }

        if ( supportBoat == null )
            SimVelMeters += playerRecoil / 75f; // player body ~75 kg in air/water
    }

    private void UpdateCannonInteraction( BoatEntity boat )
    {
        StatusHint = "";
        if ( boat == null || boat.IsSunk ) return;

        // Blind-fire manual cannon aim (Q/Menu raises? Let's use Drop/Reload or simple keys)
        if ( Input.Down( "Run" ) && Input.Down( "Slot1" ) ) boat.Cannon.AdjustAim( boat.Cannon.YawDeg, boat.Cannon.ElevationDeg + 0.8f );
        if ( Input.Down( "Run" ) && Input.Down( "Slot2" ) ) boat.Cannon.AdjustAim( boat.Cannon.YawDeg, boat.Cannon.ElevationDeg - 0.8f );
        if ( Input.Down( "Reload" ) ) boat.Cannon.AdjustAim( boat.Cannon.YawDeg, boat.Cannon.ElevationDeg + 0.6f );

        float distRack = (SimPosMeters - boat.GetAmmoRackWorldMeters()).Length;
        float distCannon = (SimPosMeters - boat.GetCannonMuzzleWorldMeters()).Length;

        if ( !CarryingShell && distRack < 2.2f )
        {
            StatusHint = $"[E] Pick up Shell ({boat.StoredShells} left)";
            if ( Input.Pressed( "Use" ) && boat.TryTakeShellFromRack() )
                CarryingShell = true;
        }
        else if ( CarryingShell && distCannon < 2.6f )
        {
            StatusHint = "[E] Load Shell into Cannon";
            if ( Input.Pressed( "Use" ) && boat.Cannon.TryLoadShell() )
                CarryingShell = false;
        }
        else if ( boat.Cannon.HasLoadedShell && distCannon < 3.0f )
        {
            StatusHint = $"[F] FIRE CANNON (Elev {boat.Cannon.ElevationDeg:F0} deg, blind-fire!)";
            if ( Input.Pressed( "Flashlight" ) && boat.Cannon.TryFire( out float recoilNs ) )
            {
                Vec3 muzzle = boat.GetCannonMuzzleWorldMeters();
                Vec3 dir = boat.GetCannonFireDirWorld();
                boat.QueueImpulseAtWorld( in muzzle, -dir * recoilNs );

                var shellGo = new GameObject( true, "CannonShell" );
                var proj = shellGo.Components.Create<CannonShellProjectile>();
                proj.Launch( boat.Key, in muzzle, in dir );
            }
        }
    }

    private static BoatEntity FindBoat( ShipKey key )
    {
        if ( key.IsNone ) return null;
        foreach ( var b in BoatEntity.AllBoats )
            if ( b.IsValid() && b.Key == key ) return b;
        return null;
    }
}
