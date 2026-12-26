using System;
using System.Collections.Generic;
using BoatyFight.Sim;

namespace BoatyFight;

/// <summary>
/// Builds culled voxel hull meshes and interior flood-water meshes from ShipGrid
/// using s&amp;box's verified Vertex + Mesh.CreateVertexBuffer API (no external model assets).
/// </summary>
public static class VoxelMeshBuilder
{
    private static readonly int[] Dx = { 1, -1, 0, 0, 0, 0 };
    private static readonly int[] Dy = { 0, 0, 1, -1, 0, 0 };
    private static readonly int[] Dz = { 0, 0, 0, 0, 1, -1 };

    private static readonly Vector3[][] FaceCorners =
    {
        // +X
        new[] { new Vector3( 1, 0, 0 ), new Vector3( 1, 1, 0 ), new Vector3( 1, 1, 1 ), new Vector3( 1, 0, 1 ) },
        // -X
        new[] { new Vector3( 0, 1, 0 ), new Vector3( 0, 0, 0 ), new Vector3( 0, 0, 1 ), new Vector3( 0, 1, 1 ) },
        // +Y
        new[] { new Vector3( 1, 1, 0 ), new Vector3( 0, 1, 0 ), new Vector3( 0, 1, 1 ), new Vector3( 1, 1, 1 ) },
        // -Y
        new[] { new Vector3( 0, 0, 0 ), new Vector3( 1, 0, 0 ), new Vector3( 1, 0, 1 ), new Vector3( 0, 0, 1 ) },
        // +Z
        new[] { new Vector3( 0, 0, 1 ), new Vector3( 1, 0, 1 ), new Vector3( 1, 1, 1 ), new Vector3( 0, 1, 1 ) },
        // -Z
        new[] { new Vector3( 0, 1, 0 ), new Vector3( 1, 1, 0 ), new Vector3( 1, 0, 0 ), new Vector3( 0, 0, 0 ) },
    };

    private static readonly Vector3[] FaceNormals =
    {
        new( 1, 0, 0 ),
        new( -1, 0, 0 ),
        new( 0, 1, 0 ),
        new( 0, -1, 0 ),
        new( 0, 0, 1 ),
        new( 0, 0, -1 ),
    };

    public static Color CellColor( CellType type, bool isEnemy ) => type switch
    {
        CellType.Hull => isEnemy ? new Color( 0.58f, 0.24f, 0.19f ) : new Color( 0.64f, 0.44f, 0.26f ),
        CellType.Bulkhead => new Color( 0.34f, 0.38f, 0.42f ),
        CellType.Foam => new Color( 0.92f, 0.78f, 0.24f ),
        CellType.Scupper => new Color( 0.24f, 0.56f, 0.60f ),
        CellType.Cannon => new Color( 0.16f, 0.18f, 0.22f ),
        CellType.AmmoRack => new Color( 0.48f, 0.30f, 0.14f ),
        CellType.Core => isEnemy ? new Color( 0.95f, 0.25f, 0.18f ) : new Color( 0.20f, 0.78f, 0.95f ),
        CellType.WaterTank => new Color( 0.32f, 0.52f, 0.72f ),
        _ => Color.White,
    };

    private static void AddColoredQuad(
        List<Vertex> vertices,
        List<int> indices,
        Vector3 p0, Vector3 p1, Vector3 p2, Vector3 p3,
        Vector3 normal, Vector3 tangent,
        Color32 color )
    {
        int start = vertices.Count;
        vertices.Add( new Vertex( p0, normal, tangent, new Vector4( 0, 0, 0, 0 ) ) { Color = color } );
        vertices.Add( new Vertex( p1, normal, tangent, new Vector4( 1, 0, 0, 0 ) ) { Color = color } );
        vertices.Add( new Vertex( p2, normal, tangent, new Vector4( 1, 1, 0, 0 ) ) { Color = color } );
        vertices.Add( new Vertex( p3, normal, tangent, new Vector4( 0, 1, 0, 0 ) ) { Color = color } );
        indices.Add( start + 0 );
        indices.Add( start + 1 );
        indices.Add( start + 2 );
        indices.Add( start + 0 );
        indices.Add( start + 2 );
        indices.Add( start + 3 );
    }

    private static Material GetVertexColorMaterial()
    {
        var mat = Material.Load( "materials/default/vertex_color.vmat" );
        if ( mat == null || !mat.IsValid() )
            mat = Material.Load( "materials/default.vmat" );
        return mat;
    }

    public static Model BuildHullModel( ShipGrid grid, bool isEnemy )
    {
        var vertices = new List<Vertex>( 4096 );
        var indices = new List<int>( 6144 );
        float a = SimConstants.CellSize * SimUnits.InchesPerMeter;
        float halfX = SimConstants.GridX * 0.5f * a;
        float halfY = SimConstants.GridY * 0.5f * a;
        var mins = new Vector3( float.MaxValue );
        var maxs = new Vector3( float.MinValue );

        for ( int z = 0; z < SimConstants.GridZ; z++ )
        for ( int y = 0; y < SimConstants.GridY; y++ )
        for ( int x = 0; x < SimConstants.GridX; x++ )
        {
            int idx = SimConstants.CellIndex( x, y, z );
            CellType t = grid.Type[idx];
            if ( t == CellType.Empty ) continue;

            float hpFrac = grid.MaxHp[idx] > 0 ? (float)grid.Hp[idx] / grid.MaxHp[idx] : 1f;
            Color col = Color.Lerp( new Color( 0.18f, 0.12f, 0.10f ), CellColor( t, isEnemy ), Math.Clamp( hpFrac, 0.15f, 1f ) );
            Vector3 basePos = new( x * a - halfX, y * a - halfY, z * a );

            for ( int f = 0; f < 6; f++ )
            {
                int nx = x + Dx[f], ny = y + Dy[f], nz = z + Dz[f];
                if ( SimConstants.InBounds( nx, ny, nz ) && grid.Type[SimConstants.CellIndex( nx, ny, nz )] != CellType.Empty )
                    continue;

                Vector3 n = FaceNormals[f];
                Vector3 tan = Math.Abs( n.z ) < 0.9f ? Vector3.Cross( n, Vector3.Up ).Normal : Vector3.Right;
                float shade = f == 4 ? 1.0f : (f == 5 ? 0.62f : (f < 2 ? 0.85f : 0.76f));
                Color32 faceCol = new Color( col.r * shade, col.g * shade, col.b * shade, 1f );
                var c = FaceCorners[f];
                Vector3 p0 = basePos + c[0] * a;
                Vector3 p1 = basePos + c[1] * a;
                Vector3 p2 = basePos + c[2] * a;
                Vector3 p3 = basePos + c[3] * a;
                mins = mins.ComponentMin( p0 ).ComponentMin( p2 );
                maxs = maxs.ComponentMax( p0 ).ComponentMax( p2 );

                AddColoredQuad( vertices, indices, p0, p1, p2, p3, n, tan, faceCol );
            }
        }

        if ( vertices.Count == 0 ) return null;

        var mesh = new Mesh( GetVertexColorMaterial() );
        mesh.CreateVertexBuffer( vertices.Count, vertices );
        mesh.CreateIndexBuffer( indices.Count, indices );
        mesh.Bounds = new BBox( mins, maxs );
        return Model.Builder.AddMesh( mesh ).Create();
    }

    public static Model BuildFloodWaterModel( ShipGrid grid )
    {
        var vertices = new List<Vertex>( 1024 );
        var indices = new List<int>( 1536 );
        float a = SimConstants.CellSize * SimUnits.InchesPerMeter;
        float halfX = SimConstants.GridX * 0.5f * a;
        float halfY = SimConstants.GridY * 0.5f * a;
        var mins = new Vector3( float.MaxValue );
        var maxs = new Vector3( float.MinValue );
        Color32 waterCol = new Color( 0.14f, 0.56f, 0.88f, 0.82f );

        for ( int z = 0; z < SimConstants.GridZ; z++ )
        for ( int y = 0; y < SimConstants.GridY; y++ )
        for ( int x = 0; x < SimConstants.GridX; x++ )
        {
            int idx = SimConstants.CellIndex( x, y, z );
            if ( grid.Holdable[idx] == 0 ) continue;
            double w = grid.Water[idx];
            if ( w <= 0.04 ) continue;

            float fill = (float)Math.Clamp( w, 0.05, 1.0 );
            Vector3 basePos = new( x * a - halfX, y * a - halfY, z * a );
            float topZ = basePos.z + fill * a;
            Vector3 p0 = new( basePos.x, basePos.y, topZ );
            Vector3 p1 = new( basePos.x + a, basePos.y, topZ );
            Vector3 p2 = new( basePos.x + a, basePos.y + a, topZ );
            Vector3 p3 = new( basePos.x, basePos.y + a, topZ );
            mins = mins.ComponentMin( p0 ).ComponentMin( p2 );
            maxs = maxs.ComponentMax( p0 ).ComponentMax( p2 );

            AddColoredQuad( vertices, indices, p0, p1, p2, p3, Vector3.Up, Vector3.Right, waterCol );
        }

        if ( vertices.Count == 0 ) return null;

        var mesh = new Mesh( GetVertexColorMaterial() );
        mesh.CreateVertexBuffer( vertices.Count, vertices );
        mesh.CreateIndexBuffer( indices.Count, indices );
        mesh.Bounds = new BBox( mins, maxs );
        return Model.Builder.AddMesh( mesh ).Create();
    }
}
