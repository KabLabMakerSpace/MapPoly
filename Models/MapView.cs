using System.Globalization;

namespace MapPoly.Models;

/// <summary>The visible map area, as reported by the map page.</summary>
public readonly record struct MapView(double West, double South, double East, double North, int Zoom, double CenterLat, double CenterLon)
{
	public static bool TryParse(string? text, out MapView view)
	{
		view = default;
		if (string.IsNullOrWhiteSpace(text))
			return false;

		var parts = text.Trim().Trim('"').Split(',');
		if (parts.Length < 7)
			return false;

		var n = new double[7];
		for (var i = 0; i < 7; i++)
		{
			if (!double.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out n[i]))
				return false;
		}

		view = new MapView(n[0], n[1], n[2], n[3], (int)n[4], n[5], n[6]);
		return true;
	}

	/// <summary>xmin,ymin,xmax,ymax padded by a quarter of the view, for ArcGIS envelope queries.</summary>
	public string ToBboxParameter()
	{
		var padX = (East - West) * 0.25;
		var padY = (North - South) * 0.25;
		var w = Math.Max(-180, West - padX);
		var e = Math.Min(180, East + padX);
		var s = Math.Max(-85, South - padY);
		var no = Math.Min(85, North + padY);
		return string.Join(",", new[] { w, s, e, no }.Select(v => v.ToString("0.####", CultureInfo.InvariantCulture)));
	}

	public bool Contains(double lat, double lon, double padFraction = 0.25)
	{
		var padX = (East - West) * padFraction;
		var padY = (North - South) * padFraction;
		return lat >= South - padY && lat <= North + padY && lon >= West - padX && lon <= East + padX;
	}

	/// <summary>True when the map moved or zoomed enough that bbox-based layers should reload.</summary>
	public bool DiffersMeaningfullyFrom(MapView other)
	{
		if (Zoom != other.Zoom)
			return true;
		var w = Math.Max(1e-6, East - West);
		var h = Math.Max(1e-6, North - South);
		return Math.Abs(CenterLon - other.CenterLon) > w * 0.2 || Math.Abs(CenterLat - other.CenterLat) > h * 0.2;
	}
}
