using System;

namespace BoatyFight.Sim;

/// <summary>
/// Pure C# M1 helpers for voxel cell picking, projectile/ray damage, hull breach checks,
/// and deterministic deck support resolution (no engine dependency).
/// </summary>
public static class GridQueries
{
    public static Vec3 WorldToLocal( in BodyPose pose, in Vec3 worldPos ) =>
        pose.Rotation.RotateInverse( worldPos - pose.Position );

    public static Vec3 LocalToWorld( in BodyPose pose, in Vec3 localPos ) =>
        pose.Position + pose.Rotation.Rotate( localPos );

    /// <summary>
    /// Converts a ship-local point (meters) into voxel cell coordinates.
    /// </summary>
    public static bool LocalToCell( in Vec3 localPos, out int x, out int y, out int z )
    {
        float a = SimConstants.CellSize;
        x = (int)MathF.Floor( localPos.X / a + SimConstants.GridX * 0.5f );
        y = (int)MathF.Floor( localPos.Y / a + SimConstants.GridY * 0.5f );
        z = (int)MathF.Floor( localPos.Z / a );
        return SimConstants.InBounds( x, y, z );
    }

    public static int FindNearestHoldableCell( ShipGrid grid, in Vec3 localPos )
    {
        if ( LocalToCell( in localPos, out int x, out int y, out int z ) )
        {
            int idx = SimConstants.CellIndex( x, y, z );
            if ( grid.Holdable[idx] != 0 ) return idx;

            // Search immediate 3x3x3 neighborhood (e.g., player feet resting on hull top face).
            int best = -1;
            float bestDistSq = float.MaxValue;
            for ( int dz = -1; dz <= 1; dz++ )
            for ( int dy = -1; dy <= 1; dy++ )
            for ( int dx = -1; dx <= 1; dx++ )
            {
                int nx = x + dx, ny = y + dy, nz = z + dz;
                if ( !SimConstants.InBounds( nx, ny, nz ) ) continue;
                int nIdx = SimConstants.CellIndex( nx, ny, nz );
                if ( grid.Holdable[nIdx] == 0 ) continue;
                float dSq = (ShipGrid.CellCenterLocal( nx, ny, nz ) - localPos).LengthSq;
                if ( dSq < bestDistSq ) { bestDistSq = dSq; best = nIdx; }
            }
            if ( best >= 0 ) return best;
        }

        // Fallback: closest holdable cell anywhere on ship.
        int fallback = -1;
        float minSq = float.MaxValue;
        for ( int i = 0; i < ShipGrid.CellCount; i++ )
        {
            if ( grid.Holdable[i] == 0 ) continue;
            float dSq = (ShipGrid.CellCenterLocal( i ) - localPos).LengthSq;
            if ( dSq < minSq ) { minSq = dSq; fallback = i; }
        }
        return fallback;
    }

    /// <summary>
    /// Fixed-step DDA-like raymarch in ship-local space against solid cells.
    /// Returns true on first solid cell hit, along with cell index and world hit position.
    /// </summary>
    public static bool RaycastSolid(
        ShipGrid grid,
        in BodyPose pose,
        in Vec3 worldOrigin,
        in Vec3 worldDir,
        float maxDist,
        out int hitCellIdx,
        out Vec3 hitWorldPos )
    {
        hitCellIdx = -1;
        hitWorldPos = Vec3.Zero;

        Vec3 orig = WorldToLocal( in pose, in worldOrigin );
        Vec3 dir = pose.Rotation.RotateInverse( worldDir ).Normalized();
        float step = SimConstants.CellSize * 0.25f;
        int steps = (int)MathF.Ceiling( maxDist / step );

        for ( int s = 0; s <= steps; s++ )
        {
            float d = s * step;
            Vec3 p = orig + dir * d;
            if ( !LocalToCell( in p, out int x, out int y, out int z ) ) continue;
            int idx = SimConstants.CellIndex( x, y, z );
            if ( grid.Type[idx] != CellType.Empty )
            {
                hitCellIdx = idx;
                hitWorldPos = LocalToWorld( in pose, in p );
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Applies radial blast damage to a ship's solid cells and prunes disconnected blocks.
    /// Returns true if the ship core was destroyed (sunk).
    /// </summary>
    public static bool ApplyExplosionDamage(
        ShipGrid grid,
        in Vec3 localCenter,
        float radiusMeters,
        ushort maxDamage,
        out int breachedCells,
        out int detachedCells )
    {
        breachedCells = 0;
        detachedCells = 0;
        float rSq = radiusMeters * radiusMeters;

        for ( int i = 0; i < ShipGrid.CellCount; i++ )
        {
            CellType t = grid.Type[i];
            if ( t == CellType.Empty ) continue;

            Vec3 c = ShipGrid.CellCenterLocal( i );
            float dSq = (c - localCenter).LengthSq;
            if ( dSq > rSq ) continue;

            float falloff = 1.0f - MathF.Sqrt( dSq ) / MathF.Max( radiusMeters, 1e-4f );
            ushort dmg = (ushort)MathF.Max( 1f, MathF.Round( maxDamage * (0.35f + 0.65f * falloff) ) );

            if ( grid.Hp[i] <= dmg )
            {
                bool wasCore = t == CellType.Core;
                grid.Type[i] = CellType.Empty;
                grid.Hp[i] = 0;
                grid.MaxHp[i] = 0;
                // Keep outer shell slot open as breach (Holdable=0 so sea boundary acts as head source).
                if ( grid.Water[i] > 0.0 )
                {
                    grid.Ledger.LostWithDetached += grid.Water[i];
                    grid.Water[i] = 0.0;
                }
                breachedCells++;
                if ( wasCore )
                {
                    grid.RebuildTopology( bumpRev: true );
                    return true;
                }
            }
            else
            {
                grid.Hp[i] = (ushort)(grid.Hp[i] - dmg);
            }
        }

        if ( breachedCells > 0 )
        {
            int d = grid.PruneDisconnectedToCore();
            if ( d < 0 )
            {
                grid.RebuildTopology( bumpRev: true );
                return true;
            }
            detachedCells = d;
            grid.RebuildTopology( bumpRev: true );
        }
        return false;
    }

    /// <summary>
    /// Computes velocity of a rigid body at a world-space point: v_com + omega x (p - com_world).
    /// </summary>
    public static Vec3 GetPointVelocity( in BodyState body, in Vec3 worldPoint )
    {
        Vec3 worldCom = LocalToWorld( in body.Pose, in body.LocalCom );
        return body.Velocity + Vec3.Cross( body.AngularVelocity, worldPoint - worldCom );
    }

    /// <summary>
    /// Checks whether a world-space player foot stands on a solid cell top face of a ship.
    /// Enforces up-dot &gt;= 0.65 (astra6.3 section 1) and returns cell top height.
    /// </summary>
    public static bool TryFindDeckSupport(
        ShipGrid grid,
        in BodyPose pose,
        in Vec3 worldFoot,
        out ushort supportCellIdx,
        out Vec3 localFootOut,
        out float localDeckTopZ )
    {
        supportCellIdx = 0;
        localFootOut = Vec3.Zero;
        localDeckTopZ = 0f;

        Vec3 upWorld = pose.Rotation.Rotate( Vec3.UnitZ );
        if ( Vec3.Dot( upWorld, Vec3.UnitZ ) < 0.65f ) return false;

        Vec3 lp = WorldToLocal( in pose, in worldFoot );
        float a = SimConstants.CellSize;
        int x = (int)MathF.Floor( lp.X / a + SimConstants.GridX * 0.5f );
        int y = (int)MathF.Floor( lp.Y / a + SimConstants.GridY * 0.5f );
        if ( (uint)x >= SimConstants.GridX || (uint)y >= SimConstants.GridY ) return false;

        // Scan downward from foot cell for the highest solid cell whose top is within snap tolerance.
        int startZ = Math.Min( SimConstants.GridZ - 1, (int)MathF.Floor( (lp.Z + 0.25f) / a ) );
        for ( int z = startZ; z >= 0; z-- )
        {
            int idx = SimConstants.CellIndex( x, y, z );
            if ( grid.Type[idx] == CellType.Empty ) continue;
            float topZ = (z + 1) * a;
            float dz = lp.Z - topZ;
            if ( dz >= -0.25f && dz <= 0.35f )
            {
                supportCellIdx = (ushort)idx;
                localDeckTopZ = topZ;
                localFootOut = new Vec3( lp.X, lp.Y, topZ );
                return true;
            }
            break;
        }
        return false;
    }

    /// <summary>
    /// Evaluates if a ship should be declared sunk (core destroyed, capsized beyond 115 deg,
    /// or deck deeply submerged).
    /// </summary>
    public static bool IsShipSunk( ShipGrid grid, in BodyState body, float seaHeight )
    {
        if ( grid.CoreIndex < 0 || grid.Type[grid.CoreIndex] != CellType.Core )
            return true;

        Vec3 upWorld = body.Pose.Rotation.Rotate( Vec3.UnitZ );
        if ( upWorld.Z < -0.42f && body.Pose.Position.Z < seaHeight - 0.5f )
            return true;

        if ( body.Pose.Position.Z < seaHeight - 2.6f )
            return true;

        return false;
    }
}
