using System.Text;
using System.Text.Json;
using MapPoly.Services;
using Xunit;

namespace MapPoly.Tests;

public class TopographyTests
{
	[Fact]
	public void FeetConversion_UsesUsSurveyFeet()
	{
		Assert.Equal(1000, Topography.ToFeet(304.8), 2);
		Assert.Equal(306.52 * Topography.MetersToFeet, Topography.ToFeet(306.52), 6);
	}

	[Fact]
	public void ContourInterval_TightensWhenZoomedIn_AndWidensForLargeRelief()
	{
		Assert.Equal((40, 200), Topography.ContourInterval(10, 80));
		Assert.Equal((20, 100), Topography.ContourInterval(12, 80));
		Assert.Equal((10, 50), Topography.ContourInterval(14, 80));
		var mountain = Topography.ContourInterval(14, 800);
		Assert.True(mountain.IntervalFt >= 40);
		Assert.Equal(mountain.IntervalFt * 5, mountain.IndexIntervalFt);
	}

	[Fact]
	public void RequestBounds_PadsAndSnaps_SoNearbyPansShareAKey()
	{
		var a = Topography.RequestBounds(-97.43, 35.87, -97.41, 35.89, 13);
		var b = Topography.RequestBounds(-97.429, 35.871, -97.409, 35.891, 13);
		Assert.True(a.West < -97.43 && a.East > -97.41 && a.South < 35.87 && a.North > 35.89);
		Assert.True(Topography.Covers(a.West, a.South, a.East, a.North, -97.43, 35.87, -97.41, 35.89));
		Assert.True(Topography.Covers(a.West, a.South, a.East, a.North, -97.429, 35.871, -97.409, 35.891));
		Assert.True(Topography.Covers(b.West, b.South, b.East, b.North, -97.43, 35.87, -97.41, 35.89));
	}

	[Fact]
	public void ParseGeoTiff_ReadsUncompressedFloatGridAndGeoTransform()
	{
		var tiff = WriteStripedFloatTiff(4, 3, -97.45, 35.90, 0.01, 0.01, (x, y) => 300 + x + y);
		var grid = Topography.ParseGeoTiff(tiff, 0, 0, 1, 1);
		Assert.Equal(4, grid.Width);
		Assert.Equal(3, grid.Height);
		Assert.Equal(-97.45, grid.West, 6);
		Assert.Equal(35.90, grid.North, 6);
		Assert.Equal(-97.41, grid.East, 6);
		Assert.Equal(35.87, grid.South, 6);
		Assert.Equal(300, grid.Meters[0]);
		Assert.Equal(303, grid.Meters[3]);
		Assert.Equal(304, grid.Meters[7]); // row 1, col 3: 300 + 3 + 1
		Assert.Equal(12, grid.ValidCount);
	}

	[Fact]
	public void ParseGeoTiff_TreatsNoDataAsMissingCoverage()
	{
		var tiff = WriteStripedFloatTiff(3, 3, -40, 30, 0.01, 0.01, (_, _) => -3.4e38f);
		var grid = Topography.ParseGeoTiff(tiff, -40, 29.97, -39.97, 30);
		Assert.Equal(0, grid.ValidCount);
		Assert.False(grid.TryRangeMeters(out _, out _));
		Assert.Equal("No 3DEP elevation here", Topography.StatusLine(grid, Topography.BuildContours(grid, 10, 50)));
	}

	[Fact]
	public void BuildContours_TracesAHillAndMarksIndexLines()
	{
		const int w = 21, h = 21;
		var meters = new float[w * h];
		var valid = new bool[w * h];
		for (var y = 0; y < h; y++)
		{
			for (var x = 0; x < w; x++)
			{
				var dx = x - 10;
				var dy = y - 10;
				meters[y * w + x] = (float)(400 - 0.8 * (dx * dx + dy * dy)); // meters; peak ~1312 ft
				valid[y * w + x] = true;
			}
		}
		var grid = new ElevationGrid(w, h, -97.43, 35.87, -97.41, 35.89, meters, valid);
		var contours = Topography.BuildContours(grid, 20, 100);

		Assert.NotEmpty(contours.Lines);
		Assert.Contains(contours.Lines, l => l.Index && l.ElevationFt % 100 == 0);
		Assert.All(contours.Lines, l => Assert.True(l.Points.Count >= 2));
		Assert.All(contours.Lines, l => Assert.Equal(0, l.ElevationFt % 20));

		var json = JsonDocument.Parse(Topography.ContoursToGeoJson(contours));
		Assert.Equal("FeatureCollection", json.RootElement.GetProperty("type").GetString());
		Assert.True(json.RootElement.GetProperty("features").GetArrayLength() > 0);
		var first = json.RootElement.GetProperty("features")[0];
		Assert.Equal("LineString", first.GetProperty("geometry").GetProperty("type").GetString());
		Assert.True(first.GetProperty("properties").GetProperty("elev_ft").GetInt32() > 0);
	}

	[Fact]
	public void ParseGeoTiff_EmptyTilesAreMissingCoverage()
	{
		var tiff = WriteEmptyTiledFloatTiff(256, 256);
		var grid = Topography.ParseGeoTiff(tiff, -40.08, 29.92, -39.92, 30.08);
		Assert.Equal(0, grid.ValidCount);
		Assert.False(grid.TryRangeMeters(out _, out _));
	}

	[Fact]
	public void RenderHillshadePng_WritesAPng()
	{
		var tiff = WriteStripedFloatTiff(8, 8, -97.45, 35.90, 0.001, 0.001, (x, y) => 280 + x * 2 + y);
		var png = Topography.RenderHillshadePng(Topography.ParseGeoTiff(tiff, 0, 0, 1, 1));
		Assert.True(Topography.LooksLikePng(png));
		Assert.True(png.Length > 50);
	}

	[Fact]
	public void ExportUrl_AsksThe3DepImageServerForTheVisibleBox()
	{
		var dem = Topography.ExportUrl(-97.45, 35.86, -97.39, 35.90, 64, 48, "tiff", null, "F32");
		Assert.Contains("3DEPElevation/ImageServer/exportImage", dem);
		Assert.Contains("pixelType=F32", dem);
		Assert.Contains("format=tiff", dem);
		var shade = Topography.ExportUrl(-97.45, 35.86, -97.39, 35.90, 64, 48, "png32", Topography.HillshadeRule, null);
		Assert.Contains("Hillshade", Uri.UnescapeDataString(shade));
		Assert.Contains("Elevation", Uri.UnescapeDataString(shade));
	}

	[Fact]
	public void LayerCatalog_HasToggleableTopographyLayer()
	{
		var path = FindRepoFile("Resources", "Raw", "layers.json");
		using var doc = JsonDocument.Parse(File.ReadAllText(path));
		var layer = doc.RootElement.GetProperty("layers").EnumerateArray()
			.Single(l => l.GetProperty("id").GetString() == "topo-lidar");
		Assert.Equal("Topography (LiDAR)", layer.GetProperty("name").GetString());
		Assert.Equal("topography", layer.GetProperty("kind").GetString());
		Assert.Equal("Terrain", layer.GetProperty("group").GetString());
		Assert.True(layer.GetProperty("usesBbox").GetBoolean());
		Assert.Equal(10, layer.GetProperty("minZoom").GetInt32());
		Assert.Contains("3DEPElevation", layer.GetProperty("url").GetString());
		Assert.False(layer.TryGetProperty("defaultOn", out var on) && on.GetBoolean());
	}

	static byte[] WriteEmptyTiledFloatTiff(int width, int height)
	{
		const int entries = 11;
		var ifd = 8;
		var offsetsAt = ifd + 2 + entries * 12 + 4;
		var countsAt = offsetsAt + 16;
		var file = new byte[countsAt + 16];
		file[0] = (byte)'I';
		file[1] = (byte)'I';
		file[2] = 42;
		WriteU32(file, 4, (uint)ifd);
		WriteU16(file, ifd, entries);
		var e = ifd + 2;
		void Entry(int tag, int type, int count, uint value)
		{
			WriteU16(file, e, tag);
			WriteU16(file, e + 2, type);
			WriteU32(file, e + 4, (uint)count);
			WriteU32(file, e + 8, value);
			e += 12;
		}
		Entry(256, 3, 1, (uint)width);
		Entry(257, 3, 1, (uint)height);
		Entry(258, 3, 1, 32);
		Entry(259, 3, 1, 1);
		Entry(262, 3, 1, 1);
		Entry(277, 3, 1, 1);
		Entry(322, 3, 1, 128);
		Entry(323, 3, 1, 128);
		Entry(324, 4, 4, (uint)offsetsAt);
		Entry(325, 4, 4, (uint)countsAt);
		Entry(339, 3, 1, 3);
		WriteU32(file, e, 0);
		return file;
	}

	static byte[] WriteStripedFloatTiff(int width, int height, double west, double north, double pixelX, double pixelY,
		Func<int, int, float> sample)
	{
		var pixels = new byte[width * height * 4];
		for (var y = 0; y < height; y++)
		{
			for (var x = 0; x < width; x++)
				BitConverter.TryWriteBytes(pixels.AsSpan((y * width + x) * 4, 4), sample(x, y));
		}

		const int entries = 12;
		var ifd = 8;
		var dataStart = ifd + 2 + entries * 12 + 4;
		var scaleAt = dataStart;
		var tieAt = scaleAt + 24;
		var pixelAt = tieAt + 48;
		var file = new byte[pixelAt + pixels.Length];
		file[0] = (byte)'I';
		file[1] = (byte)'I';
		file[2] = 42;
		WriteU32(file, 4, (uint)ifd);
		WriteU16(file, ifd, entries);

		var e = ifd + 2;
		void Entry(int tag, int type, int count, uint value)
		{
			WriteU16(file, e, tag);
			WriteU16(file, e + 2, type);
			WriteU32(file, e + 4, (uint)count);
			WriteU32(file, e + 8, value);
			e += 12;
		}

		Entry(256, 3, 1, (uint)width);
		Entry(257, 3, 1, (uint)height);
		Entry(258, 3, 1, 32);
		Entry(259, 3, 1, 1);
		Entry(262, 3, 1, 1);
		Entry(273, 4, 1, (uint)pixelAt);
		Entry(277, 3, 1, 1);
		Entry(278, 3, 1, (uint)height);
		Entry(279, 4, 1, (uint)pixels.Length);
		Entry(339, 3, 1, 3);
		Entry(33550, 12, 3, (uint)scaleAt);
		Entry(33922, 12, 6, (uint)tieAt);
		WriteU32(file, e, 0);

		WriteF64(file, scaleAt, pixelX);
		WriteF64(file, scaleAt + 8, pixelY);
		WriteF64(file, scaleAt + 16, 0);
		WriteF64(file, tieAt + 24, west);
		WriteF64(file, tieAt + 32, north);
		Buffer.BlockCopy(pixels, 0, file, pixelAt, pixels.Length);
		return file;
	}

	static void WriteU16(byte[] file, int offset, int value)
	{
		file[offset] = (byte)value;
		file[offset + 1] = (byte)(value >> 8);
	}

	static void WriteU32(byte[] file, int offset, uint value)
	{
		file[offset] = (byte)value;
		file[offset + 1] = (byte)(value >> 8);
		file[offset + 2] = (byte)(value >> 16);
		file[offset + 3] = (byte)(value >> 24);
	}

	static void WriteF64(byte[] file, int offset, double value) =>
		BitConverter.TryWriteBytes(file.AsSpan(offset, 8), value);

	static string FindRepoFile(params string[] relativeParts)
	{
		var dir = new DirectoryInfo(AppContext.BaseDirectory);
		while (dir is not null)
		{
			var candidate = Path.Combine(new[] { dir.FullName }.Concat(relativeParts).ToArray());
			if (File.Exists(candidate))
				return candidate;
			dir = dir.Parent;
		}
		throw new FileNotFoundException("Could not find " + Path.Combine(relativeParts));
	}
}
