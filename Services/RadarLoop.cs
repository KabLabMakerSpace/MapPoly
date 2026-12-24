using System.Globalization;
using System.Text.Json;

namespace MapPoly.Services;

/// <summary>One radar image in a loop: when it is valid, and the tile URL template.</summary>
public sealed record RadarFrame(long UnixTime, string TileUrl);

/// <summary>Frames ready to hand to the map, plus a short status line.</summary>
public sealed record RadarLoopResult(IReadOnlyList<RadarFrame> Frames, string Status);

/// <summary>
/// Picks the radar frames that cover a recent time window and steps a loop through them.
/// Kept free of MAUI and HTTP so the window and playback rules can be unit tested.
/// </summary>
public static class RadarLoop
{
	public const int DefaultWindowMinutes = 20;
	public const int IemCadenceMinutes = 5;
	public const int DefaultFrameMilliseconds = 550;
	public const int DefaultHoldNewestTicks = 2;

	public const string IemMetadataUrl = "https://mesonet.agron.iastate.edu/data/gis/images/4326/USCOMP/n0q_0.json";
	public const string RainViewerTileSuffix = "/256/{z}/{x}/{y}/2/1_1.png";

	/// <summary>
	/// Frames whose valid time falls in the last <paramref name="window"/> ending at the newest frame.
	/// Always keeps the newest frame. When the provider's cadence is coarser than the window
	/// (RainViewer publishes every 10 minutes), the previous frame is kept as well so the loop
	/// still covers about that much history. Result is oldest first.
	/// </summary>
	public static IReadOnlyList<RadarFrame> SelectWindow(IEnumerable<RadarFrame> frames, TimeSpan window)
	{
		var ordered = frames
			.Where(f => f.UnixTime > 0 && !string.IsNullOrWhiteSpace(f.TileUrl))
			.GroupBy(f => f.UnixTime)
			.Select(g => g.Last())
			.OrderBy(f => f.UnixTime)
			.ToList();
		if (ordered.Count == 0)
			return ordered;

		var newest = ordered[^1].UnixTime;
		var cutoff = newest - (long)Math.Max(0, window.TotalSeconds);
		var selected = ordered.Where(f => f.UnixTime >= cutoff).ToList();
		if (selected.Count == 1 && ordered.Count > 1)
			selected.Insert(0, ordered[^2]);
		return selected;
	}

	/// <summary>UTC timestamp IEM uses in ridge mosaic tile names, e.g. 202612231250.</summary>
	public static string IemStamp(DateTimeOffset validUtc) =>
		validUtc.UtcDateTime.ToString("yyyyMMddHHmm", CultureInfo.InvariantCulture);

	/// <summary>Stable cached tiles for one USCOMP N0Q composite at a 5-minute UTC stamp.</summary>
	public static string IemTileUrl(DateTimeOffset validUtc) =>
		$"https://mesonet.agron.iastate.edu/c/tile.py/1.0.0/ridge::USCOMP-N0Q-{IemStamp(validUtc)}/{{z}}/{{x}}/{{y}}.png";

	public static string IemMetadataUrlForOffset(int stepsBack) =>
		stepsBack <= 0
			? IemMetadataUrl
			: $"https://mesonet.agron.iastate.edu/data/gis/images/4326/USCOMP/n0q_{stepsBack}.json";

	/// <summary>How many 5-minute IEM steps are needed to cover <paramref name="window"/>, including the newest.</summary>
	public static int IemStepCount(TimeSpan window)
	{
		var minutes = Math.Max(0, window.TotalMinutes);
		return (int)Math.Floor(minutes / IemCadenceMinutes) + 1;
	}

	public static DateTimeOffset FloorToCadence(DateTimeOffset time, int cadenceMinutes)
	{
		var utc = time.UtcDateTime;
		var minute = utc.Minute - utc.Minute % Math.Max(1, cadenceMinutes);
		return new DateTimeOffset(utc.Year, utc.Month, utc.Day, utc.Hour, minute, 0, TimeSpan.Zero);
	}

	/// <summary>Reads <c>meta.valid</c> from an IEM USCOMP n0q_N.json file.</summary>
	public static bool TryParseIemValidTime(ReadOnlySpan<byte> json, out DateTimeOffset valid)
	{
		valid = default;
		try
		{
			using var doc = JsonDocument.Parse(json.ToArray());
			if (!doc.RootElement.TryGetProperty("meta", out var meta)
				|| !meta.TryGetProperty("valid", out var validEl)
				|| validEl.ValueKind != JsonValueKind.String)
				return false;
			var text = validEl.GetString();
			if (string.IsNullOrWhiteSpace(text))
				return false;
			if (!DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture,
				    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out valid))
				return false;
			return true;
		}
		catch (JsonException)
		{
			return false;
		}
	}

	/// <summary>Builds IEM frames from newest valid time, stepping back 5 minutes at a time.</summary>
	public static IReadOnlyList<RadarFrame> IemFramesFromNewest(DateTimeOffset newestValid, TimeSpan window)
	{
		var newest = FloorToCadence(newestValid, IemCadenceMinutes);
		var steps = IemStepCount(window);
		var frames = new List<RadarFrame>(steps);
		for (var i = steps - 1; i >= 0; i--)
		{
			var t = newest.AddMinutes(-IemCadenceMinutes * i);
			frames.Add(new RadarFrame(t.ToUnixTimeSeconds(), IemTileUrl(t)));
		}
		return SelectWindow(frames, window);
	}

	/// <summary>Reads RainViewer weather-maps.json past frames and builds tile URLs.</summary>
	public static IReadOnlyList<RadarFrame> ParseRainViewerFrames(ReadOnlySpan<byte> json)
	{
		using var doc = JsonDocument.Parse(json.ToArray());
		var root = doc.RootElement;
		var host = root.TryGetProperty("host", out var hostEl) ? hostEl.GetString() : null;
		if (string.IsNullOrWhiteSpace(host))
			host = "https://tilecache.rainviewer.com";
		host = host.TrimEnd('/');

		if (!root.TryGetProperty("radar", out var radar)
			|| !radar.TryGetProperty("past", out var past)
			|| past.ValueKind != JsonValueKind.Array)
			return [];

		var frames = new List<RadarFrame>();
		foreach (var item in past.EnumerateArray())
		{
			if (!item.TryGetProperty("time", out var timeEl) || !timeEl.TryGetInt64(out var time) || time <= 0)
				continue;
			var path = item.TryGetProperty("path", out var pathEl) ? pathEl.GetString() : null;
			if (string.IsNullOrWhiteSpace(path))
				continue;
			if (!path.StartsWith('/'))
				path = "/" + path;
			frames.Add(new RadarFrame(time, host + path + RainViewerTileSuffix));
		}
		return frames;
	}

	public static string StatusLine(IReadOnlyList<RadarFrame> frames)
	{
		if (frames.Count == 0)
			return "No radar frames";
		var newest = DateTimeOffset.FromUnixTimeSeconds(frames[^1].UnixTime).ToLocalTime();
		var oldest = DateTimeOffset.FromUnixTimeSeconds(frames[0].UnixTime).ToLocalTime();
		if (frames.Count == 1)
			return $"1 frame · {newest:t}";
		return $"{frames.Count} frames · {oldest:t}–{newest:t}";
	}
}

/// <summary>
/// Steps oldest → newest, holds the newest frame for a couple of ticks, then repeats.
/// A single frame stays put.
/// </summary>
public sealed class RadarLoopPlayer
{
	public int FrameCount { get; }
	public int HoldNewestTicks { get; }
	public int Index { get; private set; }

	int _heldNewest;

	public RadarLoopPlayer(int frameCount, int holdNewestTicks = RadarLoop.DefaultHoldNewestTicks)
	{
		FrameCount = Math.Max(0, frameCount);
		HoldNewestTicks = Math.Max(0, holdNewestTicks);
		Index = FrameCount > 0 ? FrameCount - 1 : 0;
	}

	public int Advance()
	{
		if (FrameCount <= 1)
			return Index;

		if (Index >= FrameCount - 1)
		{
			if (_heldNewest < HoldNewestTicks)
			{
				_heldNewest++;
				Index = FrameCount - 1;
				return Index;
			}
			_heldNewest = 0;
			Index = 0;
			return Index;
		}

		Index++;
		return Index;
	}
}
