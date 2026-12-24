using System.Text;
using MapPoly.Services;
using Xunit;

namespace MapPoly.Tests;

public class RadarLoopTests
{
	static readonly TimeSpan TenMinutes = TimeSpan.FromMinutes(10);

	static RadarFrame Frame(long unix, string url = "https://example.test/{z}/{x}/{y}.png") => new(unix, url);

	[Fact]
	public void SelectWindow_IemFiveMinuteCadence_KeepsThreeFrames()
	{
		var newest = 1_798_030_200; // 2026-12-23 12:50 UTC
		var frames = new[]
		{
			Frame(newest - 15 * 60),
			Frame(newest - 10 * 60),
			Frame(newest - 5 * 60),
			Frame(newest),
		};

		var selected = RadarLoop.SelectWindow(frames, TenMinutes);

		Assert.Equal(3, selected.Count);
		Assert.Equal(newest - 10 * 60, selected[0].UnixTime);
		Assert.Equal(newest, selected[^1].UnixTime);
	}

	[Fact]
	public void SelectWindow_RainViewerTenMinuteCadence_KeepsTwoFrames()
	{
		var newest = 1_798_030_200;
		var frames = new[]
		{
			Frame(newest - 20 * 60),
			Frame(newest - 10 * 60),
			Frame(newest),
		};

		var selected = RadarLoop.SelectWindow(frames, TenMinutes);

		Assert.Equal(2, selected.Count);
		Assert.Equal(newest - 10 * 60, selected[0].UnixTime);
		Assert.Equal(newest, selected[1].UnixTime);
	}

	[Fact]
	public void SelectWindow_OnlyNewestInsideWindow_StillKeepsPreviousFrame()
	{
		var newest = 1_798_030_200;
		var frames = new[]
		{
			Frame(newest - 20 * 60),
			Frame(newest),
		};

		var selected = RadarLoop.SelectWindow(frames, TenMinutes);

		Assert.Equal(2, selected.Count);
		Assert.Equal(newest - 20 * 60, selected[0].UnixTime);
		Assert.Equal(newest, selected[1].UnixTime);
	}

	[Fact]
	public void SelectWindow_SingleFrame_ReturnsThatFrame()
	{
		var selected = RadarLoop.SelectWindow([Frame(100)], TenMinutes);
		Assert.Single(selected);
		Assert.Equal(100, selected[0].UnixTime);
	}

	[Fact]
	public void SelectWindow_EmptyOrInvalid_ReturnsEmpty()
	{
		Assert.Empty(RadarLoop.SelectWindow([], TenMinutes));
		Assert.Empty(RadarLoop.SelectWindow([Frame(0), Frame(10, " ")], TenMinutes));
	}

	[Fact]
	public void SelectWindow_DuplicateTimes_KeepsLastUrl()
	{
		var selected = RadarLoop.SelectWindow(
		[
			Frame(100, "https://example.test/old/{z}/{x}/{y}.png"),
			Frame(100, "https://example.test/new/{z}/{x}/{y}.png"),
		], TenMinutes);

		Assert.Single(selected);
		Assert.Contains("/new/", selected[0].TileUrl);
	}

	[Fact]
	public void IemStepCount_TenMinuteWindow_IsThreeFrames()
	{
		Assert.Equal(3, RadarLoop.IemStepCount(TenMinutes));
		Assert.Equal(1, RadarLoop.IemStepCount(TimeSpan.Zero));
		Assert.Equal(2, RadarLoop.IemStepCount(TimeSpan.FromMinutes(5)));
	}

	[Fact]
	public void IemFramesFromNewest_BuildsTimestampedTileUrlsOldestFirst()
	{
		var newest = new DateTimeOffset(2026, 12, 23, 12, 50, 0, TimeSpan.Zero);
		var frames = RadarLoop.IemFramesFromNewest(newest, TenMinutes);

		Assert.Equal(3, frames.Count);
		Assert.Equal(newest.AddMinutes(-10).ToUnixTimeSeconds(), frames[0].UnixTime);
		Assert.Contains("ridge::USCOMP-N0Q-202612231240", frames[0].TileUrl);
		Assert.Contains("ridge::USCOMP-N0Q-202612231245", frames[1].TileUrl);
		Assert.Contains("ridge::USCOMP-N0Q-202612231250", frames[2].TileUrl);
		Assert.Contains("/c/tile.py/", frames[2].TileUrl);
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
	public void ParseRainViewerFrames_ThenSelectWindow_CoversLastTenMinutes()
	{
		var json = Encoding.UTF8.GetBytes("""
			{
			  "host": "https://tilecache.rainviewer.com/",
			  "radar": {
			    "past": [
			      { "time": 1798029000, "path": "/v2/radar/a" },
			      { "time": 1798029600, "path": "/v2/radar/b" },
			      { "time": 1798030200, "path": "/v2/radar/c" }
			    ]
			  }
			}
			""");

		var selected = RadarLoop.SelectWindow(RadarLoop.ParseRainViewerFrames(json), TenMinutes);
		Assert.Equal(2, selected.Count);
		Assert.Equal(1798029600, selected[0].UnixTime);
		Assert.Equal(1798030200, selected[1].UnixTime);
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
	public void Player_SingleFrame_DoesNotMove()
	{
		var player = new RadarLoopPlayer(1);
		Assert.Equal(0, player.Index);
		Assert.Equal(0, player.Advance());
		Assert.Equal(0, player.Advance());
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
		Assert.Contains("2 frames", RadarLoop.StatusLine([Frame(1_798_029_600), Frame(1_798_030_200)]));
	}
}
