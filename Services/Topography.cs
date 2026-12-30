using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;

namespace MapPoly.Services;

/// <summary>Elevation samples for one map area. Row 0 is the north edge. Values are meters.</summary>
public sealed class ElevationGrid
{
	public int Width { get; }
	public int Height { get; }
	public double West { get; }
	public double South { get; }
	public double East { get; }
	public double North { get; }
	public float[] Meters { get; }
	public bool[] Valid { get; }

	public ElevationGrid(int width, int height, double west, double south, double east, double north, float[] meters, bool[] valid)
	{
		if (width < 2 || height < 2)
			throw new ArgumentOutOfRangeException(nameof(width), "Elevation grid must be at least 2×2.");
		if (meters.Length != width * height || valid.Length != width * height)
			throw new ArgumentException("Elevation grid buffers do not match the width and height.");
		Width = width;
		Height = height;
		West = west;
		South = south;
		East = east;
		North = north;
		Meters = meters;
		Valid = valid;
	}

	public int ValidCount
	{
		get
		{
			var n = 0;
			for (var i = 0; i < Valid.Length; i++)
				if (Valid[i]) n++;
			return n;
		}
	}

	public bool TryRangeMeters(out float min, out float max)
	{
		min = float.PositiveInfinity;
		max = float.NegativeInfinity;
		var any = false;
		for (var i = 0; i < Meters.Length; i++)
		{
			if (!Valid[i]) continue;
			any = true;
			if (Meters[i] < min) min = Meters[i];
			if (Meters[i] > max) max = Meters[i];
		}
		return any;
	}

	public double LonAt(double col) => West + (col + 0.5) * (East - West) / Width;
	public double LatAt(double row) => North - (row + 0.5) * (North - South) / Height;
}

/// <summary>One contour polyline in lon/lat, with elevation in feet.</summary>
public sealed record ContourLine(int ElevationFt, bool Index, IReadOnlyList<(double Lon, double Lat)> Points);

/// <summary>Contours plus the interval used to draw them.</summary>
public sealed record ContourSet(int IntervalFt, int IndexIntervalFt, IReadOnlyList<ContourLine> Lines);

/// <summary>
/// USGS 3DEP topography helpers: GeoTIFF decode, contour tracing, hillshade fallback, cache keys.
/// Kept free of MAUI so the rules can be unit tested.
/// </summary>
public static class Topography
{
	public const double MetersToFeet = 3.280839895; // international feet, the usual US map unit
	public const int MinZoom = 10;
	public const string ImageServer = "https://elevation.nationalmap.gov/arcgis/rest/services/3DEPElevation/ImageServer";
	public const string HillshadeRule = "Hillshade Elevation Tinted";

	public static double ToFeet(double meters) => meters * MetersToFeet;

	/// <summary>Contour spacing in feet. Closer when zoomed in; wider when the view covers a large elevation range.</summary>
	public static (int IntervalFt, int IndexIntervalFt) ContourInterval(int zoom, double rangeFt)
	{
		var interval = zoom >= 14 ? 10 : zoom >= 12 ? 20 : 40;
		var range = Math.Max(0, rangeFt);
		while (interval < 200 && range / interval > 22)
			interval *= 2;
		return (interval, interval * 5);
	}

	public static (int Width, int Height) RasterSize(double west, double south, double east, double north, int zoom)
	{
		var longSide = zoom >= 14 ? 384 : zoom >= 12 ? 320 : 256;
		var dx = Math.Max(1e-9, east - west);
		var dy = Math.Max(1e-9, north - south);
		int width, height;
		if (dx >= dy)
		{
			width = longSide;
			height = Math.Max(32, (int)Math.Round(longSide * dy / dx));
		}
		else
		{
			height = longSide;
			width = Math.Max(32, (int)Math.Round(longSide * dx / dy));
		}
		return (width, height);
	}

	/// <summary>Padded request box, snapped so nearby pans reuse the same download.</summary>
	public static (double West, double South, double East, double North) RequestBounds(
		double west, double south, double east, double north, int zoom)
	{
		var padX = (east - west) * 0.25;
		var padY = (north - south) * 0.25;
		west = Math.Max(-180, west - padX);
		east = Math.Min(180, east + padX);
		south = Math.Max(-85, south - padY);
		north = Math.Min(85, north + padY);

		var step = zoom >= 14 ? 0.002 : zoom >= 12 ? 0.005 : 0.01;
		west = Math.Floor(west / step) * step;
		south = Math.Floor(south / step) * step;
		east = Math.Ceiling(east / step) * step;
		north = Math.Ceiling(north / step) * step;
		if (east <= west) east = west + step;
		if (north <= south) north = south + step;
		return (west, south, east, north);
	}

	public static string CacheKey(double west, double south, double east, double north, int zoom, int width, int height) =>
		string.Create(CultureInfo.InvariantCulture,
			$"{zoom}:{west:0.#####}:{south:0.#####}:{east:0.#####}:{north:0.#####}:{width}x{height}");

	public static bool Covers(double cacheWest, double cacheSouth, double cacheEast, double cacheNorth,
		double west, double south, double east, double north) =>
		west >= cacheWest - 1e-9 && east <= cacheEast + 1e-9
		&& south >= cacheSouth - 1e-9 && north <= cacheNorth + 1e-9;

	public static string ExportUrl(double west, double south, double east, double north, int width, int height,
		string format, string? renderingRule, string? pixelType)
	{
		var sb = new StringBuilder(ImageServer);
		sb.Append("/exportImage?bbox=");
		sb.Append(west.ToString("0.######", CultureInfo.InvariantCulture)).Append(',');
		sb.Append(south.ToString("0.######", CultureInfo.InvariantCulture)).Append(',');
		sb.Append(east.ToString("0.######", CultureInfo.InvariantCulture)).Append(',');
		sb.Append(north.ToString("0.######", CultureInfo.InvariantCulture));
		sb.Append("&bboxSR=4326&imageSR=4326&size=");
		sb.Append(width.ToString(CultureInfo.InvariantCulture)).Append(',');
		sb.Append(height.ToString(CultureInfo.InvariantCulture));
		sb.Append("&format=").Append(Uri.EscapeDataString(format));
		sb.Append("&interpolation=RSP_BilinearInterpolation&f=image");
		if (!string.IsNullOrEmpty(pixelType))
			sb.Append("&pixelType=").Append(Uri.EscapeDataString(pixelType));
		if (!string.IsNullOrEmpty(renderingRule))
			sb.Append("&renderingRule=").Append(Uri.EscapeDataString("{\"rasterFunction\":\"" + renderingRule + "\"}"));
		return sb.ToString();
	}

	public static bool LooksLikePng(ReadOnlySpan<byte> bytes) =>
		bytes.Length >= 8 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47;

	public static bool LooksLikeTiff(ReadOnlySpan<byte> bytes) =>
		bytes.Length >= 8 && ((bytes[0] == (byte)'I' && bytes[1] == (byte)'I') || (bytes[0] == (byte)'M' && bytes[1] == (byte)'M'));

	/// <summary>Reads an uncompressed 32-bit float GeoTIFF, tiled or stripped.</summary>
	public static ElevationGrid ParseGeoTiff(ReadOnlySpan<byte> tiff, double fallbackWest, double fallbackSouth, double fallbackEast, double fallbackNorth)
	{
		if (!LooksLikeTiff(tiff))
			throw new InvalidOperationException("Elevation download was not a GeoTIFF.");

		var little = tiff[0] == (byte)'I';
		if (ReadU16(tiff, 2, little) != 42)
			throw new InvalidOperationException("Unsupported TIFF version.");

		var ifd = (int)ReadU32(tiff, 4, little);
		if (ifd < 8 || ifd + 2 > tiff.Length)
			throw new InvalidOperationException("GeoTIFF directory is missing.");

		var entryCount = ReadU16(tiff, ifd, little);
		var tags = new Dictionary<int, TiffTag>();
		for (var i = 0; i < entryCount; i++)
		{
			var at = ifd + 2 + i * 12;
			if (at + 12 > tiff.Length) break;
			var tag = ReadU16(tiff, at, little);
			var type = ReadU16(tiff, at + 2, little);
			var count = (int)ReadU32(tiff, at + 4, little);
			var value = ReadU32(tiff, at + 8, little);
			tags[tag] = new TiffTag(type, count, value);
		}

		var width = (int)ReadTagNumber(tiff, tags, 256, little);
		var height = (int)ReadTagNumber(tiff, tags, 257, little);
		var bits = (int)ReadTagNumber(tiff, tags, 258, little);
		var compression = tags.ContainsKey(259) ? (int)ReadTagNumber(tiff, tags, 259, little) : 1;
		var sampleFormat = tags.ContainsKey(339) ? (int)ReadTagNumber(tiff, tags, 339, little) : 1;
		if (width < 2 || height < 2 || width > 4096 || height > 4096)
			throw new InvalidOperationException("GeoTIFF size is out of range.");
		if (bits != 32 || sampleFormat != 3)
			throw new InvalidOperationException("Elevation GeoTIFF must be 32-bit floating point.");
		if (compression != 1)
			throw new InvalidOperationException("Elevation GeoTIFF must be uncompressed.");

		var meters = new float[width * height];
		if (tags.ContainsKey(324) && tags.ContainsKey(325) && tags.ContainsKey(322) && tags.ContainsKey(323))
			ReadTiles(tiff, tags, little, width, height, meters);
		else
			ReadStrips(tiff, tags, little, width, height, meters);

		var west = fallbackWest;
		var south = fallbackSouth;
		var east = fallbackEast;
		var north = fallbackNorth;
		if (TryReadGeoTransform(tiff, tags, little, width, height, out var gWest, out var gSouth, out var gEast, out var gNorth))
		{
			west = gWest;
			south = gSouth;
			east = gEast;
			north = gNorth;
		}

		var valid = new bool[meters.Length];
		for (var i = 0; i < meters.Length; i++)
			valid[i] = IsValidElevation(meters[i]);

		return new ElevationGrid(width, height, west, south, east, north, meters, valid);
	}

	public static bool IsValidElevation(float meters) =>
		float.IsFinite(meters) && meters > -500 && meters < 9000;

	public static ContourSet BuildContours(ElevationGrid grid, int intervalFt, int indexIntervalFt)
	{
		if (intervalFt <= 0)
			throw new ArgumentOutOfRangeException(nameof(intervalFt));
		if (!grid.TryRangeMeters(out var minM, out var maxM))
			return new ContourSet(intervalFt, indexIntervalFt, []);

		var minFt = ToFeet(minM);
		var maxFt = ToFeet(maxM);
		var start = (int)Math.Ceiling(minFt / intervalFt) * intervalFt;
		var end = (int)Math.Floor(maxFt / intervalFt) * intervalFt;
		var lines = new List<ContourLine>();
		for (var level = start; level <= end; level += intervalFt)
		{
			var index = indexIntervalFt > 0 && level % indexIntervalFt == 0;
			foreach (var line in TraceLevel(grid, level))
			{
				if (line.Count >= 2)
					lines.Add(new ContourLine(level, index, line));
			}
		}
		return new ContourSet(intervalFt, indexIntervalFt, lines);
	}

	public static byte[] ContoursToGeoJson(ContourSet contours)
	{
		var features = new JsonArray();
		foreach (var line in contours.Lines)
		{
			var coords = new JsonArray();
			foreach (var (lon, lat) in line.Points)
				coords.Add(new JsonArray(Math.Round(lon, 6), Math.Round(lat, 6)));
			features.Add(new JsonObject
			{
				["type"] = "Feature",
				["properties"] = new JsonObject
				{
					["elev_ft"] = line.ElevationFt,
					["index"] = line.Index,
					["label"] = line.Index ? line.ElevationFt.ToString(CultureInfo.InvariantCulture) : "",
				},
				["geometry"] = new JsonObject
				{
					["type"] = "LineString",
					["coordinates"] = coords,
				},
			});
		}

		var fc = new JsonObject
		{
			["type"] = "FeatureCollection",
			["features"] = features,
		};
		return Encoding.UTF8.GetBytes(fc.ToJsonString());
	}

	/// <summary>Grayscale hillshade PNG used when the ImageServer rendering is unavailable.</summary>
	public static byte[] RenderHillshadePng(ElevationGrid grid)
	{
		var width = grid.Width;
		var height = grid.Height;
		var rgba = new byte[width * height * 4];
		var cellX = Math.Max(1e-6, (grid.East - grid.West) / grid.Width * MetersPerDegreeLon((grid.North + grid.South) / 2));
		var cellY = Math.Max(1e-6, (grid.North - grid.South) / grid.Height * 111_320.0);
		const double zenith = 45.0 * Math.PI / 180.0;
		const double azimuth = 315.0 * Math.PI / 180.0;

		float Sample(int x, int y)
		{
			x = Math.Clamp(x, 0, width - 1);
			y = Math.Clamp(y, 0, height - 1);
			var i = y * width + x;
			return grid.Valid[i] ? grid.Meters[i] : 0;
		}

		for (var y = 0; y < height; y++)
		{
			for (var x = 0; x < width; x++)
			{
				var i = y * width + x;
				var o = i * 4;
				if (!grid.Valid[i])
				{
					rgba[o + 3] = 0;
					continue;
				}

				var dzdx = ((Sample(x + 1, y - 1) + 2 * Sample(x + 1, y) + Sample(x + 1, y + 1))
					- (Sample(x - 1, y - 1) + 2 * Sample(x - 1, y) + Sample(x - 1, y + 1))) / (8 * cellX);
				var dzdy = ((Sample(x - 1, y + 1) + 2 * Sample(x, y + 1) + Sample(x + 1, y + 1))
					- (Sample(x - 1, y - 1) + 2 * Sample(x, y - 1) + Sample(x + 1, y - 1))) / (8 * cellY);
				var slope = Math.Atan(Math.Sqrt(dzdx * dzdx + dzdy * dzdy));
				var aspect = Math.Atan2(dzdy, -dzdx);
				var shade = Math.Cos(zenith) * Math.Cos(slope)
					+ Math.Sin(zenith) * Math.Sin(slope) * Math.Cos(azimuth - aspect);
				var v = (byte)Math.Clamp((int)Math.Round(255 * Math.Clamp(shade, 0, 1)), 0, 255);
				rgba[o] = v;
				rgba[o + 1] = v;
				rgba[o + 2] = v;
				rgba[o + 3] = 220;
			}
		}

		return EncodePng(width, height, rgba);
	}

	public static string StatusLine(ElevationGrid grid, ContourSet contours)
	{
		if (!grid.TryRangeMeters(out var minM, out var maxM))
			return "No 3DEP elevation here";
		var minFt = (int)Math.Round(ToFeet(minM));
		var maxFt = (int)Math.Round(ToFeet(maxM));
		return $"{minFt:N0}–{maxFt:N0} ft · contours every {contours.IntervalFt} ft";
	}

	static double MetersPerDegreeLon(double lat) => 111_320.0 * Math.Cos(lat * Math.PI / 180.0);

	static List<List<(double Lon, double Lat)>> TraceLevel(ElevationGrid grid, int levelFt)
	{
		var w = grid.Width;
		var h = grid.Height;
		var segments = new List<(EdgeKey A, EdgeKey B, (double Lon, double Lat) Pa, (double Lon, double Lat) Pb)>();

		float Feet(int x, int y)
		{
			var i = y * w + x;
			return grid.Valid[i] ? (float)ToFeet(grid.Meters[i]) : float.NaN;
		}

		for (var y = 0; y < h - 1; y++)
		{
			for (var x = 0; x < w - 1; x++)
			{
				var z00 = Feet(x, y);
				var z10 = Feet(x + 1, y);
				var z01 = Feet(x, y + 1);
				var z11 = Feet(x + 1, y + 1);
				if (float.IsNaN(z00) || float.IsNaN(z10) || float.IsNaN(z01) || float.IsNaN(z11))
					continue;

				var c = 0;
				if (z00 >= levelFt) c |= 1;
				if (z10 >= levelFt) c |= 2;
				if (z11 >= levelFt) c |= 4;
				if (z01 >= levelFt) c |= 8;
				if (c == 0 || c == 15)
					continue;

				var top = LerpEdge(grid, x, y, x + 1, y, z00, z10, levelFt);
				var right = LerpEdge(grid, x + 1, y, x + 1, y + 1, z10, z11, levelFt);
				var bottom = LerpEdge(grid, x, y + 1, x + 1, y + 1, z01, z11, levelFt);
				var left = LerpEdge(grid, x, y, x, y + 1, z00, z01, levelFt);
				var eTop = new EdgeKey(0, y, x);
				var eRight = new EdgeKey(1, y, x + 1);
				var eBottom = new EdgeKey(0, y + 1, x);
				var eLeft = new EdgeKey(1, y, x);

				void Add(EdgeKey a, (double Lon, double Lat) pa, EdgeKey b, (double Lon, double Lat) pb) =>
					segments.Add((a, b, pa, pb));

				switch (c)
				{
					case 1: Add(eLeft, left, eTop, top); break;
					case 2: Add(eTop, top, eRight, right); break;
					case 3: Add(eLeft, left, eRight, right); break;
					case 4: Add(eRight, right, eBottom, bottom); break;
					case 5:
					{
						var avg = (z00 + z10 + z01 + z11) / 4;
						if (avg >= levelFt)
						{
							Add(eLeft, left, eBottom, bottom);
							Add(eTop, top, eRight, right);
						}
						else
						{
							Add(eLeft, left, eTop, top);
							Add(eRight, right, eBottom, bottom);
						}
						break;
					}
					case 6: Add(eTop, top, eBottom, bottom); break;
					case 7: Add(eLeft, left, eBottom, bottom); break;
					case 8: Add(eBottom, bottom, eLeft, left); break;
					case 9: Add(eTop, top, eBottom, bottom); break;
					case 10:
					{
						var avg = (z00 + z10 + z01 + z11) / 4;
						if (avg >= levelFt)
						{
							Add(eLeft, left, eTop, top);
							Add(eRight, right, eBottom, bottom);
						}
						else
						{
							Add(eLeft, left, eBottom, bottom);
							Add(eTop, top, eRight, right);
						}
						break;
					}
					case 11: Add(eRight, right, eBottom, bottom); break;
					case 12: Add(eLeft, left, eRight, right); break;
					case 13: Add(eTop, top, eRight, right); break;
					case 14: Add(eLeft, left, eTop, top); break;
				}
			}
		}

		return Stitch(segments);
	}

	static (double Lon, double Lat) LerpEdge(ElevationGrid grid, int x0, int y0, int x1, int y1, float z0, float z1, int level)
	{
		var t = Math.Abs(z1 - z0) < 1e-6 ? 0.5 : (level - z0) / (z1 - z0);
		t = Math.Clamp(t, 0, 1);
		var lon = grid.LonAt(x0) + (grid.LonAt(x1) - grid.LonAt(x0)) * t;
		var lat = grid.LatAt(y0) + (grid.LatAt(y1) - grid.LatAt(y0)) * t;
		return (lon, lat);
	}

	static List<List<(double Lon, double Lat)>> Stitch(
		List<(EdgeKey A, EdgeKey B, (double Lon, double Lat) Pa, (double Lon, double Lat) Pb)> segments)
	{
		var unused = new Dictionary<EdgeKey, List<int>>();
		void Link(EdgeKey key, int i)
		{
			if (!unused.TryGetValue(key, out var list))
			{
				list = [];
				unused[key] = list;
			}
			list.Add(i);
		}
		for (var i = 0; i < segments.Count; i++)
		{
			Link(segments[i].A, i);
			Link(segments[i].B, i);
		}

		var used = new bool[segments.Count];
		var lines = new List<List<(double Lon, double Lat)>>();

		int? Next(EdgeKey key, int current)
		{
			if (!unused.TryGetValue(key, out var list))
				return null;
			foreach (var i in list)
			{
				if (!used[i] && i != current)
					return i;
			}
			return null;
		}

		for (var i = 0; i < segments.Count; i++)
		{
			if (used[i]) continue;
			used[i] = true;
			var line = new List<(double Lon, double Lat)> { segments[i].Pa, segments[i].Pb };
			var start = segments[i].A;
			var end = segments[i].B;

			while (Next(end, -1) is { } n)
			{
				used[n] = true;
				var seg = segments[n];
				if (seg.A.Equals(end))
				{
					line.Add(seg.Pb);
					end = seg.B;
				}
				else
				{
					line.Add(seg.Pa);
					end = seg.A;
				}
			}

			while (Next(start, -1) is { } n)
			{
				used[n] = true;
				var seg = segments[n];
				if (seg.A.Equals(start))
				{
					line.Insert(0, seg.Pb);
					start = seg.B;
				}
				else
				{
					line.Insert(0, seg.Pa);
					start = seg.A;
				}
			}

			if (line.Count >= 2)
				lines.Add(Simplify(line));
		}

		return lines;
	}

	static List<(double Lon, double Lat)> Simplify(List<(double Lon, double Lat)> line)
	{
		if (line.Count <= 3)
			return line;
		var result = new List<(double Lon, double Lat)> { line[0] };
		for (var i = 1; i < line.Count - 1; i++)
		{
			var prev = result[^1];
			var cur = line[i];
			var next = line[i + 1];
			var dx1 = cur.Lon - prev.Lon;
			var dy1 = cur.Lat - prev.Lat;
			var dx2 = next.Lon - cur.Lon;
			var dy2 = next.Lat - cur.Lat;
			var cross = Math.Abs(dx1 * dy2 - dy1 * dx2);
			if (cross > 1e-14 || i % 3 == 0)
				result.Add(cur);
		}
		result.Add(line[^1]);
		return result;
	}

	readonly record struct EdgeKey(byte Kind, int Row, int Col);
	readonly record struct TiffTag(int Type, int Count, uint ValueOrOffset);

	static void ReadTiles(ReadOnlySpan<byte> tiff, Dictionary<int, TiffTag> tags, bool little, int width, int height, float[] meters)
	{
		var tileW = (int)ReadTagNumber(tiff, tags, 322, little);
		var tileH = (int)ReadTagNumber(tiff, tags, 323, little);
		var offsets = ReadTagNumbers(tiff, tags[324], little);
		var counts = ReadTagNumbers(tiff, tags[325], little);
		var tilesAcross = (width + tileW - 1) / tileW;
		var tilesDown = (height + tileH - 1) / tileH;
		if (offsets.Length < tilesAcross * tilesDown)
			throw new InvalidOperationException("GeoTIFF tile table is incomplete.");

		for (var ty = 0; ty < tilesDown; ty++)
		{
			for (var tx = 0; tx < tilesAcross; tx++)
			{
				var tileIndex = ty * tilesAcross + tx;
				var offset = (int)offsets[tileIndex];
				var byteCount = tileIndex < counts.Length ? (int)counts[tileIndex] : tileW * tileH * 4;
				// USGS returns empty tiles (offset 0, size 0) where 3DEP has no coverage.
				if (offset <= 0 || byteCount <= 0 || offset + Math.Min(byteCount, tileW * tileH * 4) > tiff.Length)
				{
					for (var row = 0; row < tileH; row++)
					{
						var y = ty * tileH + row;
						if (y >= height) break;
						for (var col = 0; col < tileW; col++)
						{
							var x = tx * tileW + col;
							if (x >= width) break;
							meters[y * width + x] = float.NaN;
						}
					}
					continue;
				}
				for (var row = 0; row < tileH; row++)
				{
					var y = ty * tileH + row;
					if (y >= height) break;
					for (var col = 0; col < tileW; col++)
					{
						var x = tx * tileW + col;
						if (x >= width) break;
						var src = offset + (row * tileW + col) * 4;
						meters[y * width + x] = ReadF32(tiff, src, little);
					}
				}
			}
		}
	}

	static void ReadStrips(ReadOnlySpan<byte> tiff, Dictionary<int, TiffTag> tags, bool little, int width, int height, float[] meters)
	{
		if (!tags.ContainsKey(273))
			throw new InvalidOperationException("GeoTIFF has no image data.");
		var offsets = ReadTagNumbers(tiff, tags[273], little);
		var rowsPerStrip = tags.ContainsKey(278) ? (int)ReadTagNumber(tiff, tags, 278, little) : height;
		if (rowsPerStrip <= 0) rowsPerStrip = height;
		var counts = tags.ContainsKey(279) ? ReadTagNumbers(tiff, tags[279], little) : [];

		var y = 0;
		for (var s = 0; s < offsets.Length && y < height; s++)
		{
			var rows = Math.Min(rowsPerStrip, height - y);
			var offset = (int)offsets[s];
			var need = rows * width * 4;
			if (counts.Length > s && counts[s] < need)
				throw new InvalidOperationException("GeoTIFF strip is truncated.");
			if (offset < 0 || offset + need > tiff.Length)
				throw new InvalidOperationException("GeoTIFF strip is truncated.");
			for (var row = 0; row < rows; row++)
			{
				for (var x = 0; x < width; x++)
					meters[(y + row) * width + x] = ReadF32(tiff, offset + (row * width + x) * 4, little);
			}
			y += rows;
		}
	}

	static bool TryReadGeoTransform(ReadOnlySpan<byte> tiff, Dictionary<int, TiffTag> tags, bool little,
		int width, int height, out double west, out double south, out double east, out double north)
	{
		west = south = east = north = 0;
		if (!tags.ContainsKey(33550) || !tags.ContainsKey(33922))
			return false;
		var scale = ReadTagDoubles(tiff, tags[33550], little);
		var tie = ReadTagDoubles(tiff, tags[33922], little);
		if (scale.Length < 2 || tie.Length < 6)
			return false;
		var originX = tie[3] - tie[0] * scale[0];
		var originY = tie[4] + tie[1] * scale[1];
		west = originX;
		north = originY;
		east = originX + width * scale[0];
		south = originY - height * scale[1];
		return east > west && north > south;
	}

	static uint ReadTagNumber(ReadOnlySpan<byte> tiff, Dictionary<int, TiffTag> tags, int tag, bool little)
	{
		if (!tags.TryGetValue(tag, out var t))
			throw new InvalidOperationException("GeoTIFF is missing tag " + tag);
		var values = ReadTagNumbers(tiff, t, little);
		if (values.Length == 0)
			throw new InvalidOperationException("GeoTIFF tag " + tag + " is empty");
		return values[0];
	}

	static uint[] ReadTagNumbers(ReadOnlySpan<byte> tiff, TiffTag tag, bool little)
	{
		var size = TypeSize(tag.Type);
		var total = size * tag.Count;
		var result = new uint[tag.Count];
		if (total <= 4)
		{
			for (var i = 0; i < tag.Count; i++)
			{
				if (tag.Type == 3)
				{
					// Inline SHORT values sit in the first two bytes of the 4-byte field.
					result[i] = little
						? (i == 0 ? tag.ValueOrOffset & 0xFFFF : tag.ValueOrOffset >> 16)
						: (i == 0 ? tag.ValueOrOffset >> 16 : tag.ValueOrOffset & 0xFFFF);
				}
				else
					result[i] = tag.ValueOrOffset;
			}
			return result;
		}

		var offset = (int)tag.ValueOrOffset;
		for (var i = 0; i < tag.Count; i++)
		{
			var at = offset + i * size;
			result[i] = tag.Type switch
			{
				3 => ReadU16(tiff, at, little),
				4 => ReadU32(tiff, at, little),
				_ => throw new InvalidOperationException("Unsupported TIFF integer type."),
			};
		}
		return result;
	}

	static double[] ReadTagDoubles(ReadOnlySpan<byte> tiff, TiffTag tag, bool little)
	{
		if (tag.Type != 12)
			throw new InvalidOperationException("Expected TIFF double values.");
		var offset = (int)tag.ValueOrOffset;
		var result = new double[tag.Count];
		for (var i = 0; i < tag.Count; i++)
			result[i] = ReadF64(tiff, offset + i * 8, little);
		return result;
	}

	static int TypeSize(int type) => type switch
	{
		1 or 2 or 6 or 7 => 1,
		3 or 8 => 2,
		4 or 9 or 11 => 4,
		5 or 10 or 12 => 8,
		_ => 1,
	};

	static ushort ReadU16(ReadOnlySpan<byte> data, int offset, bool little)
	{
		if (offset < 0 || offset + 2 > data.Length)
			throw new InvalidOperationException("GeoTIFF read past end of file.");
		return little
			? (ushort)(data[offset] | (data[offset + 1] << 8))
			: (ushort)((data[offset] << 8) | data[offset + 1]);
	}

	static uint ReadU32(ReadOnlySpan<byte> data, int offset, bool little)
	{
		if (offset < 0 || offset + 4 > data.Length)
			throw new InvalidOperationException("GeoTIFF read past end of file.");
		return little
			? (uint)(data[offset] | (data[offset + 1] << 8) | (data[offset + 2] << 16) | (data[offset + 3] << 24))
			: (uint)((data[offset] << 24) | (data[offset + 1] << 16) | (data[offset + 2] << 8) | data[offset + 3]);
	}

	static float ReadF32(ReadOnlySpan<byte> data, int offset, bool little)
	{
		var bits = ReadU32(data, offset, little);
		return BitConverter.Int32BitsToSingle(unchecked((int)bits));
	}

	static double ReadF64(ReadOnlySpan<byte> data, int offset, bool little)
	{
		if (offset < 0 || offset + 8 > data.Length)
			throw new InvalidOperationException("GeoTIFF read past end of file.");
		Span<byte> buf = stackalloc byte[8];
		data.Slice(offset, 8).CopyTo(buf);
		if (!little)
			buf.Reverse();
		if (!BitConverter.IsLittleEndian)
			buf.Reverse();
		return BitConverter.ToDouble(buf);
	}

	static byte[] EncodePng(int width, int height, byte[] rgba)
	{
		using var ms = new MemoryStream();
		ms.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
		Span<byte> ihdr = stackalloc byte[13];
		WriteU32Be(ihdr, 0, (uint)width);
		WriteU32Be(ihdr, 4, (uint)height);
		ihdr[8] = 8;
		ihdr[9] = 6;
		WriteChunk(ms, "IHDR"u8, ihdr);

		var raw = new byte[(width * 4 + 1) * height];
		for (var y = 0; y < height; y++)
		{
			var dest = y * (width * 4 + 1);
			raw[dest] = 0;
			Buffer.BlockCopy(rgba, y * width * 4, raw, dest + 1, width * 4);
		}

		using var compressed = new MemoryStream();
		compressed.WriteByte(0x78);
		compressed.WriteByte(0x01);
		using (var deflate = new DeflateStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
			deflate.Write(raw, 0, raw.Length);
		var adler = Adler32(raw);
		compressed.WriteByte((byte)(adler >> 24));
		compressed.WriteByte((byte)(adler >> 16));
		compressed.WriteByte((byte)(adler >> 8));
		compressed.WriteByte((byte)adler);
		WriteChunk(ms, "IDAT"u8, compressed.ToArray());
		WriteChunk(ms, "IEND"u8, ReadOnlySpan<byte>.Empty);
		return ms.ToArray();
	}

	static void WriteChunk(Stream stream, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
	{
		Span<byte> len = stackalloc byte[4];
		WriteU32Be(len, 0, (uint)data.Length);
		stream.Write(len);
		stream.Write(type);
		stream.Write(data);
		var crc = Crc32(type, data);
		Span<byte> crcBytes = stackalloc byte[4];
		WriteU32Be(crcBytes, 0, crc);
		stream.Write(crcBytes);
	}

	static void WriteU32Be(Span<byte> dest, int offset, uint value)
	{
		dest[offset] = (byte)(value >> 24);
		dest[offset + 1] = (byte)(value >> 16);
		dest[offset + 2] = (byte)(value >> 8);
		dest[offset + 3] = (byte)value;
	}

	static uint Adler32(ReadOnlySpan<byte> data)
	{
		uint a = 1, b = 0;
		foreach (var v in data)
		{
			a = (a + v) % 65521;
			b = (b + a) % 65521;
		}
		return (b << 16) | a;
	}

	static uint Crc32(ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
	{
		var crc = 0xFFFFFFFFu;
		foreach (var v in type)
			crc = Crc32Step(crc, v);
		foreach (var v in data)
			crc = Crc32Step(crc, v);
		return crc ^ 0xFFFFFFFFu;
	}

	static uint Crc32Step(uint crc, byte v)
	{
		crc ^= v;
		for (var i = 0; i < 8; i++)
			crc = (crc & 1) != 0 ? 0xEDB88320u ^ (crc >> 1) : crc >> 1;
		return crc;
	}
}
