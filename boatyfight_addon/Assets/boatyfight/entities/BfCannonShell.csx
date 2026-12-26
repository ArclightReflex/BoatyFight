// BoatyFight Sandbox Addon — Oversized Carryable Cannon Shell (use native Sandbox E carry / Physgun!)
// Players physically carry this big iron ball and touch/drop it into a BfFixedCannon breech to load!

[Title( "Cannon Shell" )]
[Icon( "radio_button_checked" )]
public sealed class BfCannonShell : Component
{
	[RequireComponent] public Rigidbody Body { get; set; }
	[Property] public float BlastRadiusMeters { get; set; } = 2.0f;
	[Property] public int BlastDamage { get; set; } = 260;
	[Property] public bool Armed { get; set; }

	bool _exploded;
	float _armedTime;

	protected override void OnAwake()
	{
		Body.MassOverride = 35f; // heavy enough to matter, light enough for Sandbox E-carry (limit 80 kg)!
	}

	public void ArmAndLaunch( Vector3 velocityIn )
	{
		Armed = true;
		_armedTime = 0f;
		_exploded = false;
		Body.Gravity = true;
		Body.GravityScale = 1.85f; // high-gravity blind-fire arc!
		Body.Velocity = velocityIn;
	}

	protected override void OnFixedUpdate()
	{
		if ( !Networking.IsHost || !Armed || _exploded ) return;
		_armedTime += Time.Delta;

		// Check sea splash -> big artificial overtopping wave into nearby boats!
		float seaZ = BfUnits.SampleOceanHeightIn( Scene, WorldPosition.x, WorldPosition.y, Time.Now );
		if ( WorldPosition.z <= seaZ && _armedTime > 0.12f )
		{
			Explode( isSplash: true );
			return;
		}

		// Direct hit check against boats once clear of firing cannon
		if ( _armedTime > 0.15f )
		{
			var tr = Scene.Trace.Sphere( 12f, WorldPosition, WorldPosition + Body.Velocity * Time.Delta )
				.IgnoreGameObjectHierarchy( GameObject )
				.Run();
			if ( tr.Hit )
			{
				Explode( isSplash: false );
				return;
			}
		}

		if ( _armedTime > 8f )
		{
			GameObject.Destroy();
		}
	}

	void Explode( bool isSplash )
	{
		if ( _exploded ) return;
		_exploded = true;

		float blastIn = BlastRadiusMeters * BfUnits.InchesPerMeter * (isSplash ? 2.2f : 1.3f);
		foreach ( var boat in Scene.GetAllComponents<BfBoat>() )
		{
			if ( !boat.IsValid() ) continue;
			float dist = boat.WorldPosition.Distance( WorldPosition );
			if ( dist < blastIn + 220f )
			{
				if ( !isSplash )
				{
					int breached = boat.ApplyBlastDamage( WorldPosition, BlastRadiusMeters, BlastDamage );
					Log.Info( $"[BfCannonShell] Direct hit breached {breached} cells (sunk={boat.IsSunk})" );
				}
				// Massive knockback impulse + overtopping water!
				var dir = (boat.WorldPosition - WorldPosition + Vector3.Up * 40f).Normal;
				float fall = Math.Clamp( 1f - dist / (blastIn + 220f), 0.15f, 1f );
				boat.ApplyImpulseSiAt( WorldPosition, dir * (2400f * fall) );
				boat.AddWaterAtWorld( WorldPosition, (isSplash ? 1.8 : 1.1) * fall );
			}
		}

		Sound.Play( "sounds/water_enter.sound", WorldPosition );
		GameObject.Destroy();
	}
}
