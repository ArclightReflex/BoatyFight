using System;

namespace BoatyFight.Sim;

/// <summary>
/// Per-ship SoA voxel grid (fixed 24x12x6 = 1728 addresses).
/// Strictly separates solid occupancy, holdable water volume, and exterior hull displacement envelope.
/// Zero heap allocations after construction.
/// </summary>
public sealed class ShipGrid
{
    public const int CellCount = SimConstants.CellCount;

    public ShipKey Key;
    public uint TopologyRev = 1;

    // SoA cell arrays (length 1728).
    public readonly CellType[] Type = new CellType[CellCount];
    public readonly ushort[] Hp = new ushort[CellCount];
    public readonly ushort[] MaxHp = new ushort[CellCount];
    public readonly CellFaceFlags[] OpenFaces = new CellFaceFlags[CellCount];
    public readonly byte[] Holdable = new byte[CellCount];       // 1 = interior cell that can hold CA water
    public readonly byte[] Displacement = new byte[CellCount];   // 1 = hull envelope cell contributing buoyancy volume
    public readonly byte[] BreachMask = new byte[CellCount];     // bitmask of CellFaceFlags exposed to outside sea
    public readonly byte[] Connected = new byte[CellCount];      // 1 = connected to core
    public readonly byte[] WaterTankFlag = new byte[CellCount];  // 1 = sealed/buoyancy volume or tank

    // Double-buffered water volume in [0, 1.5] cell units (1.0 = 0.125 m^3 = 125 kg).
    // Stored in double for internal CA ledger precision & exact pairwise conservation across 10^5 steps;
    // quantized to 4-bit nibbles for network frames.
    public double[] Water = new double[CellCount];
    public double[] WaterScratch = new double[CellCount];

    // Pre-allocated CA edge buffers (zero GC per step).
    internal readonly double[] CandidateOut = new double[CellCount];
    internal readonly double[] CandidateIn = new double[CellCount];
    internal readonly double[] SeaExchange = new double[CellCount]; // + inflow from sea, - outflow to sea

    // Cached dry mass & center of mass.
    public int SolidCount { get; private set; }
    public int CoreIndex { get; private set; } = -1;
    public float DryMass { get; private set; }
    public Vec3 DryMassMoment { get; private set; } // sum(m_i * r_i)
    public Vec3 DryInertiaDiag { get; private set; }

    /// <summary>
    /// Aggregates Displacement cells into up to 24 spatial clusters (4x3x2 = 24 macro cells).
    /// Stores each cluster's actual vertical span [LocalMinZ..LocalMaxZ] so submergence maps accurately to cell heights.
    /// Keeps 30 Hz buoyancy sampling to &lt;= 384 WaveSample calls/tick across 16 ships.
    /// </summary>
    public struct BuoyancyCluster
    {
        public Vec3 LocalCenter;
        public float Volume; // m^3
        public float LocalMinZ;
        public float LocalMaxZ;
    }

    public readonly BuoyancyCluster[] Clusters = new BuoyancyCluster[SimConstants.MaxBuoyancyClusters];
    public int ClusterCount { get; private set; }
    public float TotalDisplacementVolume { get; private set; }

    // Pre-allocated BFS buffers (version stamp avoids Array.Clear).
    private readonly int[] _bfsQueue = new int[CellCount];
    private readonly int[] _visitStamp = new int[CellCount];
    private int _stamp = 1;

    // Coarse 4x4x4 blocks: 6 x 3 x 2 = 36 blocks.
    public const int BlockSize = 4;
    public const int BlockX = SimConstants.GridX / BlockSize; // 6
    public const int BlockY = SimConstants.GridY / BlockSize; // 3
    public const int BlockZ = (SimConstants.GridZ + BlockSize - 1) / BlockSize; // 2
    public const int BlockCount = BlockX * BlockY * BlockZ; // 36

    public struct CoarseBox
    {
        public Vec3 LocalMin;
        public Vec3 LocalMax;
    }

    public readonly CoarseBox[] CoarseBoxes = new CoarseBox[SimConstants.MaxCoarseBoxesPerShip];
    public int CoarseBoxCount { get; private set; }

    public WaterLedger Ledger;

    public static Vec3 CellCenterLocal( int x, int y, int z )
    {
        float a = SimConstants.CellSize;
        // Center grid around (0, 0, 0) in X/Y; Z=0 at hull bottom.
        return new Vec3(
            (x - SimConstants.GridX * 0.5f + 0.5f) * a,
            (y - SimConstants.GridY * 0.5f + 0.5f) * a,
            (z + 0.5f) * a );
    }

    public static Vec3 CellCenterLocal( int idx )
    {
        SimConstants.IndexToCoord( idx, out int x, out int y, out int z );
        return CellCenterLocal( x, y, z );
    }

    public static float MaterialMass( CellType t ) => t switch
    {
        CellType.Hull => 40f,      // wood/composite hull panel (~11 t on 8x3x2m box -> ~0.46 m dry draft)
        CellType.Bulkhead => 50f,  // reinforced watertight divider
        CellType.Foam => 10f,      // sealed buoyancy foam
        CellType.Scupper => 24f,   // drainage hull piece
        CellType.Cannon => 240f,   // heavy fixed blind-fire cannon
        CellType.AmmoRack => 80f,  // shell rack
        CellType.Core => 120f,     // ship core
        CellType.WaterTank => 60f, // pressurized tank
        _ => 0f,
    };

    public static ushort MaterialMaxHp( CellType t ) => t switch
    {
        CellType.Hull => 120,
        CellType.Bulkhead => 180,
        CellType.Foam => 60,
        CellType.Scupper => 90,
        CellType.Cannon => 220,
        CellType.AmmoRack => 100,
        CellType.Core => 250,
        CellType.WaterTank => 140,
        _ => 0,
    };

    public void Clear()
    {
        Array.Clear( Type, 0, CellCount );
        Array.Clear( Hp, 0, CellCount );
        Array.Clear( MaxHp, 0, CellCount );
        Array.Clear( OpenFaces, 0, CellCount );
        Array.Clear( Holdable, 0, CellCount );
        Array.Clear( Displacement, 0, CellCount );
        Array.Clear( BreachMask, 0, CellCount );
        Array.Clear( Connected, 0, CellCount );
        Array.Clear( WaterTankFlag, 0, CellCount );
        Array.Clear( Water, 0, CellCount );
        Array.Clear( WaterScratch, 0, CellCount );
        Ledger.Reset();
        SolidCount = 0;
        CoreIndex = -1;
        DryMass = 0f;
        DryMassMoment = Vec3.Zero;
        DryInertiaDiag = new Vec3( 100f, 100f, 100f );
        ClusterCount = 0;
        TotalDisplacementVolume = 0f;
        CoarseBoxCount = 0;
    }

    public bool TrySetCell( int x, int y, int z, CellType type )
    {
        if ( !SimConstants.InBounds( x, y, z ) ) return false;
        int idx = SimConstants.CellIndex( x, y, z );
        bool wasSolid = Type[idx] != CellType.Empty;
        bool willSolid = type != CellType.Empty;
        if ( !wasSolid && willSolid && SolidCount >= SimConstants.MaxSolidCells )
            return false;

        Type[idx] = type;
        ushort hp = MaterialMaxHp( type );
        MaxHp[idx] = hp;
        Hp[idx] = hp;
        if ( type == CellType.Core ) CoreIndex = idx;

        if ( !wasSolid && willSolid ) SolidCount++;
        else if ( wasSolid && !willSolid ) SolidCount--;
        return true;
    }

    /// <summary>
    /// Marks a cell as interior holdable space (distinct from exterior air and solid hull).
    /// </summary>
    public void SetHoldable( int x, int y, int z, bool canHold, bool displace = true )
    {
        if ( !SimConstants.InBounds( x, y, z ) ) return;
        int idx = SimConstants.CellIndex( x, y, z );
        Holdable[idx] = canHold ? (byte)1 : (byte)0;
        Displacement[idx] = displace ? (byte)1 : (byte)0;
    }

    /// <summary>
    /// Recomputes face openness, exterior breach exposure, buoyancy clusters, dry mass/inertia,
    /// and coarse collision boxes. Call after build/edit/damage topology change.
    /// </summary>
    public void RebuildTopology( bool bumpRev = true )
    {
        if ( bumpRev ) TopologyRev++;

        SolidCount = 0;
        CoreIndex = -1;
        float mass = 0f;
        Vec3 moment = Vec3.Zero;

        for ( int z = 0; z < SimConstants.GridZ; z++ )
        for ( int y = 0; y < SimConstants.GridY; y++ )
        for ( int x = 0; x < SimConstants.GridX; x++ )
        {
            int idx = SimConstants.CellIndex( x, y, z );
            CellType t = Type[idx];
            if ( t != CellType.Empty )
            {
                SolidCount++;
                if ( t == CellType.Core ) CoreIndex = idx;
                float m = MaterialMass( t );
                Vec3 r = CellCenterLocal( x, y, z );
                mass += m;
                moment += r * m;
            }
            else if ( Water[idx] > 0.0 && Holdable[idx] == 0 )
            {
                // Lost water that belonged to a cell no longer holdable gets explicitly accounted.
                Ledger.LostWithDetached += Water[idx];
                Water[idx] = 0.0;
            }
        }

        DryMass = MathF.Max( mass, 1f );
        DryMassMoment = moment;

        // Compute principal axis inertia approximation relative to dry CoM.
        Vec3 com = DryMassMoment / DryMass;
        float ixx = 0f, iyy = 0f, izz = 0f;
        for ( int z = 0; z < SimConstants.GridZ; z++ )
        for ( int y = 0; y < SimConstants.GridY; y++ )
        for ( int x = 0; x < SimConstants.GridX; x++ )
        {
            int idx = SimConstants.CellIndex( x, y, z );
            CellType t = Type[idx];
            if ( t == CellType.Empty ) continue;
            float m = MaterialMass( t );
            Vec3 d = CellCenterLocal( x, y, z ) - com;
            float a2 = SimConstants.CellSize * SimConstants.CellSize / 6f; // box term
            ixx += m * (d.Y * d.Y + d.Z * d.Z + a2);
            iyy += m * (d.X * d.X + d.Z * d.Z + a2);
            izz += m * (d.X * d.X + d.Y * d.Y + a2);
        }
        DryInertiaDiag = new Vec3( MathF.Max( ixx, 50f ), MathF.Max( iyy, 50f ), MathF.Max( izz, 50f ) );

        // Update face openness & breach flags for holdable cells.
        for ( int z = 0; z < SimConstants.GridZ; z++ )
        for ( int y = 0; y < SimConstants.GridY; y++ )
        for ( int x = 0; x < SimConstants.GridX; x++ )
        {
            int idx = SimConstants.CellIndex( x, y, z );
            if ( Holdable[idx] == 0 )
            {
                OpenFaces[idx] = CellFaceFlags.None;
                BreachMask[idx] = 0;
                continue;
            }

            CellFaceFlags open = CellFaceFlags.None;
            byte breach = 0;

            CheckFace( x + 1, y, z, CellFaceFlags.PosX, ref open, ref breach );
            CheckFace( x - 1, y, z, CellFaceFlags.NegX, ref open, ref breach );
            CheckFace( x, y + 1, z, CellFaceFlags.PosY, ref open, ref breach );
            CheckFace( x, y - 1, z, CellFaceFlags.NegY, ref open, ref breach );
            CheckFace( x, y, z + 1, CellFaceFlags.PosZ, ref open, ref breach );
            CheckFace( x, y, z - 1, CellFaceFlags.NegZ, ref open, ref breach );

            OpenFaces[idx] = open;
            BreachMask[idx] = breach;
        }

        RebuildClusters();
        RebuildCoarseBoxes();
    }

    private void CheckFace( int nx, int ny, int nz, CellFaceFlags flag, ref CellFaceFlags open, ref byte breach )
    {
        if ( !SimConstants.InBounds( nx, ny, nz ) )
        {
            // Grid exterior boundary counts as open to sea.
            breach |= (byte)flag;
            return;
        }

        int nIdx = SimConstants.CellIndex( nx, ny, nz );
        if ( Type[nIdx] != CellType.Empty )
        {
            // Solid wall seals this face unless it is a scupper (one-way/drain port handled as open).
            if ( Type[nIdx] == CellType.Scupper )
                breach |= (byte)flag;
            return;
        }

        if ( Holdable[nIdx] != 0 )
        {
            open |= flag;
        }
        else
        {
            // Neighbor is exterior air/sea (hull breached or open deck top).
            breach |= (byte)flag;
        }
    }

    /// <summary>
    /// Aggregates Displacement cells into up to 24 spatial clusters (4x3x2 = 24 macro cells).
    /// Keeps 30 Hz buoyancy sampling to &lt;= 384 WaveSample calls/tick across 16 ships.
    /// </summary>
    private void RebuildClusters()
    {
        ClusterCount = 0;
        TotalDisplacementVolume = 0f;

        // 4 bins along X (6 cells each), 3 bins along Y (4 cells each), 2 bins along Z (3 cells each) = 24 clusters.
        for ( int bz = 0; bz < 2; bz++ )
        for ( int by = 0; by < 3; by++ )
        for ( int bx = 0; bx < 4; bx++ )
        {
            int x0 = bx * 6, x1 = x0 + 6;
            int y0 = by * 4, y1 = y0 + 4;
            int z0 = bz * 3, z1 = z0 + 3;

            int count = 0;
            Vec3 sum = Vec3.Zero;
            float minZ = float.MaxValue;
            float maxZ = float.MinValue;
            float halfA = 0.5f * SimConstants.CellSize;
            for ( int z = z0; z < z1; z++ )
            for ( int y = y0; y < y1; y++ )
            for ( int x = x0; x < x1; x++ )
            {
                int idx = SimConstants.CellIndex( x, y, z );
                if ( Displacement[idx] == 0 && Type[idx] != CellType.Foam ) continue;
                Vec3 c = CellCenterLocal( x, y, z );
                sum += c;
                if ( c.Z - halfA < minZ ) minZ = c.Z - halfA;
                if ( c.Z + halfA > maxZ ) maxZ = c.Z + halfA;
                count++;
            }

            if ( count > 0 )
            {
                float vol = count * SimConstants.CellVolume;
                Clusters[ClusterCount++] = new BuoyancyCluster
                {
                    LocalCenter = sum / count,
                    Volume = vol,
                    LocalMinZ = minZ,
                    LocalMaxZ = maxZ,
                };
                TotalDisplacementVolume += vol;
            }
        }
    }

    private void RebuildCoarseBoxes()
    {
        CoarseBoxCount = 0;
        float a = SimConstants.CellSize;
        for ( int bz = 0; bz < BlockZ; bz++ )
        for ( int by = 0; by < BlockY; by++ )
        for ( int bx = 0; bx < BlockX; bx++ )
        {
            int x0 = bx * BlockSize, x1 = Math.Min( x0 + BlockSize, SimConstants.GridX );
            int y0 = by * BlockSize, y1 = Math.Min( y0 + BlockSize, SimConstants.GridY );
            int z0 = bz * BlockSize, z1 = Math.Min( z0 + BlockSize, SimConstants.GridZ );

            int minX = 99, minY = 99, minZ = 99;
            int maxX = -1, maxY = -1, maxZ = -1;
            for ( int z = z0; z < z1; z++ )
            for ( int y = y0; y < y1; y++ )
            for ( int x = x0; x < x1; x++ )
            {
                if ( Type[SimConstants.CellIndex( x, y, z )] == CellType.Empty ) continue;
                if ( x < minX ) minX = x;
                if ( y < minY ) minY = y;
                if ( z < minZ ) minZ = z;
                if ( x > maxX ) maxX = x;
                if ( y > maxY ) maxY = y;
                if ( z > maxZ ) maxZ = z;
            }

            if ( maxX >= 0 && CoarseBoxCount < SimConstants.MaxCoarseBoxesPerShip )
            {
                CoarseBoxes[CoarseBoxCount++] = new CoarseBox
                {
                    LocalMin = new Vec3( (minX - SimConstants.GridX * 0.5f) * a, (minY - SimConstants.GridY * 0.5f) * a, minZ * a ),
                    LocalMax = new Vec3( (maxX + 1 - SimConstants.GridX * 0.5f) * a, (maxY + 1 - SimConstants.GridY * 0.5f) * a, (maxZ + 1) * a ),
                };
            }
        }
    }

    /// <summary>
    /// Runs zero-GC BFS from the ship core. Returns count of detached solid cells removed.
    /// If Core is destroyed or missing, returns -1 (ship sunk).
    /// </summary>
    public int PruneDisconnectedToCore()
    {
        if ( CoreIndex < 0 || Type[CoreIndex] != CellType.Core )
            return -1;

        _stamp++;
        if ( _stamp == int.MaxValue ) { Array.Clear( _visitStamp, 0, CellCount ); _stamp = 1; }
        Array.Clear( Connected, 0, CellCount );

        int head = 0, tail = 0;
        _bfsQueue[tail++] = CoreIndex;
        _visitStamp[CoreIndex] = _stamp;
        Connected[CoreIndex] = 1;

        while ( head < tail )
        {
            int idx = _bfsQueue[head++];
            SimConstants.IndexToCoord( idx, out int x, out int y, out int z );
            EnqueueIfSolid( x + 1, y, z, ref tail );
            EnqueueIfSolid( x - 1, y, z, ref tail );
            EnqueueIfSolid( x, y + 1, z, ref tail );
            EnqueueIfSolid( x, y - 1, z, ref tail );
            EnqueueIfSolid( x, y, z + 1, ref tail );
            EnqueueIfSolid( x, y, z - 1, ref tail );
        }

        int detached = 0;
        for ( int i = 0; i < CellCount; i++ )
        {
            if ( Type[i] != CellType.Empty && Connected[i] == 0 )
            {
                Type[i] = CellType.Empty;
                Hp[i] = 0;
                MaxHp[i] = 0;
                if ( Displacement[i] != 0 ) Displacement[i] = 0;
                if ( Water[i] > 0f )
                {
                    Ledger.LostWithDetached += Water[i];
                    Water[i] = 0f;
                }
                detached++;
            }
        }

        if ( detached > 0 ) RebuildTopology( bumpRev: true );
        return detached;
    }

    private void EnqueueIfSolid( int x, int y, int z, ref int tail )
    {
        if ( !SimConstants.InBounds( x, y, z ) ) return;
        int n = SimConstants.CellIndex( x, y, z );
        if ( _visitStamp[n] == _stamp ) return;
        if ( Type[n] == CellType.Empty ) return;
        _visitStamp[n] = _stamp;
        Connected[n] = 1;
        _bfsQueue[tail++] = n;
    }

    public double SumWaterVolume()
    {
        double sum = 0.0;
        for ( int i = 0; i < CellCount; i++ ) sum += Water[i];
        return sum;
    }

    /// <summary>
    /// Adds water to a holdable cell, tracking ledger overflow. Returns actually added amount.
    /// </summary>
    public float AddWaterToCell( int idx, float amount, bool isOvertop )
    {
        if ( amount <= 0f || (uint)idx >= CellCount || Holdable[idx] == 0 ) return 0f;
        double room = SimConstants.MaxWaterPerCell - Water[idx];
        if ( room <= 0.0 ) return 0f;
        double add = Math.Min( amount, room );
        Water[idx] += add;
        if ( isOvertop ) Ledger.OvertopAdded += add;
        else Ledger.SpillBurst += add;
        return (float)add;
    }

    /// <summary>
    /// Draws water from a holdable cell into a player's water cannon tank.
    /// </summary>
    public float PumpWaterFromCell( int idx, float requested )
    {
        if ( requested <= 0f || (uint)idx >= CellCount || Holdable[idx] == 0 ) return 0f;
        double take = Math.Min( requested, Water[idx] );
        if ( take <= 0.0 ) return 0f;
        Water[idx] -= take;
        Ledger.PumpToTank += take;
        return (float)take;
    }

    /// <summary>
    /// Builds a standard watertight box boat (for M0 3-curve test, benchmarks, and probes).
    /// Outer hull: X in [4..19] (16 cells = 8 m), Y in [3..8] (6 cells = 3 m), Z in [0..3] (4 cells = 2 m).
    /// Interior cavity: X in [5..18], Y in [4..7], Z in [1..2] (open top optional).
    /// </summary>
    public void BuildBoxBoat( bool openTop, bool addCenterBulkhead )
    {
        Clear();
        int x0 = 4, x1 = 19;
        int y0 = 3, y1 = 8;
        int z0 = 0, z1 = 3;

        for ( int z = z0; z <= z1; z++ )
        for ( int y = y0; y <= y1; y++ )
        for ( int x = x0; x <= x1; x++ )
        {
            bool isBottom = z == z0;
            bool isTop = z == z1;
            bool isWall = x == x0 || x == x1 || y == y0 || y == y1;

            // Note: do NOT set breached/missing outer shell to non-solid without marking interior;
            // exterior air stays Holdable=0, while hull wall Removal clears Type[idx].
            if ( isBottom || isWall )
            {
                TrySetCell( x, y, z, CellType.Hull );
                // Outer hull shell counts toward displacement envelope, but solids don't hold water.
                SetHoldable( x, y, z, canHold: false, displace: true );
            }
            else if ( isTop )
            {
                if ( !openTop )
                {
                    TrySetCell( x, y, z, CellType.Hull );
                    SetHoldable( x, y, z, canHold: false, displace: true );
                }
                else
                {
                    SetHoldable( x, y, z, canHold: true, displace: true );
                }
            }
            else
            {
                // Interior cavity: holds CA water and displaces water while enclosed in hull envelope.
                if ( addCenterBulkhead && x == 11 && z == 1 )
                {
                    TrySetCell( x, y, z, CellType.Bulkhead );
                    SetHoldable( x, y, z, canHold: false, displace: true );
                }
                else
                {
                    SetHoldable( x, y, z, canHold: true, displace: true );
                }
            }
        }

        // Place core near center of keel floor.
        TrySetCell( 11, 5, 1, CellType.Core );
        SetHoldable( 11, 5, 1, canHold: false, displace: true );

        RebuildTopology( bumpRev: false );
    }

    /// <summary>
    /// Builds a playable M1 combat skiff: open-top deck with raised bow, central bulkhead,
    /// core block, one fixed blind-fire cannon mount, and an ammo rack holding oversized shells.
    /// Hull footprint: X in [3..20] (9 m), Y in [3..8] (3 m), Z in [0..3] (2 m).
    /// </summary>
    public void BuildCombatSkiff()
    {
        Clear();
        int x0 = 3, x1 = 20;
        int y0 = 3, y1 = 8;
        int z0 = 0, z1 = 2;

        for ( int z = z0; z <= z1; z++ )
        for ( int y = y0; y <= y1; y++ )
        for ( int x = x0; x <= x1; x++ )
        {
            bool isBottom = z == z0;
            bool isWall = x == x0 || x == x1 || y == y0 || y == y1;
            if ( isBottom || isWall )
            {
                TrySetCell( x, y, z, CellType.Hull );
                SetHoldable( x, y, z, canHold: false, displace: true );
            }
            else
            {
                SetHoldable( x, y, z, canHold: true, displace: true );
            }
        }

        // Raised bow wave-breaker (z=3 at front X=19..20)
        for ( int y = y0; y <= y1; y++ )
        {
            TrySetCell( x1, y, 3, CellType.Hull );
            SetHoldable( x1, y, 3, canHold: false, displace: false );
        }

        // Mid-ship watertight bulkhead divider (low enough to step over or climb)
        for ( int y = y0 + 1; y <= y1 - 1; y++ )
        {
            TrySetCell( 11, y, 1, CellType.Bulkhead );
            SetHoldable( 11, y, 1, canHold: false, displace: true );
        }

        // Walkable forward/aft deck planks on z=1 (leaving side bilge channels exposed to flooding!)
        for ( int x = 5; x <= 18; x++ )
        {
            if ( x == 11 ) continue;
            TrySetCell( x, 5, 1, CellType.Hull );
            SetHoldable( x, 5, 1, canHold: false, displace: true );
            TrySetCell( x, 6, 1, CellType.Hull );
            SetHoldable( x, 6, 1, canHold: false, displace: true );
        }

        // Ship core (stern-center, protected by bulkhead)
        TrySetCell( 6, 5, 1, CellType.Core );
        SetHoldable( 6, 5, 1, canHold: false, displace: true );

        // Sealed buoyancy foam pods inside port/starboard bow to keep the skiff lively on waves
        TrySetCell( 18, 4, 1, CellType.Foam );
        SetHoldable( 18, 4, 1, canHold: false, displace: true );
        TrySetCell( 18, 7, 1, CellType.Foam );
        SetHoldable( 18, 7, 1, canHold: false, displace: true );
        TrySetCell( 4, 4, 1, CellType.Foam );
        SetHoldable( 4, 4, 1, canHold: false, displace: true );
        TrySetCell( 4, 7, 1, CellType.Foam );
        SetHoldable( 4, 7, 1, canHold: false, displace: true );

        // Fixed heavy cannon mounted forward (z=2 centerline so barrel clears bow)
        TrySetCell( 15, 5, 2, CellType.Cannon );
        SetHoldable( 15, 5, 2, canHold: false, displace: false );

        // Ammo rack aft (forces player to carry oversized shells forward to load!)
        TrySetCell( 8, 6, 2, CellType.AmmoRack );
        SetHoldable( 8, 6, 2, canHold: false, displace: false );

        RebuildTopology( bumpRev: false );
    }

    /// <summary>
    /// Computes combined dry + water mass and local CoM (in meters relative to ship origin).
    /// </summary>
    public void ComputeMassAndCom( out float totalMass, out Vec3 localCom )
    {
        float m = DryMass;
        Vec3 moment = DryMassMoment;
        float wMassPerUnit = SimConstants.WaterMassPerFullCell;

        for ( int i = 0; i < CellCount; i++ )
        {
            double w = Water[i];
            if ( w <= 1e-6 ) continue;
            float wm = (float)(w * wMassPerUnit);
            m += wm;
            moment += CellCenterLocal( i ) * wm;
        }

        totalMass = MathF.Max( m, 1f );
        localCom = moment / totalMass;
    }
}
