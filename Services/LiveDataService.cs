using System.Text.RegularExpressions;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MapPoly.Models;

namespace MapPoly.Services;

/// <summary>Result of loading one data layer: GeoJSON ready for the map, and a short status line.</summary>
public sealed record GeoJsonResult(byte[] GeoJsonUtf8, int FeatureCount, string Status);

/// <summary>Hillshade and contours for the visible area, or a coverage message when 3DEP has no data.</summary>
public sealed record TopographyResult(
	bool HasCoverage,
	string Status,
	double West,
	double South,
	double East,
	double North,
	byte[] HillshadePng,
	byte[] ContoursGeoJson,
	int MinFt,
	int MaxFt,
	int IntervalFt,
	int IndexIntervalFt);

/// <summary>
/// Downloads live data. Everything is fetched here in .NET rather than inside the web view,
/// so the map page never runs into cross-origin (CORS) limits and services see a proper User-Agent.
/// </summary>
public sealed class LiveDataService
{
	readonly HttpClient _http;
	readonly AppSettings _settings;

	// Meshtastic's public map file covers the whole world, so it is cached and filtered per view.
	List<MeshNode>? _meshCache;
	string? _meshCacheUrl;
	DateTimeOffset _meshCacheTime;

	readonly ConcurrentDictionary<string, TopographyResult> _topoCache = new();
	readonly ConcurrentQueue<string> _topoCacheOrder = new();
	const int TopoCacheLimit = 16;

	public LiveDataService(HttpClient http, AppSettings settings)
	{
		_http = http;
		_settings = settings;
	}

	// ---------------------------------------------------------------- radar

	/// <summary>Builds a tile URL for the newest RainViewer radar frame.</summary>
	public async Task<string> GetRainViewerTileUrlAsync(LayerDefinition layer, CancellationToken ct)
	{
		using var doc = JsonDocument.Parse(await _http.GetByteArrayAsync(layer.Url, ct));
		var root = doc.RootElement;
		var host = root.GetProperty("host").GetString() ?? "https://tilecache.rainviewer.com";
		var past = root.GetProperty("radar").GetProperty("past");
		if (past.GetArrayLength() == 0)
			throw new InvalidOperationException("RainViewer returned no radar frames");
		var newest = past[past.GetArrayLength() - 1];
		var path = newest.GetProperty("path").GetString();
		// 256 px tiles, color scheme 2 (Universal Blue, the only one left on the free API), smoothed, with snow.
		return $"{host}{path}/256/{{z}}/{{x}}/{{y}}/2/1_1.png";
	}

	/// <summary>
	/// Recent radar frames covering the layer's time window (20 minutes by default).
	/// IEM NEXRAD publishes every 5 minutes; RainViewer publishes every 10 minutes.
	/// </summary>
	public async Task<RadarLoopResult> GetRadarLoopAsync(LayerDefinition layer, CancellationToken ct)
	{
		var window = TimeSpan.FromMinutes(Math.Max(1, layer.WindowMinutes ?? RadarLoop.DefaultWindowMinutes));
		var source = layer.RadarSource ?? "";
		IReadOnlyList<RadarFrame> frames;
		if (source.Equals("rainviewer", StringComparison.OrdinalIgnoreCase)
			|| layer.Url.Contains("rainviewer", StringComparison.OrdinalIgnoreCase))
			frames = await GetRainViewerLoopFramesAsync(layer, window, ct);
		else
			frames = await GetIemLoopFramesAsync(window, ct);

		if (frames.Count == 0)
			throw new InvalidOperationException("No radar frames in the last " + (int)window.TotalMinutes + " minutes");
		return new RadarLoopResult(frames, RadarLoop.StatusLine(frames));
	}

	async Task<IReadOnlyList<RadarFrame>> GetRainViewerLoopFramesAsync(LayerDefinition layer, TimeSpan window, CancellationToken ct)
	{
		var bytes = await _http.GetByteArrayAsync(layer.Url, ct);
		var parsed = RadarLoop.ParseRainViewerFrames(bytes);
		if (parsed.Count == 0)
			throw new InvalidOperationException("RainViewer returned no radar frames");
		return RadarLoop.SelectWindow(parsed, window);
	}

	async Task<IReadOnlyList<RadarFrame>> GetIemLoopFramesAsync(TimeSpan window, CancellationToken ct)
	{
		var steps = RadarLoop.IemStepCount(window);
		var times = new DateTimeOffset?[steps];
		var fetches = new Task[steps];
		for (var i = 0; i < steps; i++)
		{
			var step = i;
			fetches[step] = FetchIemValidAsync(step, times, ct);
		}
		await Task.WhenAll(fetches);

		DateTimeOffset newest;
		if (times[0] is { } current)
			newest = current;
		else
			newest = RadarLoop.FloorToCadence(DateTimeOffset.UtcNow, RadarLoop.IemCadenceMinutes);

		var frames = new List<RadarFrame>(steps);
		for (var i = steps - 1; i >= 0; i--)
		{
			var valid = times[i] ?? newest.AddMinutes(-RadarLoop.IemCadenceMinutes * i);
			frames.Add(new RadarFrame(valid.ToUnixTimeSeconds(), RadarLoop.IemTileUrl(valid)));
		}
		return RadarLoop.SelectWindow(frames, window);
	}

	async Task FetchIemValidAsync(int step, DateTimeOffset?[] times, CancellationToken ct)
	{
		try
		{
			var bytes = await _http.GetByteArrayAsync(RadarLoop.IemMetadataUrlForOffset(step), ct);
			if (RadarLoop.TryParseIemValidTime(bytes, out var valid))
				times[step] = valid;
		}
		catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
		{
			System.Diagnostics.Debug.WriteLine($"IEM radar metadata n0q_{step} failed: {ex.Message}");
		}
	}

	// ---------------------------------------------------------------- topography (USGS 3DEP)

	/// <summary>
	/// Bare-earth elevation from the USGS 3DEP ImageServer for the visible area.
	/// Hillshade comes from the server's tinted rendering; contours are traced from the raw DEM
	/// so index lines can be labeled in feet. Results are cached by a snapped request box.
	/// </summary>
	public async Task<TopographyResult> GetTopographyAsync(LayerDefinition layer, MapView view, CancellationToken ct)
	{
		_ = layer;
		var (west, south, east, north) = Topography.RequestBounds(view.West, view.South, view.East, view.North, view.Zoom);
		var (width, height) = Topography.RasterSize(west, south, east, north, view.Zoom);
		var key = Topography.CacheKey(west, south, east, north, view.Zoom, width, height);

		if (_topoCache.TryGetValue(key, out var cached)
			&& cached.HasCoverage
			&& Topography.Covers(cached.West, cached.South, cached.East, cached.North, view.West, view.South, view.East, view.North))
			return cached;

		foreach (var pair in _topoCache)
		{
			var existing = pair.Value;
			if (existing.HasCoverage
				&& pair.Key.StartsWith(view.Zoom.ToString(CultureInfo.InvariantCulture) + ":", StringComparison.Ordinal)
				&& Topography.Covers(existing.West, existing.South, existing.East, existing.North, view.West, view.South, view.East, view.North))
				return existing;
		}

		var demUrl = Topography.ExportUrl(west, south, east, north, width, height, "tiff", renderingRule: null, pixelType: "F32");
		var shadeUrl = Topography.ExportUrl(west, south, east, north, width, height, "png32", Topography.HillshadeRule, pixelType: null);

		var demTask = _http.GetByteArrayAsync(demUrl, ct);
		var shadeTask = DownloadHillshadeAsync(shadeUrl, ct);
		var demBytes = await demTask;
		var shadeBytes = await shadeTask;
		if (!Topography.LooksLikeTiff(demBytes))
			throw new InvalidOperationException("USGS 3DEP did not return elevation data");

		var grid = Topography.ParseGeoTiff(demBytes, west, south, east, north);
		if (grid.ValidCount < grid.Width * grid.Height * 0.08 || !grid.TryRangeMeters(out var minM, out var maxM))
		{
			var empty = new TopographyResult(false, "No 3DEP elevation here", west, south, east, north, [], [], 0, 0, 0, 0);
			RememberTopo(key, empty);
			return empty;
		}

		var rangeFt = Topography.ToFeet(maxM) - Topography.ToFeet(minM);
		var (interval, index) = Topography.ContourInterval(view.Zoom, rangeFt);
		var contours = Topography.BuildContours(grid, interval, index);
		var geojson = Topography.ContoursToGeoJson(contours);

		var shade = shadeBytes;
		if (shade is null || !Topography.LooksLikePng(shade))
			shade = Topography.RenderHillshadePng(grid);

		var result = new TopographyResult(
			true,
			Topography.StatusLine(grid, contours),
			grid.West,
			grid.South,
			grid.East,
			grid.North,
			shade,
			geojson,
			(int)Math.Round(Topography.ToFeet(minM)),
			(int)Math.Round(Topography.ToFeet(maxM)),
			contours.IntervalFt,
			contours.IndexIntervalFt);
		RememberTopo(key, result);
		return result;
	}

	async Task<byte[]?> DownloadHillshadeAsync(string url, CancellationToken ct)
	{
		try
		{
			return await _http.GetByteArrayAsync(url, ct);
		}
		catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
		{
			System.Diagnostics.Debug.WriteLine("3DEP hillshade failed: " + ex.Message);
			return null;
		}
	}

	void RememberTopo(string key, TopographyResult result)
	{
		_topoCache[key] = result;
		_topoCacheOrder.Enqueue(key);
		while (_topoCache.Count > TopoCacheLimit && _topoCacheOrder.TryDequeue(out var old))
			_topoCache.TryRemove(old, out _);
	}

	// ---------------------------------------------------------------- GeoJSON layers

	static readonly Regex SincePattern = new(@"\{since:(\d{1,5})h\}", RegexOptions.CultureInvariant);

	public async Task<GeoJsonResult> GetGeoJsonAsync(LayerDefinition layer, MapView view, CancellationToken ct)
	{
		if (layer.Kind == "meshtastic")
			return await GetMeshtasticAsync(layer, view, ct);
		if (layer.Kind == "stations")
			return await GetStationsAsync(layer, view, ct);
		if (layer.Kind == "madis")
			return await GetMadisAsync(layer, view, ct);

		var url = layer.Url.Replace("{bbox}", Uri.EscapeDataString(view.ToBboxParameter()), StringComparison.Ordinal);
		// {since:24h} = that many hours ago, as a UTC time, for services that take a start time.
		url = SincePattern.Replace(url, m => Uri.EscapeDataString(
			DateTimeOffset.UtcNow.AddHours(-int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture))
				.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture)));
		using var request = new HttpRequestMessage(HttpMethod.Get, url);
		request.Headers.Accept.ParseAdd("application/geo+json, application/json;q=0.9");
		using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
		response.EnsureSuccessStatusCode();
		var bytes = await response.Content.ReadAsByteArrayAsync(ct);

		var root = JsonNode.Parse(bytes) as JsonObject
			?? throw new InvalidOperationException("Not a GeoJSON object");

		// ArcGIS reports query problems inside a 200 response.
		if (root["error"] is JsonObject err)
			throw new InvalidOperationException(err["message"]?.GetValue<string>() ?? "Service error");

		// Detach the features so they can be placed in a new, smaller collection.
		var features = root["features"] as JsonArray ?? new JsonArray();
		root.Remove("features");
		if (layer.Style == "nwsAlerts")
			features = SlimNwsAlerts(features);

		var exceeded = IsTrue((root["properties"] as JsonObject)?["exceededTransferLimit"])
			|| IsTrue(root["exceededTransferLimit"]);

		var fc = new JsonObject
		{
			["type"] = "FeatureCollection",
			["features"] = features,
		};
		var count = features.Count;
		var status = count == 1 ? "1 item" : $"{count:N0} items";
		if (exceeded)
			status += " (zoom in for all)";
		return new GeoJsonResult(Encoding.UTF8.GetBytes(fc.ToJsonString()), count, status);
	}

	/// <summary>
	/// NWS returns every active alert, many of them without a drawn shape (zone-based).
	/// Keep the ones with a shape, and only the fields the map shows.
	/// </summary>
	static JsonArray SlimNwsAlerts(JsonArray features)
	{
		string[] keep = ["event", "severity", "urgency", "certainty", "areaDesc", "headline", "description",
			"instruction", "effective", "expires", "ends", "senderName"];
		var result = new JsonArray();
		foreach (var f in features)
		{
			if (f is not JsonObject feature || feature["geometry"] is not JsonObject geometry)
				continue;
			var props = feature["properties"] as JsonObject;
			var slim = new JsonObject();
			if (props is not null)
			{
				foreach (var k in keep)
				{
					if (props[k] is JsonNode v)
					{
						var copy = v.DeepClone();
						if (k is "description" or "instruction" && copy.GetValueKind() == JsonValueKind.String)
						{
							var s = copy.GetValue<string>();
							if (s.Length > 1200)
								copy = s[..1200] + "…";
						}
						slim[k] = copy;
					}
				}
			}
			result.Add(new JsonObject
			{
				["type"] = "Feature",
				["geometry"] = geometry.DeepClone(),
				["properties"] = slim,
			});
		}
		return result;
	}

	// ---------------------------------------------------------------- IEM weather stations

	sealed record StationPoint(double Lat, double Lon, JsonObject Properties);

	readonly ConcurrentDictionary<string, (DateTimeOffset Time, List<StationPoint> Points)> _stationCache = new();

	/// <summary>
	/// Current observations from the Iowa Environmental Mesonet currents service (the whole US),
	/// cached and cut down to the stations near the visible map area.
	/// </summary>
	async Task<GeoJsonResult> GetStationsAsync(LayerDefinition layer, MapView view, CancellationToken ct)
	{
		var maxAge = TimeSpan.FromSeconds(Math.Max(60, (layer.RefreshSeconds ?? 600) - 5));
		if (!_stationCache.TryGetValue(layer.Url, out var cached) || DateTimeOffset.UtcNow - cached.Time > maxAge)
		{
			var bytes = await _http.GetByteArrayAsync(layer.Url, ct);
			cached = (DateTimeOffset.UtcNow, ParseIemStations(bytes));
			_stationCache[layer.Url] = cached;
		}

		const int maxOnMap = 3000;
		var features = new JsonArray();
		foreach (var p in cached.Points)
		{
			if (!view.Contains(p.Lat, p.Lon) || features.Count >= maxOnMap)
				continue;
			features.Add(new JsonObject
			{
				["type"] = "Feature",
				["geometry"] = new JsonObject
				{
					["type"] = "Point",
					["coordinates"] = new JsonArray(Math.Round(p.Lon, 5), Math.Round(p.Lat, 5)),
				},
				["properties"] = p.Properties.DeepClone(),
			});
		}

		var fc = new JsonObject { ["type"] = "FeatureCollection", ["features"] = features };
		var status = $"{features.Count:N0} here, {cached.Points.Count:N0} reporting";
		return new GeoJsonResult(Encoding.UTF8.GetBytes(fc.ToJsonString()), features.Count, status);
	}

	// ---------------------------------------------------------------- CWOP (NOAA MADIS)

	// MADIS can take a minute or more to answer, longer than the shared client allows.
	static readonly HttpClient SlowHttp = CreateSlowHttpClient();
	static readonly Regex HtmlTag = new("<[^>]*>", RegexOptions.CultureInvariant);
	static readonly Regex MadisDate = new(@"^\d{2}/\d{2}/\d{4}$", RegexOptions.CultureInvariant);

	static HttpClient CreateSlowHttpClient()
	{
		var http = CreateHttpClient();
		http.Timeout = TimeSpan.FromSeconds(150);
		return http;
	}

	/// <summary>
	/// Citizen Weather Observer Program stations from NOAA MADIS's public surface query
	/// (provider APRSWXNET, which MADIS lists as unrestricted). The area asked for is the
	/// visible map plus a margin. Readings are converted to the units the stations style uses.
	/// Placeholders in the URL: {south} {west} {north} {east}.
	/// The query asks for every record MADIS received in the last hour (timefilter=1, recwin=4)
	/// rather than records observed in the last hour: CWOP reports reach MADIS 15 to 60 minutes
	/// late, so an observation-time window comes back nearly empty. The newest per station is kept.
	/// </summary>
	async Task<GeoJsonResult> GetMadisAsync(LayerDefinition layer, MapView view, CancellationToken ct)
	{
		var box = view.ToBboxParameter().Split(',');   // west,south,east,north
		var url = layer.Url
			.Replace("{west}", box[0], StringComparison.Ordinal)
			.Replace("{south}", box[1], StringComparison.Ordinal)
			.Replace("{east}", box[2], StringComparison.Ordinal)
			.Replace("{north}", box[3], StringComparison.Ordinal);
		var text = await SlowHttp.GetStringAsync(url, ct);

		var requested = Regex.Matches(layer.Url, @"[?&]nvars=([A-Za-z0-9]+)").Select(m => m.Groups[1].Value).ToList();
		var points = ParseMadisCsv(text, requested);
		const int maxOnMap = 3000;
		var features = new JsonArray();
		foreach (var p in points)
		{
			if (features.Count >= maxOnMap)
				break;
			features.Add(new JsonObject
			{
				["type"] = "Feature",
				["geometry"] = new JsonObject
				{
					["type"] = "Point",
					["coordinates"] = new JsonArray(Math.Round(p.Lon, 5), Math.Round(p.Lat, 5)),
				},
				["properties"] = p.Properties,
			});
		}
		var fc = new JsonObject { ["type"] = "FeatureCollection", ["features"] = features };
		var status = features.Count switch
		{
			0 => "No reports here in the last hour",
			1 => "1 station",
			_ => $"{features.Count:N0} stations",
		};
		return new GeoJsonResult(Encoding.UTF8.GetBytes(fc.ToJsonString()), features.Count, status);
	}

	/// <summary>
	/// Reads MADIS CSV output (it may arrive wrapped in HTML). The header line starts with STAID;
	/// columns are found by name. Missing values are -99999. Units are SI: K, m/s, Pa, m.
	/// Keeps the newest report per station.
	/// </summary>
	static List<StationPoint> ParseMadisCsv(string text, IReadOnlyList<string> requestedVars)
	{
		// Work on comma-separated cells across the whole reply, so it doesn't matter whether
		// records sit on their own lines. Every record starts with a station id followed by a date.
		text = HtmlTag.Replace(text, " ");
		var tokens = text.Replace("\r", "", StringComparison.Ordinal).Replace('\n', ',').Split(',')
			.Select(t => t.Trim()).ToArray();
		static bool IsDate(string t) => MadisDate.IsMatch(t);

		var recordStarts = new List<int>();
		for (var i = 0; i + 1 < tokens.Length; i++)
			if (tokens[i].Length > 0 && IsDate(tokens[i + 1]))
				recordStarts.Add(i);

		string[] header;
		var headerAt = Array.FindIndex(tokens, t => t.EndsWith("STAID", StringComparison.Ordinal));
		if (headerAt >= 0)
		{
			var stop = recordStarts.FirstOrDefault(i => i > headerAt, tokens.Length);
			header = tokens[headerAt..stop].Where(t => t.Length > 0).ToArray();
			header[0] = "STAID";
		}
		else
		{
			// CSV without a header line: the columns are the fixed ones, then the variables asked for.
			header = ["STAID", "OBDATE", "OBTIME", "PVDR", "SUBPVDR", .. requestedVars];
		}

		if (recordStarts.Count == 0)
		{
			var gist = Regex.Replace(text, @"\s+", " ").Trim();
			if (headerAt >= 0 || gist.Length == 0 || gist.Contains("No observations", StringComparison.OrdinalIgnoreCase)
				|| gist.Contains("no data", StringComparison.OrdinalIgnoreCase))
				return [];
			// Show the start of the reply in the layer's status line, so a problem can be read off the phone.
			throw new InvalidOperationException("MADIS replied: " + (gist.Length > 70 ? gist[..70] + "…" : gist));
		}

		int Col(string name) => Array.IndexOf(header, name);
		int iId = Col("STAID"), iDate = Col("OBDATE"), iTime = Col("OBTIME"), iLat = Col("LAT"), iLon = Col("LON"),
			iT = Col("T"), iTd = Col("TD"), iRh = Col("RH"), iDd = Col("DD"), iFf = Col("FF"), iGust = Col("FFGUST"),
			iAlt = Col("ALTSE"), iPcp = Col("PCP1H"), iElev = Col("ELEV");
		if (iId < 0 || iLat < 0 || iLon < 0)
			throw new InvalidOperationException("MADIS reply is missing station positions");

		var newest = new Dictionary<string, (DateTimeOffset When, StationPoint Point)>(StringComparer.Ordinal);
		foreach (var startAt in recordStarts)
		{
			if (startAt + iLon >= tokens.Length || startAt + iLat >= tokens.Length)
				continue;
			var cells = tokens.AsSpan(startAt, Math.Min(header.Length, tokens.Length - startAt)).ToArray();
			string Cell(int idx) => idx >= 0 && idx < cells.Length ? cells[idx] : "";
			double? Num(int idx)
			{
				if (!double.TryParse(Cell(idx), NumberStyles.Float, CultureInfo.InvariantCulture, out var v)
					|| double.IsNaN(v) || v <= -9999)
					return null;
				return v;
			}

			var id = Cell(iId);
			if (id.Length == 0 || Num(iLat) is not { } lat || Num(iLon) is not { } lon)
				continue;
			if (lat is < -90 or > 90 || lon is < -180 or > 180)
				continue;

			var when = DateTimeOffset.MinValue;
			if (DateTime.TryParseExact(Cell(iDate) + " " + Cell(iTime), "MM/dd/yyyy HH:mm", CultureInfo.InvariantCulture,
				    DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var dt))
				when = new DateTimeOffset(dt, TimeSpan.Zero);
			if (newest.TryGetValue(id, out var existing) && existing.When >= when)
				continue;

			static double R(double v, int digits) => Math.Round(v, digits);
			var props = new JsonObject { ["station"] = id, ["name"] = "CWOP station " + id, ["network"] = "CWOP" };
			if (when != DateTimeOffset.MinValue)
				props["utc_valid"] = when.ToString("yyyy-MM-dd'T'HH:mm'Z'", CultureInfo.InvariantCulture);
			if (Num(iT) is { } k && k > 150 && k < 350)
				props["tmpf"] = R((k - 273.15) * 9 / 5 + 32, 1);
			if (Num(iTd) is { } kd && kd > 150 && kd < 350)
				props["dwpf"] = R((kd - 273.15) * 9 / 5 + 32, 1);
			if (Num(iRh) is { } rh && rh is >= 0 and <= 100)
				props["relh"] = R(rh, 0);
			if (Num(iFf) is { } ff && ff >= 0 && ff < 120)
				props["sknt"] = R(ff * 1.943844, 1);
			if (Num(iDd) is { } dd && dd is >= 0 and <= 360)
				props["drct"] = R(dd, 0);
			if (Num(iGust) is { } g && g >= 0 && g < 150)
				props["gust"] = R(g * 1.943844, 1);
			if (Num(iAlt) is { } pa && pa > 80000 && pa < 110000)
				props["alti"] = R(pa / 3386.389, 2);
			if (Num(iPcp) is { } pm && pm >= 0 && pm < 1)
				props["phour"] = R(pm * 39.3701, 2);
			if (Num(iElev) is { } elev)
				props["elev_ft"] = R(elev * 3.28084, 0);

			newest[id] = (when, new StationPoint(lat, lon, props));
		}
		return newest.Values.Select(v => v.Point).ToList();
	}

	static List<StationPoint> ParseIemStations(byte[] json)
	{
		string[] keep = ["station", "name", "state", "network", "utc_valid", "tmpf", "dwpf", "relh", "feel",
			"sknt", "drct", "gust", "vsby", "alti", "mslp", "pday", "phour", "max_tmpf", "min_tmpf",
			"max_gust", "snow", "snowd", "wxcodes", "skyc1", "skyl1", "tsf0", "rwis_subf"];

		var result = new List<StationPoint>();
		using var doc = JsonDocument.Parse(json);
		if (!doc.RootElement.TryGetProperty("features", out var features) || features.ValueKind != JsonValueKind.Array)
			throw new InvalidOperationException("Unexpected station data format");

		foreach (var f in features.EnumerateArray())
		{
			if (!f.TryGetProperty("geometry", out var g) || g.ValueKind != JsonValueKind.Object
				|| !g.TryGetProperty("coordinates", out var c) || c.ValueKind != JsonValueKind.Array || c.GetArrayLength() < 2
				|| c[0].ValueKind != JsonValueKind.Number || c[1].ValueKind != JsonValueKind.Number)
				continue;
			var lon = c[0].GetDouble();
			var lat = c[1].GetDouble();

			var props = new JsonObject();
			if (f.TryGetProperty("properties", out var p) && p.ValueKind == JsonValueKind.Object)
			{
				foreach (var k in keep)
				{
					if (!p.TryGetProperty(k, out var v))
						continue;
					if (v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d) && double.IsFinite(d))
						props[k] = Math.Round(d, 2);
					else if (v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s && s != "NaN")
						props[k] = s;
				}
				if (!props.ContainsKey("station") && f.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String)
					props["station"] = id.GetString();
			}
			result.Add(new StationPoint(lat, lon, props));
		}
		return result;
	}

	// ---------------------------------------------------------------- Meshtastic

	sealed record MeshNode(string Id, double Lat, double Lon, long LastSeen, JsonObject Properties);

	async Task<GeoJsonResult> GetMeshtasticAsync(LayerDefinition layer, MapView view, CancellationToken ct)
	{
		var url = _settings.MeshtasticNodesUrl;
		if (string.IsNullOrWhiteSpace(url))
			url = layer.Url;

		var maxAge = TimeSpan.FromSeconds(Math.Max(60, (layer.RefreshSeconds ?? 300) - 5));
		if (_meshCache is null || _meshCacheUrl != url || DateTimeOffset.UtcNow - _meshCacheTime > maxAge)
		{
			var bytes = await _http.GetByteArrayAsync(url, ct);
			_meshCache = ParseMeshmapNodes(bytes);
			_meshCacheUrl = url;
			_meshCacheTime = DateTimeOffset.UtcNow;
		}

		var cutoff = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - _settings.MeshtasticMaxAgeHours * 3600L;
		var features = new JsonArray();
		var recent = 0;
		const int maxOnMap = 5000;
		foreach (var node in _meshCache)
		{
			if (node.LastSeen < cutoff)
				continue;
			recent++;
			if (!view.Contains(node.Lat, node.Lon) || features.Count >= maxOnMap)
				continue;
			features.Add(new JsonObject
			{
				["type"] = "Feature",
				["geometry"] = new JsonObject
				{
					["type"] = "Point",
					["coordinates"] = new JsonArray(Math.Round(node.Lon, 6), Math.Round(node.Lat, 6)),
				},
				["properties"] = node.Properties.DeepClone(),
			});
		}

		var fc = new JsonObject { ["type"] = "FeatureCollection", ["features"] = features };
		var status = $"{features.Count:N0} here, {recent:N0} heard in {_settings.MeshtasticMaxAgeHours} h";
		return new GeoJsonResult(Encoding.UTF8.GetBytes(fc.ToJsonString()), features.Count, status);
	}

	/// <summary>
	/// Reads the meshmap.net nodes.json format: an object keyed by node number, positions as
	/// integers in 1e-7 degrees, and "seenBy" holding unix times per MQTT topic.
	/// </summary>
	static List<MeshNode> ParseMeshmapNodes(byte[] json)
	{
		var result = new List<MeshNode>();
		using var doc = JsonDocument.Parse(json);
		if (doc.RootElement.ValueKind != JsonValueKind.Object)
			throw new InvalidOperationException("Unexpected Meshtastic node list format");

		string[] copyStrings = ["longName", "shortName", "hwModel", "role", "fwVersion", "region", "modemPreset"];
		string[] copyNumbers = ["altitude", "batteryLevel", "voltage", "temperature", "relativeHumidity", "barometricPressure"];

		foreach (var entry in doc.RootElement.EnumerateObject())
		{
			var n = entry.Value;
			if (n.ValueKind != JsonValueKind.Object)
				continue;
			if (!TryGetDouble(n, "latitude", out var latI) || !TryGetDouble(n, "longitude", out var lonI))
				continue;
			if (latI == 0 && lonI == 0)
				continue;
			var lat = latI / 1e7;
			var lon = lonI / 1e7;
			if (lat is < -90 or > 90 || lon is < -180 or > 180)
				continue;

			long lastSeen = 0;
			if (n.TryGetProperty("seenBy", out var seenBy) && seenBy.ValueKind == JsonValueKind.Object)
			{
				foreach (var s in seenBy.EnumerateObject())
				{
					if (s.Value.ValueKind == JsonValueKind.Number && s.Value.TryGetInt64(out var t) && t > lastSeen)
						lastSeen = t;
				}
			}

			var id = "!" + (uint.TryParse(entry.Name, NumberStyles.Integer, CultureInfo.InvariantCulture, out var num)
				? num.ToString("x8", CultureInfo.InvariantCulture)
				: entry.Name);

			var props = new JsonObject { ["id"] = id, ["lastSeen"] = lastSeen };
			foreach (var k in copyStrings)
			{
				if (n.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s)
					props[k] = s;
			}
			foreach (var k in copyNumbers)
			{
				if (TryGetDouble(n, k, out var d) && d != 0)
					props[k] = Math.Round(d, 2);
			}
			if (n.TryGetProperty("neighbors", out var nb) && nb.ValueKind == JsonValueKind.Object)
				props["neighborCount"] = nb.EnumerateObject().Count();

			result.Add(new MeshNode(id, lat, lon, lastSeen, props));
		}
		return result;
	}

	static bool IsTrue(JsonNode? node) =>
		node is JsonValue v && v.GetValueKind() == JsonValueKind.True;

	static bool TryGetDouble(JsonElement obj, string name, out double value)
	{
		value = 0;
		return obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out value);
	}

	public static HttpClient CreateHttpClient()
	{
		var handler = new HttpClientHandler
		{
			AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
		};
		var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(45) };
		// api.weather.gov requires a User-Agent that identifies the app.
		http.DefaultRequestHeaders.UserAgent.ParseAdd("MapPoly/1.0 (+https://github.com/KabLabMakerSpace/MapPoly)");
		return http;
	}
}
