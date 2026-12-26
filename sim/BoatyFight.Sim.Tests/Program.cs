using System;
using System.Diagnostics;
using BoatyFight.Sim;

namespace BoatyFight.Sim.Tests;

internal static class Program
{
    private static int _passed;
    private static int _failed;

    private static int Main()
    {
        Console.WriteLine( "=== BoatyFight.Sim M0 Verification Suite ===" );

        Run( "1. Gerstner 3-band steepness & inverse XY accuracy", TestGerstnerWave );
        Run( "2. CA sealed random tilt 100,000 steps conservation (<=1e-6)", TestCaSealedConservation );
        Run( "3. CA breach, pump, burst spill & ledger conservation", TestCaOpenBreachAndPump );
        Run( "4. Box boat 3-curve closure (dry draft / breached / pumped)", TestBoxBoatThreeCurves );
        Run( "5. Same-root water gun full impulse+torque cancellation", TestWaterGunSameRoot );
        Run( "6. Handheld water gun charge & harmless burst (炸膛)", TestWaterGunBurst );
        Run( "7. Fixed cannon shell load & high-gravity blind-fire arc", TestFixedCannon );
        Run( "8. WaterFrame 880-byte roundtrip codec (<=0.05 cell err)", TestWaterFrameCodec );
        Run( "9. Core BFS disconnect pruning (zero-GC)", TestBfsPruning );
        Run( "10. 16-ship 30 Hz full-grid benchmark & Zero-GC check", Test16ShipBenchmark );
        Run( "11. M1 combat skiff deck support, raycast breach & sink", TestM1CombatSkiff );

        Console.WriteLine( $"\nSummary: {_passed} passed, {_failed} failed." );
        return _failed == 0 ? 0 : 1;
    }

    private static void Run( string name, Action test )
    {
        try
        {
            test();
            _passed++;
            Console.WriteLine( $"[PASS] {name}" );
        }
        catch ( Exception ex )
        {
            _failed++;
            Console.WriteLine( $"[FAIL] {name}: {ex.Message}" );
        }
    }

    private static void Assert( bool cond, string msg )
    {
        if ( !cond ) throw new InvalidOperationException( msg );
    }

    private static void TestGerstnerWave()
    {
        var wave = GerstnerWaveField.CreatePreset( SeaState.Storm, 12345u );
        Assert( wave.TotalSteepness <= 0.35001f, $"Steepness {wave.TotalSteepness} > 0.35" );

        float maxErr = 0f;
        for ( int i = 0; i < 64; i++ )
        {
            float rx = -20f + i * 0.7f;
            float ry = -15f + (i % 13) * 2.5f;
            float t = i * 0.25f;
            Vec3 restPt = wave.EvaluateRestPoint( rx, ry, t );
            WaveSample sampled = wave.SampleXY( restPt.X, restPt.Y, t );
            float err = MathF.Abs( sampled.Height - restPt.Z );
            if ( err > maxErr ) maxErr = err;
        }
        Console.WriteLine( $"       max rest-vs-inverse height err = {maxErr * 100f:F3} cm (limit 2.0 cm)" );
        Assert( maxErr <= 0.02f, $"Inverse height error too high: {maxErr:F4} m" );
    }

    private static void TestCaSealedConservation()
    {
        var grid = new ShipGrid { Key = ShipKey.Create( 0, 1 ) };
        grid.BuildBoxBoat( openTop: false, addCenterBulkhead: true );
        var wave = GerstnerWaveField.CreateFlat();

        // Seed water inside sealed hold (including overpressured cells w = 1.4).
        double initial = 0.0;
        var rng = new Random( 42 );
        for ( int i = 0; i < ShipGrid.CellCount; i++ )
        {
            if ( grid.Holdable[i] == 0 ) continue;
            float w = rng.NextDouble() < 0.35 ? (float)(rng.NextDouble() * 1.45) : 0f;
            grid.Water[i] = w;
            initial += w;
        }

        // Run 100,000 substeps with random roll/pitch tilts.
        for ( int step = 0; step < 100_000; step++ )
        {
            float roll = (float)((rng.NextDouble() - 0.5) * 1.4);
            float pitch = (float)((rng.NextDouble() - 0.5) * 0.8);
            var pose = new BodyPose
            {
                Position = new Vec3( 0f, 0f, 10f ), // high above sea so sealed test isolates internal CA
                Rotation = Quat.FromEulerRad( roll, pitch, 0f ),
            };
            CaFloodSolver.Step( grid, in pose, wave, (uint)step, SimConstants.CaKDefault );
        }

        double final = 0.0;
        for ( int i = 0; i < ShipGrid.CellCount; i++ )
        {
            double w = grid.Water[i];
            Assert( !double.IsNaN( w ) && !double.IsInfinity( w ), $"NaN/Inf at cell {i}" );
            Assert( w >= -1e-10 && w <= SimConstants.MaxWaterPerCell + 1e-9, $"Out-of-bounds water {w} at {i}" );
            final += w;
        }

        double relErr = Math.Abs( final - initial ) / Math.Max( initial, 1.0 );
        Console.WriteLine( $"       init={initial:F6}, final={final:F6}, relErr={relErr:E3} (limit 1e-6)" );
        Assert( relErr <= 1e-6, $"Conservation violated: relErr={relErr}" );
    }

    private static void TestCaOpenBreachAndPump()
    {
        var grid = new ShipGrid { Key = ShipKey.Create( 1, 1 ) };
        grid.BuildBoxBoat( openTop: false, addCenterBulkhead: false );

        // Punch a hull breach below waterline.
        grid.TrySetCell( 8, 3, 1, CellType.Empty );
        grid.RebuildTopology( bumpRev: true );

        var wave = GerstnerWaveField.CreateFlat();
        var pose = new BodyPose { Position = new Vec3( 0f, 0f, -0.8f ), Rotation = Quat.Identity };

        double initial = grid.SumWaterVolume();
        for ( int step = 0; step < 120; step++ )
        {
            CaFloodSolver.Step( grid, in pose, wave, (uint)step, SimConstants.CaKDefault );
            if ( step % 15 == 0 )
                grid.PumpWaterFromCell( SimConstants.CellIndex( 8, 4, 1 ), 0.10f );
            if ( step == 40 )
                grid.AddWaterToCell( SimConstants.CellIndex( 12, 5, 1 ), 0.35f, isOvertop: false );
        }

        double final = grid.SumWaterVolume();
        double expected = initial + grid.Ledger.ExpectedDelta;
        double err = Math.Abs( final - expected ) / Math.Max( Math.Abs( final ), 1.0 );
        Console.WriteLine( $"       inflow={grid.Ledger.SeaInflow:F3}, pumped={grid.Ledger.PumpToTank:F3}, burst={grid.Ledger.SpillBurst:F3}, relErr={err:E3}" );
        Assert( grid.Ledger.SeaInflow > 1.0, "Breach should admit substantial seawater." );
        Assert( err <= 1e-6, $"Ledger mismatch: final={final}, expected={expected}, relErr={err}" );
    }

    private static void TestBoxBoatThreeCurves()
    {
        var wave = GerstnerWaveField.CreateFlat();
        var grid = new ShipGrid { Key = ShipKey.Create( 2, 1 ) };
        grid.BuildBoxBoat( openTop: false, addCenterBulkhead: false );
        grid.ComputeMassAndCom( out float m0, out Vec3 c0 );

        var body = new BodyState
        {
            Pose = new BodyPose { Position = new Vec3( 0f, 0f, -0.4f ), Rotation = Quat.Identity },
            Mass = m0,
            LocalCom = c0,
            LocalCob = c0,
            InertiaDiagonal = grid.DryInertiaDiag,
        };

        // Curve 1: Dry watertight box settles at positive draft.
        bool sub = false;
        for ( int t = 0; t < 300; t++ )
        {
            var f = BuoyancySolver.Compute( grid, ref body, wave, (uint)t, SimConstants.FixedDt, sub );
            sub = f.WasSubmerged;
            BuoyancySolver.IntegrateHeadless( ref body, in f, SimConstants.FixedDt );
        }
        float dryZ = body.Pose.Position.Z;
        Assert( dryZ > -1.8f && dryZ < 0.2f, $"Dry box draft unreasonable: z={dryZ:F3}" );

        // Put symmetric ballast along centerline (y=5..6) so side breaches at y=3 and y=8 open directly into empty hold.
        for ( int x = 6; x <= 17; x++ )
        {
            grid.TrySetCell( x, 5, 1, CellType.Cannon );
            grid.SetHoldable( x, 5, 1, canHold: false, displace: true );
            grid.TrySetCell( x, 6, 1, CellType.Cannon );
            grid.SetHoldable( x, 6, 1, canHold: false, displace: true );
        }
        grid.TrySetCell( 11, 5, 1, CellType.Core );
        grid.SetHoldable( 11, 5, 1, canHold: false, displace: true );

        grid.TrySetCell( 10, 3, 1, CellType.Empty );
        grid.TrySetCell( 11, 3, 1, CellType.Empty );
        grid.TrySetCell( 10, 8, 1, CellType.Empty );
        grid.TrySetCell( 11, 8, 1, CellType.Empty );
        grid.RebuildTopology( bumpRev: true );
        for ( int t = 300; t < 450; t++ )
        {
            var f = BuoyancySolver.Compute( grid, ref body, wave, (uint)t, SimConstants.FixedDt, sub );
            sub = f.WasSubmerged;
            BuoyancySolver.IntegrateHeadless( ref body, in f, SimConstants.FixedDt );
        }
        float loadedDryZ = body.Pose.Position.Z;

        // Longer flooding interval (60 sim seconds) so bilateral breach floods deeply.
        for ( int t = 450; t < 2250; t++ )
        {
            if ( t % 3 == 0 ) CaFloodSolver.Step( grid, in body.Pose, wave, (uint)t );
            var f = BuoyancySolver.Compute( grid, ref body, wave, (uint)t, SimConstants.FixedDt, sub );
            sub = f.WasSubmerged;
            BuoyancySolver.IntegrateHeadless( ref body, in f, SimConstants.FixedDt );
        }
        float floodedZ = body.Pose.Position.Z;
        double floodedWater = grid.SumWaterVolume();
        Assert( floodedWater > 5.0, $"Expected flooding >5 cells, got {floodedWater:F3}" );
        Assert( floodedZ < loadedDryZ - 0.03f, $"Flooded boat should ride lower: loadedDryZ={loadedDryZ:F3}, floodedZ={floodedZ:F3}" );

        // Curve 3: Seal breach and pump dry -> boat recovers draft.
        grid.TrySetCell( 10, 3, 1, CellType.Hull );
        grid.TrySetCell( 11, 3, 1, CellType.Hull );
        grid.TrySetCell( 10, 8, 1, CellType.Hull );
        grid.TrySetCell( 11, 8, 1, CellType.Hull );
        grid.RebuildTopology( bumpRev: true );
        for ( int i = 0; i < ShipGrid.CellCount; i++ )
            if ( grid.Water[i] > 0.0 ) grid.PumpWaterFromCell( i, (float)grid.Water[i] );

        for ( int t = 2250; t < 2700; t++ )
        {
            var f = BuoyancySolver.Compute( grid, ref body, wave, (uint)t, SimConstants.FixedDt, sub );
            sub = f.WasSubmerged;
            BuoyancySolver.IntegrateHeadless( ref body, in f, SimConstants.FixedDt );
        }
        float recoveredZ = body.Pose.Position.Z;
        Console.WriteLine( $"       dryZ={dryZ:F3} m | loaded={loadedDryZ:F3} m -> flooded={floodedZ:F3} m ({floodedWater:F1} cells, {floodedWater * 125:F0} kg) -> recovered={recoveredZ:F3} m" );
        Assert( MathF.Abs( recoveredZ - loadedDryZ ) < 0.04f, $"Expected draft recovery near {loadedDryZ:F3}, got {recoveredZ:F3}" );
    }

    private static void TestWaterGunSameRoot()
    {
        var shipA = ShipKey.Create( 0, 1 );
        var shipB = ShipKey.Create( 1, 1 );

        // Same root: BOTH linear impulse and player recoil must cancel completely.
        BuoyancySolver.ResolveWaterGunImpulse(
            shipA, shipA,
            new Vec3( -3f, 0f, 1f ), new Vec3( 2f, 0f, 1f ),
            Vec3.UnitX, 500f,
            out var sup, out var tgt, out var pRec );
        Assert( sup.Impulse.LengthSq == 0f && tgt.Impulse.LengthSq == 0f && pRec.LengthSq == 0f,
            "Same-root shot leaked net impulse/torque." );

        // Different root: 95% to support ship, 5% to player, 100% to target ship.
        BuoyancySolver.ResolveWaterGunImpulse(
            shipA, shipB,
            new Vec3( -3f, 0f, 1f ), new Vec3( 10f, 0f, 1f ),
            Vec3.UnitX, 500f,
            out sup, out tgt, out pRec );
        Assert( MathF.Abs( sup.Impulse.X - (-475f) ) < 1e-3f, $"Expected -475, got {sup.Impulse.X}" );
        Assert( MathF.Abs( pRec.X - (-25f) ) < 1e-3f, $"Expected -25, got {pRec.X}" );
        Assert( MathF.Abs( tgt.Impulse.X - 500f ) < 1e-3f, $"Expected +500, got {tgt.Impulse.X}" );
    }

    private static void TestWaterGunBurst()
    {
        var grid = new ShipGrid { Key = ShipKey.Create( 3, 1 ) };
        grid.BuildBoxBoat( openTop: true, addCenterBulkhead: false );
        int cell = SimConstants.CellIndex( 10, 5, 1 );
        var gun = HandheldWaterGun.CreateFull();

        // Hold past burst threshold (2.9 s).
        HandheldWaterGun.FireEvent ev = default;
        for ( int i = 0; i < 100; i++ )
        {
            ev = gun.UpdateCharge( holdFire: true, SimConstants.FixedDt, grid, cell );
            if ( ev.Bursted ) break;
        }

        Assert( ev.Bursted && !ev.Fired, "Expected harmless burst on overcharge." );
        Assert( ev.SpillCells > 0.30f && grid.Water[cell] > 0.30f, "Burst should spill water at standing cell." );
        Assert( Math.Abs( grid.Ledger.SpillBurst - ev.SpillCells ) < 1e-5, "Burst spill must be logged in ledger." );
    }

    private static void TestFixedCannon()
    {
        var cannon = new FixedCannonState();
        Assert( !cannon.TryFire( out _ ), "Unloaded cannon must not fire." );
        Assert( cannon.TryLoadShell(), "Should load oversized shell." );
        cannon.AdjustAim( 0f, 45f );
        Assert( cannon.TryFire( out float recoil ) && recoil > 1000f, "Loaded cannon should fire with strong recoil." );
        Assert( !cannon.TryFire( out _ ), "Cannon should require reloading next physical shell." );

        // High-gravity blind fire arc returns to z=0 within 0.8-2.6 s.
        Vec3 pos = new( 0f, 0f, 1.5f );
        float rad = 45f * MathF.PI / 180f;
        Vec3 vel = new( MathF.Cos( rad ) * FixedCannonState.MuzzleSpeed, 0f, MathF.Sin( rad ) * FixedCannonState.MuzzleSpeed );
        float t = 0f;
        while ( pos.Z > 0f && t < 5f )
        {
            FixedCannonState.StepBallistic( ref pos, ref vel, SimConstants.FixedDt );
            t += SimConstants.FixedDt;
        }
        Console.WriteLine( $"       45 deg blind-fire flight={t:F2} s, range={pos.X:F1} m" );
        Assert( t >= 0.8f && t <= 2.6f, $"Flight time {t:F2} s outside target 0.8-2.6 s window." );
    }

    private static void TestWaterFrameCodec()
    {
        var grid = new ShipGrid { Key = ShipKey.Create( 7, 3 ), TopologyRev = 42 };
        var rng = new Random( 99 );
        for ( int i = 0; i < ShipGrid.CellCount; i++ )
            grid.Water[i] = (float)(rng.NextDouble() * SimConstants.MaxWaterPerCell);

        byte[] packet = new byte[WaterFrameCodec.TotalBytes];
        WaterFrameCodec.Encode( grid, 123456u, packet );
        float[] decoded = new float[ShipGrid.CellCount];
        var hdr = WaterFrameCodec.Decode( packet, decoded );

        Assert( packet.Length == 880, $"Expected 880 B, got {packet.Length}" );
        Assert( hdr.ShipKey == grid.Key && hdr.TopologyRev == 42 && hdr.SampleTick == 123456u, "Header mismatch." );

        float maxErr = 0f;
        for ( int i = 0; i < ShipGrid.CellCount; i++ )
        {
            float err = MathF.Abs( decoded[i] - (float)grid.Water[i] );
            if ( err > maxErr ) maxErr = err;
        }
        Console.WriteLine( $"       packet={packet.Length} B, maxQuantErr={maxErr:F4} cells (limit 0.05)" );
        Assert( maxErr <= 0.0501f, $"Quantization error {maxErr} > 0.05" );
    }

    private static void TestBfsPruning()
    {
        var grid = new ShipGrid { Key = ShipKey.Create( 0, 1 ) };
        grid.BuildBoxBoat( openTop: false, addCenterBulkhead: false );
        // Place a floating disconnected armor block outside hull.
        grid.TrySetCell( 1, 1, 1, CellType.Hull );
        int detached = grid.PruneDisconnectedToCore();
        Assert( detached == 1 && grid.Type[SimConstants.CellIndex( 1, 1, 1 )] == CellType.Empty,
            $"Expected 1 detached cell pruned, got {detached}" );
    }

    private static void Test16ShipBenchmark()
    {
        var world = new FloodSimWorld( new MatchConfig( 2026u, SeaState.Storm, 30 ) );
        for ( int i = 0; i < FloodSimWorld.MaxShips; i++ )
        {
            world.SpawnBoxBoat( i, 1, new Vec3( (i % 4) * 18f, (i / 4) * 18f, -0.5f ), openTop: true, addBulkhead: true );
            // Open a breach on every ship so CA actively runs sea exchange.
            world.Grids[i].TrySetCell( 8, 3, 1, CellType.Empty );
            world.Grids[i].RebuildTopology( bumpRev: true );
        }

        // Check 6/5/5 rotation pattern over 3 ticks.
        int[] caCounts = new int[3];
        for ( int k = 0; k < 3; k++ )
        {
            world.Step();
            caCounts[k] = world.LastTickCaShipsUpdated;
        }
        Assert( caCounts[0] == 6 && caCounts[1] == 5 && caCounts[2] == 5,
            $"Expected 6/5/5 CA rotation, got {caCounts[0]}/{caCounts[1]}/{caCounts[2]}" );

        // Warmup.
        for ( int i = 0; i < 60; i++ ) world.Step();

        // Measure 900 ticks (30 simulated seconds at 30 Hz) + GC allocation check.
        const int ticks = 900;
        double[] msSamples = new double[ticks];
        var sw = new Stopwatch(); // allocate Stopwatch BEFORE measuring hot loop
        long allocBefore = GC.GetAllocatedBytesForCurrentThread();

        for ( int i = 0; i < ticks; i++ )
        {
            sw.Restart();
            world.Step();
            sw.Stop();
            msSamples[i] = sw.Elapsed.TotalMilliseconds;
        }
        long allocAfter = GC.GetAllocatedBytesForCurrentThread();
        long allocDelta = allocAfter - allocBefore;

        Array.Sort( msSamples );
        double avg = 0;
        for ( int i = 0; i < ticks; i++ ) avg += msSamples[i];
        avg /= ticks;
        double p95 = msSamples[(int)(ticks * 0.95)];
        double p99 = msSamples[(int)(ticks * 0.99)];

        Console.WriteLine( $"       16 ships x 1728 cells, 6/5/5 CA, 900 ticks: avg={avg:F3} ms, p95={p95:F3} ms, p99={p99:F3} ms, alloc={allocDelta} B" );
        Assert( allocDelta == 0, $"Expected 0 B managed allocation in hot loop, got {allocDelta} B" );
        Assert( p99 < 3.0, $"Sim kernel p99 {p99:F3} ms exceeded 3.0 ms budget." );
    }

    private static void TestM1CombatSkiff()
    {
        var grid = new ShipGrid { Key = ShipKey.Create( 0, 1 ) };
        grid.BuildCombatSkiff();
        Assert( grid.SolidCount > 150 && grid.CoreIndex >= 0, $"Invalid skiff: solid={grid.SolidCount}" );

        var pose = new BodyPose { Position = new Vec3( 0f, 0f, -0.5f ), Rotation = Quat.Identity };
        // Player foot hovering above central walkway plank at x=12, y=5, z=1 (top is 1.0 m local = 0.5 m world).
        Vec3 plankCenter = ShipGrid.CellCenterLocal( 12, 5, 1 );
        Vec3 worldFoot = GridQueries.LocalToWorld( in pose, new Vec3( plankCenter.X, plankCenter.Y, 1.05f ) );
        Assert( GridQueries.TryFindDeckSupport( grid, in pose, in worldFoot, out ushort cellIdx, out _, out float topZ ),
            "Expected deck support on walkway plank." );
        Assert( MathF.Abs( topZ - 1.0f ) < 1e-3f && cellIdx == SimConstants.CellIndex( 12, 5, 1 ),
            $"Unexpected support cell={cellIdx}, topZ={topZ}" );

        // Raycast hits port wall.
        Vec3 rayStart = new( 0f, -6f, 0.25f );
        Assert( GridQueries.RaycastSolid( grid, in pose, in rayStart, Vec3.UnitY, 10f, out int hitCell, out _ ),
            "Expected raycast to hit port hull wall." );
        Assert( grid.Type[hitCell] != CellType.Empty, "Hit cell must be solid." );

        // Heavy cannon blast punches breach into hull wall.
        Vec3 blastLocal = ShipGrid.CellCenterLocal( hitCell );
        bool sunk = GridQueries.ApplyExplosionDamage( grid, in blastLocal, 0.9f, 220, out int breached, out _ );
        Assert( !sunk && breached >= 1, $"Expected >=1 breached cell without killing core, got sunk={sunk}, breached={breached}" );

        // Destroying core sinks ship.
        Vec3 coreLocal = ShipGrid.CellCenterLocal( grid.CoreIndex );
        bool coreSunk = GridQueries.ApplyExplosionDamage( grid, in coreLocal, 0.8f, 320, out _, out _ );
        Assert( coreSunk, "Destroying core must sink ship." );
        Console.WriteLine( $"       skiff solid={grid.SolidCount}, breached={breached}, coreSunk={coreSunk}" );
    }
}
