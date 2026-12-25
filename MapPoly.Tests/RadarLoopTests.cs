using System.Text;
using System.Text.Json;
using MapPoly.Services;
using Xunit;

namespace MapPoly.Tests;

public class RadarLoopTests
{
	static readonly TimeSpan TwentyMinutes = TimeSpan.FromMinutes(RadarLoop.DefaultWindowMinutes);

	static RadarFrame Frame(long unix, string url = "https://example.test/{z}/{x}/{y}.png") => new(unix, url);

	[Fact]
	public void DefaultWindow_IsTwentyMinutes()
	{
		Assert.Equal(20, RadarLoop.DefaultWindowMinutes);
		Assert.Equal(TimeSpan.FromMinutes(20), TwentyMinutes);
	}

	[Fact]
	public void SelectWindow_IemFiveMinuteCadence_KeepsFiveFramesForTwentyMinutes()
	{
		var newest = 1_798_030_200; // 2026-12-23 12:50 UTC
		var frames = new[]
		{
			Frame(newest - 25 * 60),
			Frame(newest - 20 * 60),
			Frame(newest - 15 * 60),
			Frame(newest - 10 * 60),
			Frame(newest - 5 * 60),
			Frame(newest),
		};

		var selected = RadarLoop.SelectWindow(frames, TwentyMinutes);

		Assert.Equal(5, selected.Count);
		Assert.Equal(newest - 20 * 60, selected[0].UnixTime);
		Assert.Equal(newest - 15 * 60, selected[1].UnixTime);
		Assert.Equal(newest - 10 * 60, selected[2].UnixTime);
		Assert.Equal(newest - 5 * 60, selected[3].UnixTime);
		Assert.Equal(newest, selected[^1].UnixTime);
	}

	[Fact]
	public void SelectWindow_RainViewerTenMinuteCadence_KeepsThreeFramesForTwentyMinutes()
	{
		var newest = 1_798_030_200;
		var frames = new[]
		{
			Frame(newest - 30 * 60),
			Frame(newest - 20 * 60),
			Frame(newest - 10 * 60),
			Frame(newest),
		};

		var selected = RadarLoop.SelectWindow(frames, TwentyMinutes);

		Assert.Equal(3, selected.Count);
		Assert.Equal(newest - 20 * 60, selected[0].UnixTime);
		Assert.Equal(newest - 10 * 60, selected[1].UnixTime);
		Assert.Equal(newest, selected[2].UnixTime);
	}

	[Fact]
	public void SelectWindow_OnlyNewestInsideWindow_StillKeepsPreviousFrame()
	{
		var newest = 1_798_030_200;
		var frames = new[]
		{
			Frame(newest - 30 * 60),
			Frame(newest),
		};

		var selected = RadarLoop.SelectWindow(frames, TwentyMinutes);

		Assert.Equal(2, selected.Count);
		Assert.Equal(newest - 30 * 60, selected[0].UnixTime);
		Assert.Equal(newest, selected[1].UnixTime);
	}

	[Fact]
	public void SelectWindow_SingleFrame_ReturnsThatFrame()
	{
		var selected = RadarLoop.SelectWindow([Frame(100)], TwentyMinutes);
		Assert.Single(selected);
		Assert.Equal(100, selected[0].UnixTime);
	}

	[Fact]
	public void SelectWindow_EmptyOrInvalid_ReturnsEmpty()
	{
		Assert.Empty(RadarLoop.SelectWindow([], TwentyMinutes));
		Assert.Empty(RadarLoop.SelectWindow([Frame(0), Frame(10, " ")], TwentyMinutes));
	}

	[Fact]
	public void SelectWindow_DuplicateTimes_KeepsLastUrl()
	{
		var selected = RadarLoop.SelectWindow(
		[
			Frame(100, "https://example.test/old/{z}/{x}/{y}.png"),
			Frame(100, "https://example.test/new/{z}/{x}/{y}.png"),
		], TwentyMinutes);

		Assert.Single(selected);
		Assert.Contains("/new/", selected[0].TileUrl);
	}

	[Fact]
	public void IemStepCount_TwentyMinuteWindow_IsFiveFrames()
	{
		Assert.Equal(5, RadarLoop.IemStepCount(TwentyMinutes));
		Assert.Equal(1, RadarLoop.IemStepCount(TimeSpan.Zero));
		Assert.Equal(2, RadarLoop.IemStepCount(TimeSpan.FromMinutes(5)));
		Assert.Equal(3, RadarLoop.IemStepCount(TimeSpan.FromMinutes(10)));
	}

	[Fact]
	public void IemMetadataUrlForOffset_CoversTwentyMinuteSteps()
	{
		Assert.Equal(RadarLoop.IemMetadataUrl, RadarLoop.IemMetadataUrlForOffset(0));
		Assert.Contains("n0q_1.json", RadarLoop.IemMetadataUrlForOffset(1));
		Assert.Contains("n0q_2.json", RadarLoop.IemMetadataUrlForOffset(2));
		Assert.Contains("n0q_3.json", RadarLoop.IemMetadataUrlForOffset(3));
		Assert.Contains("n0q_4.json", RadarLoop.IemMetadataUrlForOffset(4));
	}

	[Fact]
	public void IemFramesFromNewest_BuildsTwentyMinuteTimestampedTileUrlsOldestFirst()
	{
		var newest = new DateTimeOffset(2026, 12, 23, 12, 50, 0, TimeSpan.Zero);
		var frames = RadarLoop.IemFramesFromNewest(newest, TwentyMinutes);

		Assert.Equal(5, frames.Count);
		Assert.Equal(newest.AddMinutes(-20).ToUnixTimeSeconds(), frames[0].UnixTime);
		Assert.Contains("ridge::USCOMP-N0Q-202612231230", frames[0].TileUrl);
		Assert.Contains("ridge::USCOMP-N0Q-202612231235", frames[1].TileUrl);
		Assert.Contains("ridge::USCOMP-N0Q-202612231240", frames[2].TileUrl);
		Assert.Contains("ridge::USCOMP-N0Q-202612231245", frames[3].TileUrl);
		Assert.Contains("ridge::USCOMP-N0Q-202612231250", frames[4].TileUrl);
		Assert.Contains("/c/tile.py/", frames[4].TileUrl);
	}

	[Fact]
	public void TryParseIemValidTime_ReadsMetaValid()
	{
		var json = """{"meta": {"vcp": null, "product": "N0Q", "site": "USCOMP", "valid": "2026-12-23T12:50:00Z"}}"""u8.ToArray();
		Assert.True(RadarLoop.TryParseIemValidTime(json, out var valid));
		Assert.Equal(new DateTimeOffset(2026, 12, 23, 12, 50, 0, TimeSpan.Zero), valid);
	}

	[Fact]
	public void TryParseIemValidTime_RejectsBadJson()
	{
		Assert.False(RadarLoop.TryParseIemValidTime("not json"u8, out _));
		Assert.False(RadarLoop.TryParseIemValidTime("{}"u8, out _));
	}

	[Fact]
	public void ParseRainViewerFrames_UsesHostPathAndTime()
	{
		var json = """
			{
			  "host": "https://tilecache.rainviewer.com",
			  "radar": {
			    "past": [
			      { "time": 1798029600, "path": "/v2/radar/aaa" },
			      { "time": 1798030200, "path": "/v2/radar/bbb" }
			    ]
			  }
			}
			"""u8.ToArray();

		var frames = RadarLoop.ParseRainViewerFrames(json);
		Assert.Equal(2, frames.Count);
		Assert.Equal(1798029600, frames[0].UnixTime);
		Assert.Equal("https://tilecache.rainviewer.com/v2/radar/bbb/256/{z}/{x}/{y}/2/1_1.png", frames[1].TileUrl);
	}

	[Fact]
	public void ParseRainViewerFrames_ThenSelectWindow_CoversLastTwentyMinutes()
	{
		var json = Encoding.UTF8.GetBytes("""
			{
			  "host": "https://tilecache.rainviewer.com/",
			  "radar": {
			    "past": [
			      { "time": 1798028400, "path": "/v2/radar/a" },
			      { "time": 1798029000, "path": "/v2/radar/b" },
			      { "time": 1798029600, "path": "/v2/radar/c" },
			      { "time": 1798030200, "path": "/v2/radar/d" }
			    ]
			  }
			}
			""");

		var selected = RadarLoop.SelectWindow(RadarLoop.ParseRainViewerFrames(json), TwentyMinutes);
		Assert.Equal(3, selected.Count);
		Assert.Equal(1798029000, selected[0].UnixTime);
		Assert.Equal(1798029600, selected[1].UnixTime);
		Assert.Equal(1798030200, selected[2].UnixTime);
	}

	[Fact]
	public void Player_StartsOnNewest_Holds_ThenRestartsAtOldest()
	{
		var player = new RadarLoopPlayer(3, holdNewestTicks: 2);
		Assert.Equal(2, player.Index);

		Assert.Equal(2, player.Advance());
		Assert.Equal(2, player.Advance());
		Assert.Equal(0, player.Advance());
		Assert.Equal(1, player.Advance());
		Assert.Equal(2, player.Advance());
		Assert.Equal(2, player.Advance());
	}

	[Fact]
	public void Player_FiveIemFrames_CyclesOldestToNewestThenHolds()
	{
		var player = new RadarLoopPlayer(5, holdNewestTicks: RadarLoop.DefaultHoldNewestTicks);
		Assert.Equal(4, player.Index);

		Assert.Equal(4, player.Advance());
		Assert.Equal(4, player.Advance());
		Assert.Equal(0, player.Advance());
		Assert.Equal(1, player.Advance());
		Assert.Equal(2, player.Advance());
		Assert.Equal(3, player.Advance());
		Assert.Equal(4, player.Advance());
		Assert.Equal(4, player.Advance());
	}

	[Fact]
	public void Player_SingleFrame_DoesNotMove()
	{
		var player = new RadarLoopPlayer(1);
		Assert.Equal(0, player.Index);
		Assert.Equal(0, player.Advance());
		Assert.Equal(0, player.Advance());
	}

	[Fact]
	public void PlaybackCadence_StaysSmoothForTwentyMinuteLoops()
	{
		// 550 ms per frame still reads as motion with 5 IEM frames or 3 RainViewer frames.
		Assert.Equal(550, RadarLoop.DefaultFrameMilliseconds);
		Assert.Equal(2, RadarLoop.DefaultHoldNewestTicks);
	}

	[Fact]
	public void FloorToCadence_RoundsDownToFiveMinutes()
	{
		var t = new DateTimeOffset(2026, 12, 23, 12, 53, 40, TimeSpan.Zero);
		Assert.Equal(new DateTimeOffset(2026, 12, 23, 12, 50, 0, TimeSpan.Zero), RadarLoop.FloorToCadence(t, 5));
	}

	[Fact]
	public void StatusLine_MentionsFrameCount()
	{
		Assert.Equal("No radar frames", RadarLoop.StatusLine([]));
		Assert.Contains("1 frame", RadarLoop.StatusLine([Frame(1_798_030_200)]));
		Assert.Contains("3 frames", RadarLoop.StatusLine([
			Frame(1_798_029_000),
			Frame(1_798_029_600),
			Frame(1_798_030_200),
		]));
		Assert.Contains("5 frames", RadarLoop.StatusLine([
			Frame(1_798_029_000),
			Frame(1_798_029_300),
			Frame(1_798_029_600),
			Frame(1_798_029_900),
			Frame(1_798_030_200),
		]));
	}

	[Fact]
	public void LayerCatalog_RadarLoopLabelsAndWindowsAreTwentyMinutes()
	{
		var path = FindRepoFile("Resources", "Raw", "layers.json");
		using var doc = JsonDocument.Parse(File.ReadAllText(path));
		var layers = doc.RootElement.GetProperty("layers").EnumerateArray().ToList();

		var usLoop = layers.Single(l => l.GetProperty("id").GetString() == "radar-loop-us");
		Assert.Equal("Radar loop, last 20 minutes (US)", usLoop.GetProperty("name").GetString());
		Assert.Equal(20, usLoop.GetProperty("windowMinutes").GetInt32());
		Assert.Equal("radarloop", usLoop.GetProperty("kind").GetString());
		Assert.Equal("iem", usLoop.GetProperty("radarSource").GetString());

		var globalLoop = layers.Single(l => l.GetProperty("id").GetString() == "radar-loop-global");
		Assert.Equal("Radar loop, last 20 minutes (worldwide)", globalLoop.GetProperty("name").GetString());
		Assert.Equal(20, globalLoop.GetProperty("windowMinutes").GetInt32());
		Assert.Equal("radarloop", globalLoop.GetProperty("kind").GetString());
		Assert.Equal("rainviewer", globalLoop.GetProperty("radarSource").GetString());

		var liveUs = layers.Single(l => l.GetProperty("id").GetString() == "radar-us");
		Assert.Equal("Radar, US (NEXRAD)", liveUs.GetProperty("name").GetString());
		Assert.Equal("tile", liveUs.GetProperty("kind").GetString());
		Assert.False(liveUs.TryGetProperty("windowMinutes", out _));

		var liveGlobal = layers.Single(l => l.GetProperty("id").GetString() == "radar-global");
		Assert.Equal("Radar, worldwide (RainViewer)", liveGlobal.GetProperty("name").GetString());
		Assert.Equal("rainviewer", liveGlobal.GetProperty("kind").GetString());
		Assert.False(liveGlobal.TryGetProperty("windowMinutes", out _));

		foreach (var layer in layers)
		{
			var name = layer.GetProperty("name").GetString() ?? "";
			Assert.DoesNotContain("last 10 minutes", name, StringComparison.OrdinalIgnoreCase);
		}
	}

	static string FindRepoFile(params string[] relativeParts)
	{
		var dir = new DirectoryInfo(AppContext.BaseDirectory);
		while (dir is not null)
		{
			var candidate = Path.Combine(new[] { dir.FullName }.Concat(relativeParts).ToArray());
			if (File.Exists(candidate))
				return candidate;
			dir = dir.Parent;
		}

		throw new FileNotFoundException("Could not find " + Path.Combine(relativeParts));
	}
}
