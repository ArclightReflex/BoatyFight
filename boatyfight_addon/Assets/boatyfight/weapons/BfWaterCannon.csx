// BoatyFight Sandbox Addon — Handheld Water Cannon (native BaseSandboxWeapon!)
// Integrates seamlessly into s&box Sandbox's 1-9 hotbar, Q-menu Weapons tab, Citizen hands & camera!
// - Hold LMB to charge launch power; releasing fires a high-impulse water blast.
// - Holding past OverchargeBurstSeconds triggers a harmless burst (0 HP damage, spills water at your feet).
// - Hold RMB to pump water (slow from sea, fast from flooded BfBoat bilge!).
// - FIXES M1 BUG: ignores self-boat when computing recoil so standing on your boat pushes the BOAT,
//   NOT throwing you off the deck!

[Title( "Water Cannon" )]
public sealed class BfWaterCannon : BaseSandboxWeapon
{
	public BfWaterCannon()
	{
		UsesAmmo = false;
	}

	[Property] public float FullChargeSeconds { get; set; } = 1.6f;
	[Property] public float OverchargeBurstSeconds { get; set; } = 2.4f;
	[Property] public float BaseImpulseSi { get; set; } = 2600f; // tuned for 420 kg BfBoat -> ~6 m/s punch!
	[Property] public float MaxWaterRangeIn { get; set; } = 900f;

	[Sync( SyncFlags.FromHost )] public float TankFill { get; set; } = 1.0f;
	[Sync( SyncFlags.FromHost )] public float ChargeSec { get; set; } = 0f;
	[Sync( SyncFlags.FromHost )] public bool IsCharging { get; set; }

	protected override void OnPrimaryDown()
	{
		if ( !Networking.IsHost ) return;
		if ( !IsCharging )
		{
			if ( TankFill < 0.15f ) return;
			IsCharging = true;
			ChargeSec = 0f;
		}
		ChargeSec += Time.Delta;
		if ( ChargeSec >= OverchargeBurstSeconds )
		{
			// Harmless burst (炸膛): 0 HP damage, spills water into boat beneath player!
			IsCharging = false;
			ChargeSec = 0f;
			TankFill = MathF.Max( 0f, TankFill - 0.25f );
			var standing = FindBoatUnderOwner();
			if ( standing.IsValid() )
				standing.AddWaterAtWorld( Owner?.WorldPosition ?? WorldPosition, 0.45 );
			Sound.Play( "entities/balloon/sounds/balloon_pop.sound", WorldPosition );
			Log.Info( "[BfWaterCannon] Overcharge burst! (0 dmg, spilled water)" );
		}
	}

	protected override void OnPrimaryReleased()
	{
		if ( !Networking.IsHost || !IsCharging ) return;
		float power = Math.Clamp( ChargeSec / FullChargeSeconds, 0.22f, 1.0f );
		IsCharging = false;
		ChargeSec = 0f;
		TankFill = MathF.Max( 0f, TankFill - (0.12f + 0.28f * power) );
		FireWaterShot( power );
	}

	protected override void OnSecondaryDown()
	{
		if ( !Networking.IsHost || TankFill >= 1.0f ) return;
		var boat = FindBoatUnderOwner();
		double pumped = 0;
		if ( boat.IsValid() )
			pumped = boat.PumpWaterAtWorld( Owner?.WorldPosition ?? WorldPosition, Time.Delta * 0.45 );

		if ( pumped > 1e-4 )
			TankFill = MathF.Min( 1.0f, TankFill + (float)(pumped * 0.55) ); // faster from bilge!
		else
			TankFill = MathF.Min( 1.0f, TankFill + Time.Delta / 10.0f ); // slow from sea
	}

	void FireWaterShot( float power )
	{
		var ray = AimRay;
		var dir = ray.Forward.Normal;
		var ownerGo = Owner?.GameObject;
		var supportBoat = FindBoatUnderOwner();

		// Trace world excluding self-player AND self-boat (so shooting from deck always propels the boat!)
		var tr = Scene.Trace.Ray( ray.Position, ray.Position + dir * MaxWaterRangeIn )
			.IgnoreGameObjectHierarchy( ownerGo )
			.IgnoreGameObjectHierarchy( supportBoat?.GameObject )
			.Run();

		float impulseSi = BaseImpulseSi * power;
		var targetBoat = tr.Hit ? tr.GameObject?.GetComponentInParent<BfBoat>() : null;

		// Push target boat & splash water inside
		if ( targetBoat.IsValid() && targetBoat != supportBoat )
		{
			targetBoat.ApplyImpulseSiAt( tr.HitPosition, dir * impulseSi );
			targetBoat.AddWaterAtWorld( tr.HitPosition, 0.25 * power );
		}
		else if ( tr.Hit && tr.Body.IsValid() )
		{
			tr.Body.ApplyImpulseAt( tr.HitPosition, dir * (impulseSi * BfUnits.InchesPerMeter) );
		}

		// Push OUR boat (not the player!) using 100% recoil transfer when grounded on boat.
		if ( supportBoat.IsValid() )
		{
			supportBoat.ApplyImpulseSiAt( Owner?.WorldPosition ?? WorldPosition, -dir * impulseSi );
		}
		else if ( Owner?.Controller?.Body is Rigidbody playerRb )
		{
			// Only gently nudge player when airborne/swimming!
			playerRb.PhysicsBody?.ApplyImpulse( -dir * (260f * power * BfUnits.InchesPerMeter) );
		}

		Sound.Play( "sounds/water_exit.sound", ray.Position );
		Log.Info( $"[BfWaterCannon] Fired power={power:F2}, supportBoat={(supportBoat.IsValid() ? "YES" : "NO")}, target={(targetBoat.IsValid() ? "BOAT" : "OTHER")}" );
	}

	BfBoat FindBoatUnderOwner()
	{
		var p = Owner?.WorldPosition ?? WorldPosition;
		var tr = Scene.Trace.Ray( p + Vector3.Up * 12f, p - Vector3.Up * 48f )
			.IgnoreGameObjectHierarchy( Owner?.GameObject )
			.Run();
		return tr.Hit ? tr.GameObject?.GetComponentInParent<BfBoat>() : null;
	}
}
