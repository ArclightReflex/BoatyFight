// BoatyFight Sandbox Addon — Procedural Gerstner Ocean Surface (spawnable from Q-menu)
// Also works as a real water surface reference for all BfBoat hulls and player swimming!

[Title( "BoatyFight Ocean" )]
[Icon( "waves" )]
public sealed class BfOceanSurface : Component
{
	[Property] public float SizeMeters { get; set; } = 90f;
	[Property] public int Resolution { get; set; } = 32;
	[Property, Range( 0f, 2f )] public float WaveScale { get; set; } = 1.0f;

	ModelRenderer _renderer;
	Material _material;
	readonly List<Vertex> _verts = new( 1200 );
	readonly List<int> _indices = new( 7000 );
	int _tick;

	protected override void OnAwake()
	{
		_renderer = Components.GetOrCreate<ModelRenderer>();
		_material = Material.Load( "materials/default/vertex_color.vmat" ) ?? Material.Load( "materials/default.vmat" );
		Rebuild();
	}

	protected override void OnFixedUpdate()
	{
		// Push players upward gently if they fall below the ocean wave height (swim bounce).
		float t = Time.Now;
		foreach ( var player in Scene.GetAllComponents<PlayerController>() )
		{
			if ( !player.IsValid() || player.IsProxy ) continue;
			float seaZ = BfUnits.SampleOceanHeightIn( Scene, player.WorldPosition.x, player.WorldPosition.y, t );
			if ( player.WorldPosition.z < seaZ - 26f && player.Body.IsValid() )
			{
				var v = player.Body.Velocity;
				float boost = Input.Down( "jump" ) ? 240f : 90f;
				player.Body.Velocity = new Vector3( v.x * 0.92f, v.y * 0.92f, MathF.Max( v.z, boost ) );
			}
		}

		_tick++;
		if ( _tick >= 3 )
		{
			_tick = 0;
			Rebuild();
		}
	}

	void Rebuild()
	{
		if ( !_renderer.IsValid() || _material is null ) return;

		int n = Math.Clamp( Resolution, 12, 40 );
		float halfIn = SizeMeters * BfUnits.InchesPerMeter;
		float stepIn = (halfIn * 2f) / n;
		float t = Time.Now;

		_verts.Clear();
		_indices.Clear();
		var mins = new Vector3( float.MaxValue );
		var maxs = new Vector3( float.MinValue );

		for ( int y = 0; y <= n; y++ )
		for ( int x = 0; x <= n; x++ )
		{
			float lx = -halfIn + x * stepIn;
			float ly = -halfIn + y * stepIn;
			float wx = WorldPosition.x + lx;
			float wy = WorldPosition.y + ly;
			float wz = BfUnits.SampleOceanHeightIn( Scene, wx, wy, t );
			float lz = wz - WorldPosition.z;
			var nrm = BfUnits.SampleOceanNormal( Scene, wx, wy, t );

			float crest = Math.Clamp( (lz * BfUnits.MetersPerInch + 0.6f) / 1.4f, 0f, 1f );
			Color32 col = Color.Lerp( new Color( 0.05f, 0.22f, 0.42f, 1f ), new Color( 0.22f, 0.68f, 0.86f, 1f ), crest );
			var p = new Vector3( lx, ly, lz );
			mins = mins.ComponentMin( p );
			maxs = maxs.ComponentMax( p );
			_verts.Add( new Vertex( p, nrm, Vector3.Right, new Vector4( x * 0.25f, y * 0.25f, 0, 0 ) ) { Color = col } );
		}

		int stride = n + 1;
		for ( int y = 0; y < n; y++ )
		for ( int x = 0; x < n; x++ )
		{
			int i00 = y * stride + x;
			int i10 = i00 + 1;
			int i01 = i00 + stride;
			int i11 = i01 + 1;
			_indices.Add( i00 ); _indices.Add( i10 ); _indices.Add( i11 );
			_indices.Add( i00 ); _indices.Add( i11 ); _indices.Add( i01 );
		}

		var mesh = new Mesh( _material );
		mesh.CreateVertexBuffer( _verts.Count, _verts );
		mesh.CreateIndexBuffer( _indices.Count, _indices );
		mesh.Bounds = new BBox( mins, maxs );
		_renderer.Model = Model.Builder.AddMesh( mesh ).Create();
	}
}
