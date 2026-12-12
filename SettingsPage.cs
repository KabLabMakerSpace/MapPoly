using System.Globalization;
using MapPoly.Services;

namespace MapPoly;

/// <summary>API keys and data source options. Built in code to keep it simple.</summary>
public sealed class SettingsPage : ContentPage
{
	readonly AppSettings _settings;
	readonly Entry _owmKey;
	readonly Entry _meshUrl;
	readonly Entry _meshAge;

	public SettingsPage(AppSettings settings)
	{
		_settings = settings;
		Title = "Settings";
		BackgroundColor = Colors.White;

		_owmKey = new Entry
		{
			Placeholder = settings.HasBundledOpenWeatherMapKey ? "Using the key built into this app" : "Paste your OpenWeatherMap API key",
			Text = settings.OpenWeatherMapApiKeyOverride,
			IsPassword = true,
			IsSpellCheckEnabled = false,
			IsTextPredictionEnabled = false,
			TextColor = Colors.Black,
		};
		_meshUrl = new Entry
		{
			Placeholder = AppSettings.DefaultMeshtasticUrl,
			Text = settings.MeshtasticNodesUrl == AppSettings.DefaultMeshtasticUrl ? "" : settings.MeshtasticNodesUrl,
			Keyboard = Keyboard.Url,
			TextColor = Colors.Black,
		};
		_meshAge = new Entry
		{
			Text = settings.MeshtasticMaxAgeHours.ToString(CultureInfo.InvariantCulture),
			Keyboard = Keyboard.Numeric,
			TextColor = Colors.Black,
		};

		var save = new Button { Text = "Save", BackgroundColor = Color.FromArgb("#0B3D5C"), TextColor = Colors.White };
		save.Clicked += async (_, _) =>
		{
			Save();
			await Navigation.PopAsync();
		};

		Content = new ScrollView
		{
			Content = new VerticalStackLayout
			{
				Padding = new Thickness(20),
				Spacing = 6,
				Children =
				{
					Heading("OpenWeatherMap"),
					Note("Needed only for the temperature, wind, cloud and precipitation layers. A free key comes from openweathermap.org after you sign up (API keys tab)."),
					_owmKey,

					Heading("Meshtastic nodes"),
					Note("Node list address. Leave empty to use the public map at meshmap.net, which collects nodes that report over public MQTT."),
					_meshUrl,
					Note("Hide nodes not heard from in this many hours:"),
					_meshAge,

					new BoxView { HeightRequest = 12, Color = Colors.Transparent },
					save,

					Heading("About"),
					Note($"MapPoly {AppInfo.Current.VersionString}. Data comes from free public services; see the README on GitHub for the list and their terms."),
				},
			},
		};
	}

	void Save()
	{
		_settings.OpenWeatherMapApiKey = _owmKey.Text ?? "";
		_settings.MeshtasticNodesUrl = _meshUrl.Text ?? "";
		if (int.TryParse(_meshAge.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var hours))
			_settings.MeshtasticMaxAgeHours = hours;
	}

	static Label Heading(string text) => new()
	{
		Text = text,
		FontSize = 17,
		FontAttributes = FontAttributes.Bold,
		TextColor = Color.FromArgb("#0B3D5C"),
		Margin = new Thickness(0, 16, 0, 0),
	};

	static Label Note(string text) => new() { Text = text, FontSize = 13, TextColor = Color.FromArgb("#4A5A66") };
}
