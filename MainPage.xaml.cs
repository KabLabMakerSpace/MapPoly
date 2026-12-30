using System.Globalization;
using System.Text;
using System.Text.Json;
using MapPoly.Models;
using MapPoly.Services;

namespace MapPoly;

public partial class MainPage : ContentPage
{
	const string MapBaseUrl = "https://kablabmakerspace.github.io/MapPoly/";

	readonly LayerCatalogService _catalog;
	readonly AppSettings _settings;
	readonly LiveDataService _data;

	readonly List<LayerState> _states = new();
	IDispatcherTimer? _timer;
	bool _initialized;
	bool _mapReady;
	bool _ticking;
	MapView? _view;
	DateTimeOffset? _lastUpdate;

	sealed class LayerState
	{
		public required LayerDefinition Def { get; init; }
		public bool On { get; set; }
		public bool Loading { get; set; }
		public bool ReloadRequested { get; set; } = true;
		public DateTimeOffset LastLoad { get; set; } = DateTimeOffset.MinValue;
		public MapView? LoadedFor { get; set; }
		public Label? StatusLabel { get; set; }
		public Switch? Toggle { get; set; }
		public RadioButton? Radio { get; set; }

		public bool IsData => Def.Kind is "geojson" or "meshtastic" or "stations" or "madis" or "topography";
	}

	public MainPage(LayerCatalogService catalog, AppSettings settings, LiveDataService data)
	{
		InitializeComponent();
		Map.Navigating += OnMapNavigating;
		_catalog = catalog;
		_settings = settings;
		_data = data;
	}

	// ------------------------------------------------------------------ lifecycle

	protected override async void OnAppearing()
	{
		base.OnAppearing();
		try
		{
			if (!_initialized)
			{
				_initialized = true;
				await InitializeAsync();
			}
			else
			{
				// Back from Settings: anything that depends on a key or the Meshtastic source reloads.
				foreach (var s in _states.Where(s => s.On && (s.Def.RequiresKey is not null || s.Def.Kind == "meshtastic")))
					s.ReloadRequested = true;
			}
			_timer?.Start();
		}
		catch (Exception ex)
		{
			StatusLabel.Text = "Couldn't start the map: " + ex.Message;
		}
	}

	protected override void OnDisappearing()
	{
		base.OnDisappearing();
		_timer?.Stop();
	}

	protected override bool OnBackButtonPressed()
	{
		if (LayerPanel.IsVisible)
		{
			LayerPanel.IsVisible = false;
			return true;
		}
		return base.OnBackButtonPressed();
	}

	async Task InitializeAsync()
	{
		await _settings.LoadAsync();
		var layers = await _catalog.GetLayersAsync();

		var baseId = _settings.BaseLayerId;
		if (!layers.Any(l => l.IsBase && l.Id == baseId))
			baseId = (layers.FirstOrDefault(l => l.IsBase && l.DefaultOn) ?? layers.First(l => l.IsBase)).Id;
		_settings.BaseLayerId = baseId;

		foreach (var def in layers)
			_states.Add(new LayerState { Def = def, On = def.IsBase ? def.Id == baseId : _settings.IsLayerOn(def) });

		BuildLayerPanel();

		Map.Source = new HtmlWebViewSource { Html = await BuildMapHtmlAsync(), BaseUrl = MapBaseUrl };

		_timer = Dispatcher.CreateTimer();
		_timer.Interval = TimeSpan.FromSeconds(2);
		_timer.Tick += async (_, _) => await TickAsync();
	}

	/// <summary>Inlines Leaflet and the map script into one HTML page.</summary>
	static async Task<string> BuildMapHtmlAsync()
	{
		static async Task<string> Read(string name)
		{
			await using var stream = await FileSystem.OpenAppPackageFileAsync(name);
			using var reader = new StreamReader(stream, Encoding.UTF8);
			return await reader.ReadToEndAsync();
		}

		var html = await Read("map/index.html");
		return html
			.Replace("/*LEAFLET_CSS*/", await Read("map/leaflet.css"), StringComparison.Ordinal)
			.Replace("/*MAP_CSS*/", await Read("map/map.css"), StringComparison.Ordinal)
			.Replace("/*LEAFLET_JS*/", await Read("map/leaflet.js"), StringComparison.Ordinal)
			.Replace("/*MAP_JS*/", await Read("map/map.js"), StringComparison.Ordinal);
	}

	// ------------------------------------------------------------------ layer panel

	void BuildLayerPanel()
	{
		LayerList.Children.Clear();
		foreach (var group in _states.GroupBy(s => s.Def.Group))
		{
			LayerList.Children.Add(new Label
			{
				Text = group.Key,
				FontSize = 13,
				FontAttributes = FontAttributes.Bold,
				TextColor = Color.FromArgb("#5A7184"),
				Margin = new Thickness(0, 12, 0, 2),
			});

			foreach (var state in group)
			{
				state.StatusLabel = new Label { FontSize = 11, TextColor = Color.FromArgb("#6B7C88"), IsVisible = false };

				if (state.Def.IsBase)
				{
					var radio = new RadioButton
					{
						Content = state.Def.Name,
						GroupName = "basemap",
						IsChecked = state.On,
						TextColor = Color.FromArgb("#1B2A35"),
					};
					radio.CheckedChanged += (_, e) =>
					{
						if (e.Value)
							_ = SelectBaseAsync(state);
					};
					state.Radio = radio;
					LayerList.Children.Add(radio);
					continue;
				}

				var toggle = new Switch { IsToggled = state.On, VerticalOptions = LayoutOptions.Center, OnColor = Color.FromArgb("#4FA3D1") };
				toggle.Toggled += (_, e) => _ = SetOverlayAsync(state, e.Value);
				state.Toggle = toggle;

				var text = new VerticalStackLayout { Spacing = 0, VerticalOptions = LayoutOptions.Center };
				text.Children.Add(new Label { Text = state.Def.Name, FontSize = 14, TextColor = Color.FromArgb("#1B2A35") });
				text.Children.Add(state.StatusLabel);

				var row = new Grid
				{
					ColumnDefinitions = { new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Auto) },
					MinimumHeightRequest = 44,
				};
				row.Add(text, 0, 0);
				row.Add(toggle, 1, 0);
				LayerList.Children.Add(row);
			}
		}
	}

	static void SetStatus(LayerState state, string? text)
	{
		MainThread.BeginInvokeOnMainThread(() =>
		{
			if (state.StatusLabel is null)
				return;
			state.StatusLabel.Text = text ?? "";
			state.StatusLabel.IsVisible = !string.IsNullOrEmpty(text);
		});
	}

	async Task SelectBaseAsync(LayerState chosen)
	{
		foreach (var s in _states.Where(s => s.Def.IsBase))
			s.On = s == chosen;
		_settings.BaseLayerId = chosen.Def.Id;
		if (_mapReady)
			await ApplyBaseAsync();
	}

	async Task SetOverlayAsync(LayerState state, bool on)
	{
		state.On = on;
		_settings.SetLayerOn(state.Def, on);
		if (on)
		{
			state.ReloadRequested = true;
			await TickAsync();
		}
		else
		{
			SetStatus(state, null);
			if (_mapReady)
				await JsAsync($"MapPoly.remove({Js(state.Def.Id)})");
		}
	}

	// ------------------------------------------------------------------ buttons

	void OnLayersClicked(object? sender, EventArgs e) => LayerPanel.IsVisible = !LayerPanel.IsVisible;

	async void OnRefreshClicked(object? sender, EventArgs e)
	{
		foreach (var s in _states.Where(s => s.On && !s.Def.IsBase))
			s.ReloadRequested = true;
		await TickAsync();
	}

	async void OnSettingsClicked(object? sender, EventArgs e)
	{
		LayerPanel.IsVisible = false;
		await Navigation.PushAsync(new SettingsPage(_settings));
	}

	async void OnLocateClicked(object? sender, EventArgs e)
	{
		try
		{
			var status = await Permissions.CheckStatusAsync<Permissions.LocationWhenInUse>();
			if (status != PermissionStatus.Granted)
				status = await Permissions.RequestAsync<Permissions.LocationWhenInUse>();
			if (status != PermissionStatus.Granted)
			{
				StatusLabel.Text = "Location permission is off";
				return;
			}

			StatusLabel.Text = "Finding you…";
			var location = await Geolocation.Default.GetLastKnownLocationAsync();
			if (location is not null)
				await ShowLocationAsync(location, center: true);

			var fresh = await Geolocation.Default.GetLocationAsync(
				new GeolocationRequest(GeolocationAccuracy.Medium, TimeSpan.FromSeconds(15)));
			if (fresh is not null)
				await ShowLocationAsync(fresh, center: location is null);
			else if (location is null)
				StatusLabel.Text = "Couldn't get your location";
			UpdateStatusLine();
		}
		catch (Exception ex)
		{
			StatusLabel.Text = "Location: " + ex.Message;
		}
	}

	Task ShowLocationAsync(Location location, bool center) =>
		JsAsync(string.Format(CultureInfo.InvariantCulture, "MapPoly.setLocation({0},{1},{2},{3})",
			location.Latitude, location.Longitude, location.Accuracy ?? 0, center ? "true" : "false"));

	// ------------------------------------------------------------------ the update loop

	/// <summary>Runs every 2 seconds: notices map moves, and reloads layers that are due.</summary>
	async Task TickAsync()
	{
		if (_ticking)
			return;
		_ticking = true;
		try
		{
			if (!_mapReady)
			{
				var ready = await JsAsync("(window.MapPoly && window.MapPoly.ready) ? 'yes' : 'no'");
				if (ready?.Contains("yes", StringComparison.Ordinal) != true)
					return;
				_mapReady = true;
				if (_settings.LastView is { } last)
					await JsAsync(string.Format(CultureInfo.InvariantCulture, "MapPoly.setView({0},{1},{2})", last.Lat, last.Lon, last.Zoom));
				await ApplyBaseAsync();
			}

			if (MapView.TryParse(await JsAsync("MapPoly.getView()"), out var view))
			{
				if (_view is not { } old || old != view)
					_settings.LastView = (view.CenterLat, view.CenterLon, view.Zoom);
				_view = view;
			}
			if (_view is not { } current)
				return;

			var now = DateTimeOffset.UtcNow;
			foreach (var state in _states)
			{
				if (!state.On || state.Def.IsBase || state.Loading)
					continue;

				var refresh = TimeSpan.FromSeconds(Math.Max(60, state.Def.RefreshSeconds ?? 600));
				var due = state.ReloadRequested || now - state.LastLoad >= refresh;
				var moved = state.IsData && state.Def.UsesBbox
					&& (state.LoadedFor is not { } loadedFor || current.DiffersMeaningfullyFrom(loadedFor));

				if (due || moved)
					_ = LoadLayerAsync(state, current);
			}
		}
		catch (Exception ex)
		{
			System.Diagnostics.Debug.WriteLine("Tick failed: " + ex);
		}
		finally
		{
			_ticking = false;
		}
	}

	async Task ApplyBaseAsync()
	{
		var state = _states.FirstOrDefault(s => s.Def.IsBase && s.On) ?? _states.First(s => s.Def.IsBase);
		await JsAsync($"MapPoly.setBase({TileSpecJson(state.Def, state.Def.Url)})");
	}

	async Task LoadLayerAsync(LayerState state, MapView view)
	{
		var def = state.Def;
		state.Loading = true;
		state.ReloadRequested = false;
		var drawn = true;   // false when the layer is on but shows nothing (no key, or zoomed out)
		try
		{
			switch (def.Kind)
			{
				case "tile":
				{
					var url = def.Url;
					if (def.RequiresKey is not null)
					{
						var key = _settings.GetApiKey(def.RequiresKey);
						if (key is null)
						{
							SetStatus(state, $"Needs a free {def.RequiresKey} API key (Settings)");
							drawn = false;
							await JsAsync($"MapPoly.remove({Js(def.Id)})");
							break;
						}
						url = url.Replace("{apiKey}", Uri.EscapeDataString(key), StringComparison.Ordinal);
					}
					// {t} changes every refresh so the map fetches new radar images instead of cached ones.
					url = url.Replace("{t}", DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);
					await JsAsync($"MapPoly.setTile({TileSpecJson(def, url)})");
					SetStatus(state, def.RefreshSeconds is > 0 ? $"Updated {DateTime.Now:t}" : null);
					break;
				}

				case "rainviewer":
				{
					var url = await _data.GetRainViewerTileUrlAsync(def, CancellationToken.None);
					await JsAsync($"MapPoly.setTile({TileSpecJson(def, url)})");
					SetStatus(state, $"Updated {DateTime.Now:t} (detail stops at a regional zoom)");
					break;
				}

				case "radarloop":
				{
					SetStatus(state, "Loading…");
					var loop = await _data.GetRadarLoopAsync(def, CancellationToken.None);
					if (!state.On)
						break;
					await JsAsync($"MapPoly.setRadarLoop({RadarLoopSpecJson(def, loop.Frames)})");
					SetStatus(state, loop.Status);
					break;
				}

				case "topography":
				{
					if (def.MinZoom is { } minZoom && view.Zoom < minZoom)
					{
						await JsAsync($"MapPoly.remove({Js(def.Id)})");
						SetStatus(state, "Zoom in to see topography");
						drawn = false;
						break;
					}
					SetStatus(state, "Loading…");
					var topo = await Task.Run(() => _data.GetTopographyAsync(def, view, CancellationToken.None));
					if (!state.On)
						break;
					if (!topo.HasCoverage)
					{
						await JsAsync($"MapPoly.remove({Js(def.Id)})");
						SetStatus(state, topo.Status);
						drawn = false;
						break;
					}
					await JsAsync($"MapPoly.setTopography({TopographySpecJson(def, topo)})");
					SetStatus(state, topo.Status);
					break;
				}

				case "geojson":
				case "meshtastic":
				case "stations":
				case "madis":
				{
					if (def.MinZoom is { } minZoom && view.Zoom < minZoom)
					{
						await JsAsync($"MapPoly.remove({Js(def.Id)})");
						SetStatus(state, "Zoom in to see this layer");
						drawn = false;
						break;
					}
					SetStatus(state, "Loading…");
					// Download and reshape off the UI thread; some feeds are several megabytes.
					var (result, b64) = await Task.Run(async () =>
					{
						var r = await _data.GetGeoJsonAsync(def, view, CancellationToken.None);
						return (r, Convert.ToBase64String(r.GeoJsonUtf8));
					});
					if (!state.On)
						break;
					await JsAsync($"MapPoly.setGeoJson({Js(def.Id)},'{b64}',{Js(def.Style ?? def.Kind)},{Js(def.Attribution ?? "")})");
					SetStatus(state, $"{result.Status} · {DateTime.Now:t}");
					break;
				}

				default:
					SetStatus(state, $"Unknown layer kind '{def.Kind}'");
					break;
			}

			if (def.Legend is not null && state.On && drawn)
				await JsAsync($"MapPoly.setLegend({Js(def.Id)},{JsonSerializer.Serialize(def.Legend, MapPolyJsonContext.Default.LegendDefinition)})");

			state.LastLoad = DateTimeOffset.UtcNow;
			state.LoadedFor = view;
			_lastUpdate = DateTimeOffset.Now;
		}
		catch (Exception ex)
		{
			SetStatus(state, "Couldn't load: " + ShortError(ex));
			// Try again in about a minute rather than waiting a whole refresh period.
			var refresh = TimeSpan.FromSeconds(Math.Max(60, def.RefreshSeconds ?? 600));
			state.LastLoad = DateTimeOffset.UtcNow - refresh + TimeSpan.FromSeconds(60);
			state.LoadedFor = view;
		}
		finally
		{
			state.Loading = false;
			if (!state.On)
				await JsAsync($"MapPoly.remove({Js(def.Id)})");
			UpdateStatusLine();
		}
	}

	void UpdateStatusLine()
	{
		MainThread.BeginInvokeOnMainThread(() =>
		{
			var on = _states.Count(s => s.On && !s.Def.IsBase);
			StatusLabel.Text = _lastUpdate is { } t
				? $"{on} layer{(on == 1 ? "" : "s")} on · updated {t:t}"
				: $"{on} layer{(on == 1 ? "" : "s")} on";
		});
	}

	static string ShortError(Exception ex) => ex switch
	{
		HttpRequestException { StatusCode: { } code } => $"server said {(int)code}",
		HttpRequestException h => "no connection" + (h.InnerException?.Message is { Length: > 0 } inner
			? " (" + (inner.Length > 60 ? inner[..60] + "…" : inner) + ")" : ""),
		TaskCanceledException => "timed out",
		_ => ex.Message.Length > 80 ? ex.Message[..80] + "…" : ex.Message,
	};

	// ------------------------------------------------------------------ JavaScript bridge

	Task<string?> JsAsync(string script) =>
		MainThread.InvokeOnMainThreadAsync(async () =>
		{
			try
			{
				return await Map.EvaluateJavaScriptAsync(script);
			}
			catch (Exception ex)
			{
				System.Diagnostics.Debug.WriteLine("JS failed: " + ex.Message);
				return null;
			}
		});

	/// <summary>A JavaScript string literal.</summary>
	static string Js(string value) => "\"" + JsonEncodedText.Encode(value).ToString() + "\"";

	static string TileSpecJson(LayerDefinition def, string url) =>
		JsonSerializer.Serialize(new TileLayerSpec
		{
			Id = def.Id,
			Url = url,
			Group = def.Group,
			Subdomains = def.Subdomains,
			Attribution = def.Attribution,
			Opacity = def.Opacity,
			MaxNativeZoom = def.MaxNativeZoom,
			ZIndex = def.ZIndex,
		}, MapPolyJsonContext.Default.TileLayerSpec);

	static string TopographySpecJson(LayerDefinition def, TopographyResult topo) =>
		JsonSerializer.Serialize(new TopographySpec
		{
			Id = def.Id,
			Attribution = def.Attribution,
			Opacity = def.Opacity ?? 0.62,
			West = topo.West,
			South = topo.South,
			East = topo.East,
			North = topo.North,
			HillshadePngBase64 = Convert.ToBase64String(topo.HillshadePng),
			ContoursGeoJsonBase64 = Convert.ToBase64String(topo.ContoursGeoJson),
			MinFt = topo.MinFt,
			MaxFt = topo.MaxFt,
			IntervalFt = topo.IntervalFt,
			IndexIntervalFt = topo.IndexIntervalFt,
		}, MapPolyJsonContext.Default.TopographySpec);

	static string RadarLoopSpecJson(LayerDefinition def, IReadOnlyList<RadarFrame> frames) =>
		JsonSerializer.Serialize(new RadarLoopSpec
		{
			Id = def.Id,
			Group = def.Group,
			Attribution = def.Attribution,
			Opacity = def.Opacity,
			MaxNativeZoom = def.MaxNativeZoom,
			ZIndex = def.ZIndex,
			FrameMs = RadarLoop.DefaultFrameMilliseconds,
			HoldNewestTicks = RadarLoop.DefaultHoldNewestTicks,
			Frames = frames.Select(f => new RadarLoopFrameSpec { Url = f.TileUrl, Time = f.UnixTime }).ToList(),
		}, MapPolyJsonContext.Default.RadarLoopSpec);

	/// <summary>
	/// Links in popups (for example a USGS event page) open in the phone's browser,
	/// so the map page itself is never replaced.
	/// </summary>
	void OnMapNavigating(object? sender, WebNavigatingEventArgs e)
	{
		if (!_mapReady)
			return;
		e.Cancel = true;
		if (Uri.TryCreate(e.Url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps)
			_ = Launcher.Default.OpenAsync(uri);
	}
}
