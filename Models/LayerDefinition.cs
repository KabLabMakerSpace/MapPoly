using System.Text.Json;
using System.Text.Json.Serialization;

namespace MapPoly.Models;

/// <summary>One entry of Resources/Raw/layers.json. See docs/LAYERS.md.</summary>
public sealed class LayerDefinition
{
	public string Id { get; set; } = "";
	public string Name { get; set; } = "";
	public string Group { get; set; } = "";

	/// <summary>base, tile, rainviewer, radarloop, geojson, meshtastic, stations, madis or topography.</summary>
	public string Kind { get; set; } = "tile";

	public string Url { get; set; } = "";

	/// <summary>For radarloop: <c>iem</c> (US NEXRAD, 5-minute frames) or <c>rainviewer</c> (worldwide, 10-minute frames).</summary>
	public string? RadarSource { get; set; }

	/// <summary>For radarloop: how far back the animation covers. Defaults to 20 minutes.</summary>
	public int? WindowMinutes { get; set; }
	public string? Subdomains { get; set; }
	public string? Attribution { get; set; }
	public string? Style { get; set; }
	public double? Opacity { get; set; }
	public int? MaxNativeZoom { get; set; }
	public int? ZIndex { get; set; }

	/// <summary>Only fetch data when the map is zoomed in at least this far.</summary>
	public int? MinZoom { get; set; }

	/// <summary>How often live data is reloaded while the layer is on.</summary>
	public int? RefreshSeconds { get; set; }

	/// <summary>The URL contains {bbox}, or the data is filtered to the visible area.</summary>
	public bool UsesBbox { get; set; }

	/// <summary>Name of the API key this layer needs (for example OpenWeatherMap).</summary>
	public string? RequiresKey { get; set; }

	public bool DefaultOn { get; set; }

	/// <summary>Optional color key shown while the layer is on.</summary>
	public LegendDefinition? Legend { get; set; }

	[JsonIgnore] public bool IsBase => Kind == "base";
}

public sealed class LegendDefinition
{
	public string Title { get; set; } = "";
	public List<LegendStop> Stops { get; set; } = new();
	public string? Note { get; set; }
}

public sealed class LegendStop
{
	public string Label { get; set; } = "";
	public string Color { get; set; } = "";
}

public sealed class LayerCatalog
{
	public string? Comment { get; set; }
	public List<LayerDefinition> Layers { get; set; } = new();
}

/// <summary>What the map page needs to draw a raster layer.</summary>
public sealed class TileLayerSpec
{
	public string Id { get; set; } = "";
	public string Url { get; set; } = "";
	public string Group { get; set; } = "";
	public string? Subdomains { get; set; }
	public string? Attribution { get; set; }
	public double? Opacity { get; set; }
	public int? MaxNativeZoom { get; set; }
	public int? ZIndex { get; set; }
}

/// <summary>One timestamped radar tile frame in a loop.</summary>
public sealed class RadarLoopFrameSpec
{
	public string Url { get; set; } = "";
	public long Time { get; set; }
}

/// <summary>Hillshade image and contour lines for the topography overlay.</summary>
public sealed class TopographySpec
{
	public string Id { get; set; } = "";
	public string? Attribution { get; set; }
	public double Opacity { get; set; } = 0.62;
	public double West { get; set; }
	public double South { get; set; }
	public double East { get; set; }
	public double North { get; set; }
	public string HillshadePngBase64 { get; set; } = "";
	public string ContoursGeoJsonBase64 { get; set; } = "";
	public int MinFt { get; set; }
	public int MaxFt { get; set; }
	public int IntervalFt { get; set; }
	public int IndexIntervalFt { get; set; }
}

/// <summary>What the map page needs to animate a radar loop.</summary>
public sealed class RadarLoopSpec
{
	public string Id { get; set; } = "";
	public string Group { get; set; } = "";
	public string? Attribution { get; set; }
	public double? Opacity { get; set; }
	public int? MaxNativeZoom { get; set; }
	public int? ZIndex { get; set; }
	public int FrameMs { get; set; } = 550;
	public int HoldNewestTicks { get; set; } = 2;
	public List<RadarLoopFrameSpec> Frames { get; set; } = new();
}

/// <summary>Optional settings bundled with the app (Resources/Raw/appsettings.json).</summary>
public sealed class BundledSettings
{
	public string? OpenWeatherMapApiKey { get; set; }
	public string? MeshtasticNodesUrl { get; set; }
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web,
	DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
	ReadCommentHandling = System.Text.Json.JsonCommentHandling.Skip,
	AllowTrailingCommas = true)]
[JsonSerializable(typeof(LayerCatalog))]
[JsonSerializable(typeof(TileLayerSpec))]
[JsonSerializable(typeof(RadarLoopSpec))]
[JsonSerializable(typeof(TopographySpec))]
[JsonSerializable(typeof(BundledSettings))]
[JsonSerializable(typeof(LegendDefinition))]
internal sealed partial class MapPolyJsonContext : JsonSerializerContext
{
}
