using MapPoly.Services;

namespace MapPoly;

public static class MauiProgram
{
	public static MauiApp CreateMauiApp()
	{
		var builder = MauiApp.CreateBuilder();
		builder.UseMauiApp<App>();

		builder.Services.AddSingleton(_ => LiveDataService.CreateHttpClient());
		builder.Services.AddSingleton<AppSettings>();
		builder.Services.AddSingleton<LayerCatalogService>();
		builder.Services.AddSingleton<LiveDataService>();
		builder.Services.AddSingleton<MainPage>();

#if ANDROID
		// Map tiles servers ask apps to identify themselves.
		Microsoft.Maui.Handlers.WebViewHandler.Mapper.AppendToMapping("MapPolyWebView", (handler, _) =>
		{
			var settings = handler.PlatformView.Settings;
			settings.JavaScriptEnabled = true;
			settings.DomStorageEnabled = true;
			if (settings.UserAgentString?.Contains("MapPoly/", StringComparison.Ordinal) != true)
				settings.UserAgentString = settings.UserAgentString + " MapPoly/1.0";
		});
#endif

		return builder.Build();
	}
}
