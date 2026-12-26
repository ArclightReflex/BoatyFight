using System;
using BoatyFight.Sim;

namespace BoatyFight;

/// <summary>
/// Bootstraps the playable M1 1v1 greybox match in one scene:
/// - OceanSurface (Gerstner 3-band deterministic sea)
/// - Player combat skiff + enemy combat skiff (22 m apart for blind-fire cannon range)
/// - Kinematic deck-anchored player controller standing on friendly walkway
/// </summary>
public sealed class FloodGameBootstrap : Component
{
    [Property] public bool AutoSpawnMatch { get; set; } = true;
    private bool _spawned;

    protected override void OnStart()
    {
        if ( !AutoSpawnMatch || _spawned ) return;
        _spawned = true;
        SpawnM1Match();
    }

    public void SpawnM1Match()
    {
        if ( OceanSurface.Current == null )
        {
            var oceanGo = new GameObject( true, "OceanSurface" );
            oceanGo.Components.Create<OceanSurface>();
        }

        // Player skiff at (-11m, 0, -0.35m) facing +X toward enemy.
        var playerBoatGo = new GameObject( true, "PlayerBoat" );
        playerBoatGo.WorldPosition = SimUnits.ToEnginePos( new Vec3( -11f, 0f, -0.35f ) );
        var pBoat = playerBoatGo.Components.Create<BoatEntity>();
        pBoat.ShipKeyRaw = ShipKey.Create( 0, 1 ).Value;
        pBoat.IsEnemy = false;
        pBoat.UseCombatSkiff = true;

        // Enemy skiff at (+11m, 0, -0.35m) facing -X.
        var enemyBoatGo = new GameObject( true, "EnemyBoat" );
        enemyBoatGo.WorldPosition = SimUnits.ToEnginePos( new Vec3( 11f, 0f, -0.35f ) );
        enemyBoatGo.WorldRotation = Rotation.From( 0f, 180f, 0f );
        var eBoat = enemyBoatGo.Components.Create<BoatEntity>();
        eBoat.ShipKeyRaw = ShipKey.Create( 1, 1 ).Value;
        eBoat.IsEnemy = true;
        eBoat.UseCombatSkiff = true;
        eBoat.RefreshHullMesh();

        // Player standing aft-center behind the cannon so the bow and enemy skiff frame cleanly ahead.
        var playerGo = new GameObject( true, "DeckPlayer" );
        Vec3 spawnLocal = ShipGrid.CellCenterLocal( 10, 5, 1 );
        spawnLocal = new Vec3( spawnLocal.X, spawnLocal.Y, 1.02f );
        Vec3 spawnWorld = GridQueries.LocalToWorld( in pBoat.SimBody.Pose, in spawnLocal );
        playerGo.WorldPosition = SimUnits.ToEnginePos( in spawnWorld );

        var ctrl = playerGo.Components.Create<DeckPlayerController>();
        ctrl.Support = new SupportState
        {
            Ship = pBoat.Key,
            CellIndex = (ushort)SimConstants.CellIndex( 10, 5, 1 ),
            TopologyRev = pBoat.Grid.TopologyRev,
            LocalFoot = spawnLocal,
        };
    }
}
