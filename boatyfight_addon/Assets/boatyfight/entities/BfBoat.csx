// BoatyFight Sandbox Addon — Real Physics Voxel Boat Entity (spawnable from Q-menu)
// Built directly on s&box's native Rigidbody + BoxCollider compound collision so the native
// Sandbox PlayerController, Physgun, Toolgun, and carryable Cannon Shells interact naturally!

[Title( "BoatyFight Boat" )]
[Icon( "sailing" )]
public sealed class BfBoat : Component
{
	public const int CellCount = BfUnits.CellCount;

	// Cell type bytes: 0=Empty, 1=Hull, 2=Bulkhead, 3=Foam, 4=Core
	public readonly byte[] Cells = new byte[CellCount];
	public readonly byte[] Holdable = new byte[CellCount];
	public readonly ushort[] Hp = new ushort[CellCount];
	public readonly double[] Water = new double[CellCount];
	readonly double[] _waterNext = new double[CellCount];
	readonly double[] _candOut = new double[CellCount];
	readonly double[] _candIn = new double[CellCount];

	[RequireComponent] public Rigidbody Body { get; set; }
	[Property] public bool IsEnemy { get; set; }
	[Property, Sync( SyncFlags.FromHost )] public float TotalWaterCells { get; set; }
	[Property, Sync( SyncFlags.FromHost )] public bool IsSunk { get; set; }
	[Property, Sync( SyncFlags.FromHost )] public int CoreHp { get; set; } = 300;
	[Property] public float TargetMassKg { get; set; } = 420f; // Tuned so water cannon actually SHOVES the boat!

	ModelRenderer _hullRenderer;
	GameObject _waterGo;
	ModelRenderer _waterRenderer;
	int _caTick;
	int _waterMeshTick;
	int _coreIdx = -1;

	static readonly int[] Dx = { 1, -1, 0, 0, 0, 0 };
	static readonly int[] Dy = { 0, 0, 1, -1, 0, 0 };
	static readonly int[] Dz = { 0, 0, 0, 0, 1, -1 };
	static readonly Vector3[][] FaceCorners =
	{
		new[] { new Vector3( 1, 0, 0 ), new Vector3( 1, 1, 0 ), new Vector3( 1, 1, 1 ), new Vector3( 1, 0, 1 ) },
		new[] { new Vector3( 0, 1, 0 ), new Vector3( 0, 0, 0 ), new Vector3( 0, 0, 1 ), new Vector3( 0, 1, 1 ) },
		new[] { new Vector3( 1, 1, 0 ), new Vector3( 0, 1, 0 ), new Vector3( 0, 1, 1 ), new Vector3( 1, 1, 1 ) },
		new[] { new Vector3( 0, 0, 0 ), new Vector3( 1, 0, 0 ), new Vector3( 1, 0, 1 ), new Vector3( 0, 0, 1 ) },
		new[] { new Vector3( 0, 0, 1 ), new Vector3( 1, 0, 1 ), new Vector3( 1, 1, 1 ), new Vector3( 0, 1, 1 ) },
		new[] { new Vector3( 0, 1, 0 ), new Vector3( 1, 1, 0 ), new Vector3( 1, 0, 0 ), new Vector3( 0, 0, 0 ) },
	};
	static readonly Vector3[] FaceNormals = { new( 1, 0, 0 ), new( -1, 0, 0 ), new( 0, 1, 0 ), new( 0, -1, 0 ), new( 0, 0, 1 ), new( 0, 0, -1 ) };

	protected override void OnAwake()
	{
		_hullRenderer = Components.GetOrCreate<ModelRenderer>();
		if ( !Body.IsValid() ) Body = Components.GetOrCreate<Rigidbody>();
		Body.Gravity = true;
		Body.MassOverride = TargetMassKg;
		// Ice-curling feel: low linear damping, moderate angular damping so boats glide without spinning like tops!
		Body.LinearDamping = 0.08f;
		Body.AngularDamping = 1.6f;

		BuildDefaultSkiff();
		BuildColliders();
		RefreshHullMesh();

		_waterGo = new GameObject( true, "FloodWater" );
		_waterGo.SetParent( GameObject, false );
		_waterRenderer = _waterGo.Components.Create<ModelRenderer>();
		_waterRenderer.Tint = new Color( 0.16f, 0.58f, 0.90f, 0.85f );
	}

	void BuildDefaultSkiff()
	{
		Array.Clear( Cells, 0, CellCount );
		Array.Clear( Holdable, 0, CellCount );
		Array.Clear( Hp, 0, CellCount );
		Array.Clear( Water, 0, CellCount );

		// Open-top skiff spanning X[1..14] (7m), Y[1..6] (3m), Z[0..2] (1.5m)
		for ( int z = 0; z <= 2; z++ )
		for ( int y = 1; y <= 6; y++ )
		for ( int x = 1; x <= 14; x++ )
		{
			bool bottom = z == 0;
			bool wall = x == 1 || x == 14 || y == 1 || y == 6;
			int idx = BfUnits.CellIndex( x, y, z );
			if ( bottom || wall )
			{
				Cells[idx] = 1;
				Hp[idx] = 140;
			}
			else
			{
				Holdable[idx] = 1;
			}
		}

		// Bow spray shield
		for ( int y = 1; y <= 6; y++ )
		{
			int idx = BfUnits.CellIndex( 14, y, 3 );
			Cells[idx] = 1; Hp[idx] = 160;
		}

		// Low central watertight bulkhead
		for ( int y = 2; y <= 5; y++ )
		{
			int idx = BfUnits.CellIndex( 7, y, 1 );
			Cells[idx] = 2; Hp[idx] = 200; Holdable[idx] = 0;
		}

		// Buoyancy foam blocks in bow & stern corners
		int[] foamCoords = { BfUnits.CellIndex( 2, 2, 1 ), BfUnits.CellIndex( 2, 5, 1 ), BfUnits.CellIndex( 13, 2, 1 ), BfUnits.CellIndex( 13, 5, 1 ) };
		foreach ( var fc in foamCoords ) { Cells[fc] = 3; Hp[fc] = 80; Holdable[fc] = 0; }

		// Core block near stern-center
		_coreIdx = BfUnits.CellIndex( 4, 3, 1 );
		Cells[_coreIdx] = 4; Hp[_coreIdx] = 300; Holdable[_coreIdx] = 0;
		CoreHp = 300;
	}

	void BuildColliders()
	{
		// Clean 5-box hull tray collider so native PlayerController walks inside the boat smoothly!
		foreach ( var old in GameObject.Components.GetAll<BoxCollider>().ToList() )
			old.Destroy();

		float a = BfUnits.CellSizeIn;
		float len = 14f * a;
		float wid = 6f * a;
		float wallH = 3f * a;

		AddBox( new Vector3( 0, 0, a * 0.5f ), new Vector3( len, wid, a ) );                          // floor
		AddBox( new Vector3( 0, -(wid * 0.5f - a * 0.5f), wallH * 0.5f ), new Vector3( len, a, wallH ) ); // starboard wall
		AddBox( new Vector3( 0, (wid * 0.5f - a * 0.5f), wallH * 0.5f ), new Vector3( len, a, wallH ) );  // port wall
		AddBox( new Vector3( len * 0.5f - a * 0.5f, 0, wallH * 0.5f + a * 0.5f ), new Vector3( a, wid, wallH + a ) ); // bow
		AddBox( new Vector3( -(len * 0.5f - a * 0.5f), 0, wallH * 0.5f ), new Vector3( a, wid, wallH ) ); // stern
	}

	void AddBox( Vector3 center, Vector3 size )
	{
		var bc = GameObject.Components.Create<BoxCollider>();
		bc.Center = center;
		bc.Scale = size;
	}

	/// <summary>
	/// Finds the holdable interior cell closest to a world position (for water cannon / burst spills).
	/// </summary>
	public int FindNearestHoldableCell( Vector3 worldPos )
	{
		var lp = WorldTransform.PointToLocal( worldPos );
		int best = -1;
		float bestSq = float.MaxValue;
		for ( int i = 0; i < CellCount; i++ )
		{
			if ( Holdable[i] == 0 ) continue;
			int x = i % BfUnits.GridX;
			int t = i / BfUnits.GridX;
			int y = t % BfUnits.GridY;
			int z = t / BfUnits.GridY;
			var c = BfUnits.CellCenterLocalIn( x, y, z );
			float dSq = (c - lp).LengthSquared;
			if ( dSq < bestSq ) { bestSq = dSq; best = i; }
		}
		return best;
	}

	public void AddWaterAtWorld( Vector3 worldPos, double cellUnits )
	{
		if ( !Networking.IsHost || cellUnits <= 0 ) return;
		int idx = FindNearestHoldableCell( worldPos );
		if ( idx < 0 ) return;
		Water[idx] = Math.Min( 1.5, Water[idx] + cellUnits );
		RecalcTotalWater();
		RefreshWaterMesh();
	}

	public double PumpWaterAtWorld( Vector3 worldPos, double requested )
	{
		if ( !Networking.IsHost || requested <= 0 ) return 0;
		int idx = FindNearestHoldableCell( worldPos );
		if ( idx < 0 ) return 0;
		double take = Math.Min( requested, Water[idx] );
		Water[idx] -= take;
		RecalcTotalWater();
		return take;
	}

	void RecalcTotalWater()
	{
		double sumW = 0.0;
		for ( int i = 0; i < CellCount; i++ ) sumW += Water[i];
		TotalWaterCells = (float)sumW;
	}

	/// <summary>
	/// Punches blast damage into voxel hull cells near worldPos and updates visuals/flood breaches.
	/// </summary>
	public int ApplyBlastDamage( Vector3 worldPos, float radiusMeters, int maxDamage )
	{
		if ( !Networking.IsHost ) return 0;
		var lp = WorldTransform.PointToLocal( worldPos ) * BfUnits.MetersPerInch;
		float rSq = radiusMeters * radiusMeters;
		int breached = 0;

		for ( int z = 0; z < BfUnits.GridZ; z++ )
		for ( int y = 0; y < BfUnits.GridY; y++ )
		for ( int x = 0; x < BfUnits.GridX; x++ )
		{
			int idx = BfUnits.CellIndex( x, y, z );
			if ( Cells[idx] == 0 ) continue;
			var c = BfUnits.CellCenterLocalM( x, y, z );
			float dSq = (c - lp).LengthSquared;
			if ( dSq > rSq ) continue;

			float fall = 1f - MathF.Sqrt( dSq ) / MathF.Max( radiusMeters, 0.01f );
			int dmg = (int)MathF.Max( 1f, maxDamage * (0.4f + 0.6f * fall) );
			if ( Hp[idx] <= dmg )
			{
				bool wasCore = Cells[idx] == 4;
				Cells[idx] = 0;
				Hp[idx] = 0;
				breached++;
				if ( wasCore ) { CoreHp = 0; IsSunk = true; }
			}
			else
			{
				Hp[idx] = (ushort)(Hp[idx] - dmg);
				if ( Cells[idx] == 4 ) CoreHp = Hp[idx];
			}
		}

		if ( breached > 0 ) RefreshHullMesh();
		return breached;
	}

	/// <summary>
	/// Applies a real SI impulse (N*s) at a world point using the verified s&amp;box signature
	/// PhysicsBody.ApplyImpulseAt(position, impulseInches).
	/// </summary>
	public void ApplyImpulseSiAt( Vector3 worldPosIn, Vector3 impulseSi )
	{
		if ( !Networking.IsHost || !Body.IsValid() ) return;
		var pb = Body.PhysicsBody;
		if ( pb is null ) return;
		pb.ApplyImpulseAt( worldPosIn, impulseSi * BfUnits.InchesPerMeter );
	}

	protected override void OnFixedUpdate()
	{
		if ( !Networking.IsHost || !Body.IsValid() ) return;

		float dt = Time.Delta;
		float t = Time.Now;
		var pb = Body.PhysicsBody;
		if ( pb is null ) return;

		// 1. Update dynamic mass = dry hull + flood water weight (so flooding really weighs down & sinks!)
		double sumW = 0.0;
		for ( int i = 0; i < CellCount; i++ ) sumW += Water[i];
		TotalWaterCells = (float)sumW;
		Body.MassOverride = MathF.Max( 180f, TargetMassKg + (float)(sumW * 18.0) );

		// 2. Multi-point Gerstner buoyancy on native Rigidbody (skip if sunk to let it sink dramatically!)
		if ( !IsSunk )
		{
			// 8 hull corner/mid sample points along keel (z=0.5*a local)
			float lxSpan = 6.2f * BfUnits.CellSizeIn;
			float lySpan = 2.4f * BfUnits.CellSizeIn;
			float lz = 0.65f * BfUnits.CellSizeIn;
			float weightN = Body.MassOverride * 800f; // Source gravity ~800 in/s^2
			float perPointMaxF = (weightN * 2.75f) / 8f;

			for ( int sx = -1; sx <= 1; sx += 1 )
			for ( int sy = -1; sy <= 1; sy += 2 )
			{
				// 6-point keel grid (bow/mid/stern x port/starboard)
				var localPt = new Vector3( sx * lxSpan, sy * lySpan, lz );
				var worldPt = WorldTransform.PointToWorld( localPt );
				float seaZ = BfUnits.SampleOceanHeightIn( Scene, worldPt.x, worldPt.y, t );
				float depthIn = seaZ - worldPt.z;
				if ( depthIn <= 0f ) continue;

				float sub = Math.Clamp( depthIn / (2.6f * BfUnits.CellSizeIn), 0f, 1.3f );
				float forceZ = (perPointMaxF * (8f / 6f)) * sub;
				pb.ApplyForceAt( worldPt, new Vector3( 0, 0, forceZ ) );
			}

			// Extra vertical heave damping + upright bias on pitch/roll so boats bob smoothly.
			var v = pb.Velocity;
			pb.Velocity = new Vector3( v.x, v.y, v.z * MathF.Exp( -2.2f * dt ) );
			var up = WorldTransform.Up;
			if ( up.z < -0.35f && WorldPosition.z < BfUnits.SampleOceanHeightIn( Scene, WorldPosition.x, WorldPosition.y, t ) - 18f )
				IsSunk = true;
		}
		else
		{
			// Sink gradually once core is destroyed or boat capsizes.
			pb.ApplyForce( new Vector3( 0, 0, -Body.MassOverride * 450f ) );
		}

		// 3. Conservative gravity-projected CA flooding every 5 ticks (~10 Hz)
		_caTick++;
		if ( _caTick >= 5 )
		{
			_caTick = 0;
			StepFloodCa( t );
		}

		// 4. Refresh interior water surface visual
		_waterMeshTick++;
		if ( _waterMeshTick >= 6 )
		{
			_waterMeshTick = 0;
			RefreshWaterMesh();
		}
	}

	void StepFloodCa( float t )
	{
		Vector3 upLocal = WorldTransform.Rotation.Inverse * Vector3.Up;
		const double k = 0.035;
		Array.Clear( _candOut, 0, CellCount );
		Array.Clear( _candIn, 0, CellCount );
		Array.Copy( Water, _waterNext, CellCount );

		for ( int z = 0; z < BfUnits.GridZ; z++ )
		for ( int y = 0; y < BfUnits.GridY; y++ )
		for ( int x = 0; x < BfUnits.GridX; x++ )
		{
			int i = BfUnits.CellIndex( x, y, z );
			if ( Holdable[i] == 0 ) continue;
			double wi = Water[i];
			Vector3 ci = BfUnits.CellCenterLocalM( x, y, z );
			double hi = Vector3.Dot( upLocal, ci ) / BfUnits.CellSizeM + Head( wi );

			// Check 3 positive neighbors
			AccumFace( i, x + 1, y, z, upLocal, hi, wi, k );
			AccumFace( i, x, y + 1, z, upLocal, hi, wi, k );
			AccumFace( i, x, y, z + 1, upLocal, hi, wi, k );

			// Check breaches to sea on all 6 faces
			int openSea = 0;
			for ( int f = 0; f < 6; f++ )
			{
				int nx = x + Dx[f], ny = y + Dy[f], nz = z + Dz[f];
				if ( !BfUnits.InBounds( nx, ny, nz ) ) { openSea++; continue; }
				int nIdx = BfUnits.CellIndex( nx, ny, nz );
				if ( Cells[nIdx] == 0 && Holdable[nIdx] == 0 ) openSea++;
			}
			if ( openSea > 0 && !IsSunk )
			{
				var wp = WorldTransform.PointToWorld( BfUnits.CellCenterLocalIn( x, y, z ) );
				float seaZ = BfUnits.SampleOceanHeightIn( Scene, wp.x, wp.y, t );
				if ( seaZ > wp.z - BfUnits.CellSizeIn * 0.45f )
				{
					double diff = Math.Clamp( (seaZ - wp.z) / BfUnits.CellSizeIn + 0.5 - wi, 0.0, 1.0 );
					double q = Math.Min( 0.04 * openSea * diff, 0.12 * openSea );
					double room = 1.5 - wi;
					_waterNext[i] += Math.Min( q, Math.Max( 0.0, room ) );
				}
			}
		}

		// Apply pairwise conservative internal flows
		for ( int z = 0; z < BfUnits.GridZ; z++ )
		for ( int y = 0; y < BfUnits.GridY; y++ )
		for ( int x = 0; x < BfUnits.GridX; x++ )
		{
			int i = BfUnits.CellIndex( x, y, z );
			if ( Holdable[i] == 0 ) continue;
			double wi = Water[i];
			Vector3 ci = BfUnits.CellCenterLocalM( x, y, z );
			double hi = Vector3.Dot( upLocal, ci ) / BfUnits.CellSizeM + Head( wi );

			ApplyFace( i, x + 1, y, z, upLocal, hi, wi, k );
			ApplyFace( i, x, y + 1, z, upLocal, hi, wi, k );
			ApplyFace( i, x, y, z + 1, upLocal, hi, wi, k );
		}

		Array.Copy( _waterNext, Water, CellCount );
	}

	static double Head( double w ) => w <= 0 ? 0 : (w <= 1 ? w : 1 + 2 * (w - 1));

	void AccumFace( int i, int nx, int ny, int nz, Vector3 upLocal, double hi, double wi, double k )
	{
		if ( !BfUnits.InBounds( nx, ny, nz ) ) return;
		int j = BfUnits.CellIndex( nx, ny, nz );
		if ( Holdable[j] == 0 ) return;
		double wj = Water[j];
		double hj = Vector3.Dot( upLocal, BfUnits.CellCenterLocalM( nx, ny, nz ) ) / BfUnits.CellSizeM + Head( wj );
		double diff = hi - hj;
		if ( diff > 0 && wi > 1e-9 ) { double q = Math.Min( k * diff, 0.12 ); _candOut[i] += q; _candIn[j] += q; }
		else if ( diff < 0 && wj > 1e-9 ) { double q = Math.Min( k * (-diff), 0.12 ); _candOut[j] += q; _candIn[i] += q; }
	}

	void ApplyFace( int i, int nx, int ny, int nz, Vector3 upLocal, double hi, double wi, double k )
	{
		if ( !BfUnits.InBounds( nx, ny, nz ) ) return;
		int j = BfUnits.CellIndex( nx, ny, nz );
		if ( Holdable[j] == 0 ) return;
		double wj = Water[j];
		double hj = Vector3.Dot( upLocal, BfUnits.CellCenterLocalM( nx, ny, nz ) ) / BfUnits.CellSizeM + Head( wj );
		double diff = hi - hj;
		if ( Math.Abs( diff ) <= 1e-9 ) return;
		int src = diff > 0 ? i : j;
		int dst = diff > 0 ? j : i;
		double mag = Math.Min( k * Math.Abs( diff ), 0.12 );
		if ( Water[src] <= 1e-9 ) return;
		double sOut = _candOut[src] > 1e-12 ? Math.Min( 1.0, Math.Max( 0.0, Water[src] ) / _candOut[src] ) : 0.0;
		double sIn = _candIn[dst] > 1e-12 ? Math.Min( 1.0, Math.Max( 0.0, 1.5 - Water[dst] ) / _candIn[dst] ) : 0.0;
		double actual = mag * Math.Min( sOut, sIn );
		_waterNext[src] -= actual;
		_waterNext[dst] += actual;
	}

	Color CellCol( byte type ) => type switch
	{
		1 => IsEnemy ? new Color( 0.58f, 0.24f, 0.19f ) : new Color( 0.64f, 0.44f, 0.26f ),
		2 => new Color( 0.34f, 0.38f, 0.42f ),
		3 => new Color( 0.92f, 0.78f, 0.24f ),
		4 => IsEnemy ? new Color( 0.95f, 0.24f, 0.18f ) : new Color( 0.20f, 0.82f, 0.98f ),
		_ => Color.White,
	};

	public void RefreshHullMesh()
	{
		if ( !_hullRenderer.IsValid() ) return;
		var verts = new List<Vertex>( 2048 );
		var indices = new List<int>( 3072 );
		float a = BfUnits.CellSizeIn;
		float hx = BfUnits.GridX * 0.5f * a;
		float hy = BfUnits.GridY * 0.5f * a;
		var mins = new Vector3( float.MaxValue );
		var maxs = new Vector3( float.MinValue );

		for ( int z = 0; z < BfUnits.GridZ; z++ )
		for ( int y = 0; y < BfUnits.GridY; y++ )
		for ( int x = 0; x < BfUnits.GridX; x++ )
		{
			int idx = BfUnits.CellIndex( x, y, z );
			byte t = Cells[idx];
			if ( t == 0 ) continue;
			var col = CellCol( t );
			var bp = new Vector3( x * a - hx, y * a - hy, z * a );

			for ( int f = 0; f < 6; f++ )
			{
				int nx = x + Dx[f], ny = y + Dy[f], nz = z + Dz[f];
				if ( BfUnits.InBounds( nx, ny, nz ) && Cells[BfUnits.CellIndex( nx, ny, nz )] != 0 ) continue;
				var n = FaceNormals[f];
				var tan = MathF.Abs( n.z ) < 0.9f ? Vector3.Cross( n, Vector3.Up ).Normal : Vector3.Right;
				float shade = f == 4 ? 1f : (f == 5 ? 0.62f : (f < 2 ? 0.85f : 0.76f));
				Color32 fc = new Color( col.r * shade, col.g * shade, col.b * shade, 1f );
				var c = FaceCorners[f];
				int s = verts.Count;
				for ( int k = 0; k < 4; k++ )
				{
					var p = bp + c[k] * a;
					mins = mins.ComponentMin( p ); maxs = maxs.ComponentMax( p );
					verts.Add( new Vertex( p, n, tan, new Vector4( k == 1 || k == 2 ? 1 : 0, k >= 2 ? 1 : 0, 0, 0 ) ) { Color = fc } );
				}
				indices.Add( s ); indices.Add( s + 1 ); indices.Add( s + 2 );
				indices.Add( s ); indices.Add( s + 2 ); indices.Add( s + 3 );
			}
		}

		if ( verts.Count == 0 ) { _hullRenderer.Model = null; return; }
		var mat = Material.Load( "materials/default/vertex_color.vmat" ) ?? Material.Load( "materials/default.vmat" );
		var mesh = new Mesh( mat );
		mesh.CreateVertexBuffer( verts.Count, verts );
		mesh.CreateIndexBuffer( indices.Count, indices );
		mesh.Bounds = new BBox( mins, maxs );
		_hullRenderer.Model = Model.Builder.AddMesh( mesh ).Create();
	}

	void RefreshWaterMesh()
	{
		if ( !_waterRenderer.IsValid() ) return;
		var verts = new List<Vertex>( 512 );
		var indices = new List<int>( 768 );
		float a = BfUnits.CellSizeIn;
		float hx = BfUnits.GridX * 0.5f * a;
		float hy = BfUnits.GridY * 0.5f * a;
		var mins = new Vector3( float.MaxValue );
		var maxs = new Vector3( float.MinValue );
		Color32 wc = new Color( 0.14f, 0.58f, 0.90f, 0.85f );

		for ( int z = 0; z < BfUnits.GridZ; z++ )
		for ( int y = 0; y < BfUnits.GridY; y++ )
		for ( int x = 0; x < BfUnits.GridX; x++ )
		{
			int idx = BfUnits.CellIndex( x, y, z );
			if ( Holdable[idx] == 0 || Water[idx] <= 0.04 ) continue;
			float fill = (float)Math.Clamp( Water[idx], 0.05, 1.0 );
			var bp = new Vector3( x * a - hx, y * a - hy, z * a );
			float tz = bp.z + fill * a;
			int s = verts.Count;
			var p0 = new Vector3( bp.x, bp.y, tz );
			var p2 = new Vector3( bp.x + a, bp.y + a, tz );
			mins = mins.ComponentMin( p0 ); maxs = maxs.ComponentMax( p2 );
			verts.Add( new Vertex( p0, Vector3.Up, Vector3.Right, new Vector4( 0, 0, 0, 0 ) ) { Color = wc } );
			verts.Add( new Vertex( new Vector3( bp.x + a, bp.y, tz ), Vector3.Up, Vector3.Right, new Vector4( 1, 0, 0, 0 ) ) { Color = wc } );
			verts.Add( new Vertex( p2, Vector3.Up, Vector3.Right, new Vector4( 1, 1, 0, 0 ) ) { Color = wc } );
			verts.Add( new Vertex( new Vector3( bp.x, bp.y + a, tz ), Vector3.Up, Vector3.Right, new Vector4( 0, 1, 0, 0 ) ) { Color = wc } );
			indices.Add( s ); indices.Add( s + 1 ); indices.Add( s + 2 );
			indices.Add( s ); indices.Add( s + 2 ); indices.Add( s + 3 );
		}

		if ( verts.Count == 0 ) { _waterRenderer.Model = null; return; }
		var mat = Material.Load( "materials/default/vertex_color.vmat" ) ?? Material.Load( "materials/default.vmat" );
		var mesh = new Mesh( mat );
		mesh.CreateVertexBuffer( verts.Count, verts );
		mesh.CreateIndexBuffer( indices.Count, indices );
		mesh.Bounds = new BBox( mins, maxs );
		_waterRenderer.Model = Model.Builder.AddMesh( mesh ).Create();
	}
}
