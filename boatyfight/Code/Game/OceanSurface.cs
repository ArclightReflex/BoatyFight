using System;
using System.Collections.Generic;
using BoatyFight.Sim;

namespace BoatyFight;

/// <summary>
/// Renders a deterministic procedural Gerstner ocean surface directly mirroring
/// BoatyFight.Sim.GerstnerWaveField (single source of truth for wave height).
/// </summary>
public sealed class OceanSurface : Component
{
    public static OceanSurface Current { get; private set; }

    [Property] public float ArenaRadiusMeters { get; set; } = 120f;
    [Property] public int GridResolution { get; set; } = 40;
    [Property] public uint MatchSeed { get; set; } = 2026u;
    [Property] public SeaState InitialSeaState { get; set; } = SeaState.Swell;

    public GerstnerWaveField WaveField { get; private set; }
    public uint SimTick { get; private set; }

    private ModelRenderer _renderer;
    private Material _material;
    private readonly List<Vertex> _vertices = new( 2048 );
    private readonly List<int> _indices = new( 10000 );
    private int _meshRefreshCounter;

    protected override void OnAwake()
    {
        Current = this;
        WaveField = GerstnerWaveField.CreatePreset( InitialSeaState, MatchSeed );
        EnsureVisuals();
        RebuildMesh();
    }

    protected override void OnDestroy()
    {
        if ( Current == this ) Current = null;
    }

    private void EnsureVisuals()
    {
        _renderer = Components.GetOrCreate<ModelRenderer>();
        var mat = Material.Load( "materials/default/vertex_color.vmat" );
        if ( mat == null || !mat.IsValid() )
            mat = Material.Load( "materials/default.vmat" );
        _material = mat;
        _renderer.Tint = new Color( 0.90f, 0.96f, 1.0f, 1.0f );
    }

    protected override void OnFixedUpdate()
    {
        SimTick++;
        _meshRefreshCounter++;
        if ( _meshRefreshCounter >= 2 )
        {
            _meshRefreshCounter = 0;
            RebuildMesh();
        }
    }

    private void RebuildMesh()
    {
        if ( WaveField == null || _renderer == null ) return;

        int n = Math.Clamp( GridResolution, 12, 48 );
        float halfSizeM = ArenaRadiusMeters;
        float stepM = (halfSizeM * 2f) / n;
        float t = SimTick * SimConstants.FixedDt;
        float ipm = SimUnits.InchesPerMeter;

        _vertices.Clear();
        _indices.Clear();

        var mins = new Vector3( float.MaxValue );
        var maxs = new Vector3( float.MinValue );

        for ( int y = 0; y <= n; y++ )
        for ( int x = 0; x <= n; x++ )
        {
            float rx = -halfSizeM + x * stepM;
            float ry = -halfSizeM + y * stepM;
            Vec3 p = WaveField.EvaluateRestPoint( rx, ry, t );
            WaveSample s = WaveField.SampleXY( p.X, p.Y, t );
            Vec3 nrm = s.Normal;

            float crest = Math.Clamp( (p.Z + 0.8f) / 1.8f, 0f, 1f );
            Color32 col = Color.Lerp( new Color( 0.04f, 0.18f, 0.34f, 1f ), new Color( 0.25f, 0.66f, 0.82f, 1f ), crest );
            Vector3 pos = new( p.X * ipm, p.Y * ipm, p.Z * ipm );
            mins = mins.ComponentMin( pos );
            maxs = maxs.ComponentMax( pos );

            _vertices.Add( new Vertex(
                pos,
                new Vector3( nrm.X, nrm.Y, nrm.Z ),
                Vector3.Right,
                new Vector4( x * 0.25f, y * 0.25f, 0f, 0f ) ) { Color = col } );
        }

        int stride = n + 1;
        for ( int y = 0; y < n; y++ )
        for ( int x = 0; x < n; x++ )
        {
            int i00 = y * stride + x;
            int i10 = i00 + 1;
            int i01 = i00 + stride;
            int i11 = i01 + 1;
            _indices.Add( i00 );
            _indices.Add( i10 );
            _indices.Add( i11 );
            _indices.Add( i00 );
            _indices.Add( i11 );
            _indices.Add( i01 );
        }

        var mesh = new Mesh( _material );
        mesh.CreateVertexBuffer( _vertices.Count, _vertices );
        mesh.CreateIndexBuffer( _indices.Count, _indices );
        mesh.Bounds = new BBox( mins, maxs );
        _renderer.Model = Model.Builder.AddMesh( mesh ).Create();
    }
}
