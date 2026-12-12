using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MapPoly.Models;

namespace MapPoly.Services;

/// <summary>Result of loading one data layer: GeoJSON ready for the map, and a short status line.</summary>
public sealed record GeoJsonResult(byte[] GeoJsonUtf8, int FeatureCount, string Status);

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

	// ---------------------------------------------------------------- GeoJSON layers

	public async Task<GeoJsonResult> GetGeoJsonAsync(LayerDefinition layer, MapView view, CancellationToken ct)
	{
		if (layer.Kind == "meshtastic")
			return await GetMeshtasticAsync(layer, view, ct);

		var url = layer.Url.Replace("{bbox}", Uri.EscapeDataString(view.ToBboxParameter()), StringComparison.Ordinal);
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
