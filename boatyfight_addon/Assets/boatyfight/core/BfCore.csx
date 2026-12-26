// BoatyFight Sandbox Addon — Core Shared Helpers (.csx compatible)
// Note: s&box .csx static classes only allow const, static readonly, and static methods (no static properties).

public static class BfUnits
{
	public const float InchesPerMeter = 39.37008f;
	public const float MetersPerInch = 1.0f / InchesPerMeter;
	public const float CellSizeM = 0.5f;
	public const float CellSizeIn = CellSizeM * InchesPerMeter; // ~19.685 in
	public const int GridX = 16; // 8m long (fore-aft)
	public const int GridY = 8;  // 4m wide (port-starboard)
	public const int GridZ = 4;  // 2m tall
	public const int CellCount = GridX * GridY * GridZ; // 512 cells per boat

	public static int CellIndex( int x, int y, int z ) => x + GridX * (y + GridY * z);
	public static bool InBounds( int x, int y, int z ) => (uint)x < GridX && (uint)y < GridY && (uint)z < GridZ;

	public static Vector3 CellCenterLocalIn( int x, int y, int z ) => new(
		(x - GridX * 0.5f + 0.5f) * CellSizeIn,
		(y - GridY * 0.5f + 0.5f) * CellSizeIn,
		(z + 0.5f) * CellSizeIn );

	public static Vector3 CellCenterLocalM( int x, int y, int z ) => new(
		(x - GridX * 0.5f + 0.5f) * CellSizeM,
		(y - GridY * 0.5f + 0.5f) * CellSizeM,
		(z + 0.5f) * CellSizeM );

	public static float SampleOceanHeightIn( Scene scene, float worldXIn, float worldYIn, float t )
	{
		float baseZ = 0f;
		float waveScale = 1.0f;

		if ( scene.IsValid() )
		{
			var ocean = scene.GetAllComponents<BfOceanSurface>().FirstOrDefault();
			if ( ocean.IsValid() )
			{
				baseZ = ocean.WorldPosition.z;
				waveScale = ocean.WaveScale;
			}
		}

		if ( waveScale <= 0.001f ) return baseZ;
		float x = worldXIn * MetersPerInch;
		float y = worldYIn * MetersPerInch;

		float p0 = 0.17f * (x * 0.92f + y * 0.39f) - 1.29f * t;
		float p1 = 0.31f * (-x * 0.45f + y * 0.89f) - 1.74f * t + 1.3f;
		float p2 = 0.55f * (x * 0.25f - y * 0.97f) - 2.32f * t + 2.7f;

		float hM = (0.42f * MathF.Sin( p0 ) + 0.22f * MathF.Sin( p1 ) + 0.10f * MathF.Sin( p2 )) * waveScale;
		return baseZ + hM * InchesPerMeter;
	}

	public static Vector3 SampleOceanNormal( Scene scene, float worldXIn, float worldYIn, float t )
	{
		const float eps = 24f;
		float hx = SampleOceanHeightIn( scene, worldXIn + eps, worldYIn, t ) - SampleOceanHeightIn( scene, worldXIn - eps, worldYIn, t );
		float hy = SampleOceanHeightIn( scene, worldXIn, worldYIn + eps, t ) - SampleOceanHeightIn( scene, worldXIn, worldYIn - eps, t );
		return new Vector3( -hx / (2f * eps), -hy / (2f * eps), 1f ).Normal;
	}
}
