// BoatyFight Sandbox Addon — Fixed Ship Cannon (weld onto any boat/contraption with Toolgun!)
// Load by carrying/physgunning a BfCannonShell into the breech; press E to fire,
// or R near cannon to raise/lower blind-fire elevation.

[Title( "Fixed Cannon" )]
[Icon( "gps_fixed" )]
public sealed class BfFixedCannon : Component, Component.IPressable
{
	[Sync( SyncFlags.FromHost )] public bool HasShell { get; set; }
	[Sync( SyncFlags.FromHost )] public float ElevationDeg { get; set; } = 28f;
	[Property] public float MuzzleSpeedMeters { get; set; } = 24f;
	[Property] public float RecoilImpulseSi { get; set; } = 1500f;
	[Property] public string ShellPrefabPath { get; set; } = "boatyfight/entities/bf_cannon_shell.prefab";

	GameObject _barrelGo;
	float _cooldown;

	protected override void OnAwake()
	{
		_barrelGo = GameObject.Children.FirstOrDefault( c => c.Name == "Barrel" );
		UpdateBarrelVisual();
	}

	void UpdateBarrelVisual()
	{
		if ( _barrelGo.IsValid() )
			_barrelGo.LocalRotation = Rotation.From( -ElevationDeg, 0f, 0f );
	}

	public bool CanPress( Component.IPressable.Event e ) => true;

	public bool Press( Component.IPressable.Event e )
	{
		if ( !Networking.IsHost ) return false;

		if ( HasShell && _cooldown <= 0f )
		{
			Fire();
			return true;
		}

		// Quick blind-fire elevation cycle if empty (20 -> 35 -> 50 -> 15)
		ElevationDeg = ElevationDeg switch
		{
			< 25f => 35f,
			< 45f => 50f,
			_ => 18f
		};
		UpdateBarrelVisual();
		Log.Info( $"[BfFixedCannon] Elevation set to {ElevationDeg:F0} deg" );
		return true;
	}

	protected override void OnFixedUpdate()
	{
		UpdateBarrelVisual();
		if ( !Networking.IsHost ) return;
		if ( _cooldown > 0f ) _cooldown -= Time.Delta;

		// Auto-load any un-armed oversized BfCannonShell pushed close to the breech!
		if ( !HasShell )
		{
			foreach ( var shell in Scene.GetAllComponents<BfCannonShell>() )
			{
				if ( !shell.IsValid() || shell.Armed ) continue;
				if ( shell.WorldPosition.Distance( WorldPosition ) < 56f )
				{
					HasShell = true;
					shell.GameObject.Destroy();
					Sound.Play( "weapons/rpg/sounds/rpg_reload_missile_insert_01.sound", WorldPosition );
					Log.Info( "[BfFixedCannon] Shell loaded! Press E to FIRE." );
					break;
				}
			}
		}
	}

	[Rpc.Host]
	public void Fire()
	{
		if ( !HasShell || _cooldown > 0f ) return;
		HasShell = false;
		_cooldown = 1.6f;

		var dir = (WorldTransform.Rotation * Rotation.From( -ElevationDeg, 0f, 0f )).Forward.Normal;
		var muzzle = WorldPosition + dir * 56f + Vector3.Up * 12f;

		var shellGo = GameObject.Clone( ShellPrefabPath, new Transform( muzzle, Rotation.LookAt( dir ) ) );
		if ( shellGo.IsValid() )
		{
			shellGo.NetworkSpawn();
			var proj = shellGo.Components.Get<BfCannonShell>();
			proj?.ArmAndLaunch( dir * (MuzzleSpeedMeters * BfUnits.InchesPerMeter) );
		}

		// Heavy recoil pushes the parent boat (or our own Rigidbody if standalone)
		var boat = GameObject.GetComponentInParent<BfBoat>() ?? FindBoatUnder();
		if ( boat.IsValid() )
			boat.ApplyImpulseSiAt( WorldPosition, -dir * RecoilImpulseSi );
		else if ( Components.Get<Rigidbody>() is Rigidbody rb )
			rb.PhysicsBody?.ApplyImpulseAt( WorldPosition, -dir * (RecoilImpulseSi * BfUnits.InchesPerMeter) );

		Sound.Play( "weapons/rpg/sounds/rpg_shoot.sound", WorldPosition );
		Log.Info( $"[BfFixedCannon] BOOM! Fired at {ElevationDeg:F0} deg." );
	}

	BfBoat FindBoatUnder()
	{
		foreach ( var b in Scene.GetAllComponents<BfBoat>() )
			if ( b.IsValid() && b.WorldPosition.Distance( WorldPosition ) < 260f )
				return b;
		return null;
	}
}
