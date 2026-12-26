using System;
using System.Buffers.Binary;

namespace BoatyFight.Sim;

/// <summary>
/// 880-byte independent absolute water frame codec (astra6.3 section 2).
/// Header (16 B): ShipKey(u32), TopologyRev(u32), SampleTick(u32), TotalWaterLiters(u32).
/// Payload (864 B): 1728 cells packed as 4-bit nibbles (even index = low nibble).
/// Quantization: round(clamp(w, 0, 1.5) * 10) -> [0..15], max error 0.05 cell units.
/// Zero allocations.
/// </summary>
public static class WaterFrameCodec
{
    public const int TotalBytes = SimConstants.WaterFrameTotalBytes; // 880
    public const int HeaderBytes = SimConstants.WaterFrameHeaderBytes; // 16
    public const int PayloadBytes = SimConstants.WaterFramePayloadBytes; // 864

    public readonly struct FrameHeader
    {
        public readonly ShipKey ShipKey;
        public readonly uint TopologyRev;
        public readonly uint SampleTick;
        public readonly uint TotalWaterLiters;

        public FrameHeader( ShipKey shipKey, uint topologyRev, uint sampleTick, uint totalWaterLiters )
        {
            ShipKey = shipKey;
            TopologyRev = topologyRev;
            SampleTick = sampleTick;
            TotalWaterLiters = totalWaterLiters;
        }
    }

    public static void Encode( ShipGrid grid, uint sampleTick, Span<byte> destination )
    {
        if ( destination.Length < TotalBytes )
            throw new ArgumentException( $"Destination must be at least {TotalBytes} bytes.", nameof( destination ) );

        double totalCells = grid.SumWaterVolume();
        // 1 cell volume = 0.125 m^3 = 125 liters.
        uint totalLiters = (uint)Math.Max( 0.0, Math.Round( totalCells * 125.0 ) );

        BinaryPrimitives.WriteUInt32LittleEndian( destination.Slice( 0, 4 ), grid.Key.Value );
        BinaryPrimitives.WriteUInt32LittleEndian( destination.Slice( 4, 4 ), grid.TopologyRev );
        BinaryPrimitives.WriteUInt32LittleEndian( destination.Slice( 8, 4 ), sampleTick );
        BinaryPrimitives.WriteUInt32LittleEndian( destination.Slice( 12, 4 ), totalLiters );

        double[] water = grid.Water;
        for ( int i = 0; i < PayloadBytes; i++ )
        {
            int c0 = i * 2;
            int c1 = c0 + 1;
            byte n0 = Quantize( (float)water[c0] );
            byte n1 = Quantize( (float)water[c1] );
            destination[HeaderBytes + i] = (byte)((n1 << 4) | (n0 & 0x0F));
        }
    }

    public static FrameHeader Decode( ReadOnlySpan<byte> source, Span<float> waterOut )
    {
        if ( source.Length < TotalBytes )
            throw new ArgumentException( $"Source must be at least {TotalBytes} bytes.", nameof( source ) );
        if ( waterOut.Length < SimConstants.CellCount )
            throw new ArgumentException( $"waterOut must have at least {SimConstants.CellCount} floats.", nameof( waterOut ) );

        uint shipRaw = BinaryPrimitives.ReadUInt32LittleEndian( source.Slice( 0, 4 ) );
        uint topoRev = BinaryPrimitives.ReadUInt32LittleEndian( source.Slice( 4, 4 ) );
        uint tick = BinaryPrimitives.ReadUInt32LittleEndian( source.Slice( 8, 4 ) );
        uint liters = BinaryPrimitives.ReadUInt32LittleEndian( source.Slice( 12, 4 ) );

        for ( int i = 0; i < PayloadBytes; i++ )
        {
            byte packed = source[HeaderBytes + i];
            int c0 = i * 2;
            int c1 = c0 + 1;
            waterOut[c0] = (packed & 0x0F) * 0.1f;
            waterOut[c1] = ((packed >> 4) & 0x0F) * 0.1f;
        }

        return new FrameHeader( new ShipKey( shipRaw ), topoRev, tick, liters );
    }

    public static byte Quantize( float w )
    {
        if ( w <= 0f ) return 0;
        if ( w >= SimConstants.MaxWaterPerCell ) return 15;
        int q = (int)MathF.Round( w * 10.0f );
        if ( q < 0 ) return 0;
        if ( q > 15 ) return 15;
        return (byte)q;
    }
}
