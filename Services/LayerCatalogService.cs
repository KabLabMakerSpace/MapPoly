using System.Text.Json;
using MapPoly.Models;

namespace MapPoly.Services;

/// <summary>Loads the layer list from Resources/Raw/layers.json.</summary>
public sealed class LayerCatalogService
{
	IReadOnlyList<LayerDefinition>? _layers;

	public async Task<IReadOnlyList<LayerDefinition>> GetLayersAsync()
	{
		if (_layers is not null)
			return _layers;

		await using var stream = await FileSystem.OpenAppPackageFileAsync("layers.json");
		var catalog = await JsonSerializer.DeserializeAsync(stream, MapPolyJsonContext.Default.LayerCatalog)
			?? throw new InvalidOperationException("layers.json is empty");

		_layers = catalog.Layers
			.Where(l => !string.IsNullOrWhiteSpace(l.Id) && !string.IsNullOrWhiteSpace(l.Url))
			.ToList();
		return _layers;
	}
}
