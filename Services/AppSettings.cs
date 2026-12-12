using System.Text.Json;
using MapPoly.Models;

namespace MapPoly.Services;

/// <summary>
/// User settings. Values typed in the app's Settings page win; otherwise the optional
/// Resources/Raw/appsettings.json bundled at build time is used.
/// </summary>
public sealed class AppSettings
{
	public const string DefaultMeshtasticUrl = "https://meshmap.net/nodes.json";

	BundledSettings _bundled = new();
	bool _loaded;

	public async Task LoadAsync()
	{
		if (_loaded)
			return;
		_loaded = true;
		try
		{
			await using var stream = await FileSystem.OpenAppPackageFileAsync("appsettings.json");
			_bundled = await JsonSerializer.DeserializeAsync(stream, MapPolyJsonContext.Default.BundledSettings) ?? new();
		}
		catch (Exception ex)
		{
			System.Diagnostics.Debug.WriteLine($"appsettings.json not loaded: {ex.Message}");
		}
	}

	public string OpenWeatherMapApiKey
	{
		get => FirstNonEmpty(Preferences.Default.Get("owmApiKey", ""), _bundled.OpenWeatherMapApiKey);
		set => Preferences.Default.Set("owmApiKey", value?.Trim() ?? "");
	}

	/// <summary>The key typed in Settings only (not the bundled one), for showing in the Settings page.</summary>
	public string OpenWeatherMapApiKeyOverride => Preferences.Default.Get("owmApiKey", "");

	public bool HasBundledOpenWeatherMapKey => !string.IsNullOrWhiteSpace(_bundled.OpenWeatherMapApiKey);

	public string MeshtasticNodesUrl
	{
		get => FirstNonEmpty(Preferences.Default.Get("meshtasticUrl", ""), _bundled.MeshtasticNodesUrl, DefaultMeshtasticUrl);
		set => Preferences.Default.Set("meshtasticUrl", value?.Trim() ?? "");
	}

	/// <summary>Hide Meshtastic nodes not heard from for longer than this.</summary>
	public int MeshtasticMaxAgeHours
	{
		get => Math.Clamp(Preferences.Default.Get("meshtasticMaxAgeHours", 24), 1, 24 * 14);
		set => Preferences.Default.Set("meshtasticMaxAgeHours", Math.Clamp(value, 1, 24 * 14));
	}

	public string? GetApiKey(string? keyName) => keyName switch
	{
		null or "" => null,
		"OpenWeatherMap" => NullIfEmpty(OpenWeatherMapApiKey),
		_ => null,
	};

	public string BaseLayerId
	{
		get => Preferences.Default.Get("baseLayer", "");
		set => Preferences.Default.Set("baseLayer", value);
	}

	public bool IsLayerOn(LayerDefinition layer) => Preferences.Default.Get("layer." + layer.Id, layer.DefaultOn);

	public void SetLayerOn(LayerDefinition layer, bool on) => Preferences.Default.Set("layer." + layer.Id, on);

	public (double Lat, double Lon, int Zoom)? LastView
	{
		get
		{
			var z = Preferences.Default.Get("view.zoom", -1);
			if (z < 0)
				return null;
			return (Preferences.Default.Get("view.lat", 41.88), Preferences.Default.Get("view.lon", -87.63), z);
		}
		set
		{
			if (value is not { } v)
				return;
			Preferences.Default.Set("view.lat", v.Lat);
			Preferences.Default.Set("view.lon", v.Lon);
			Preferences.Default.Set("view.zoom", v.Zoom);
		}
	}

	static string FirstNonEmpty(params string?[] values) =>
		values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim() ?? "";

	static string? NullIfEmpty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;
}
