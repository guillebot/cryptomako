using System.Diagnostics;
using CryptoMako.App;
using Xunit;

namespace CryptoMako.Vault.Tests;

public class UiResponsivenessTests
{
    private sealed class FakeClock
    {
        public long Now;
        public long Read() => Now;
        public void AdvanceMs(double ms) => Now += (long)(ms / 1000.0 * Stopwatch.Frequency);
    }

    [Fact]
    public void Coalescer_applies_nothing_when_clean()
    {
        var clock = new FakeClock();
        var c = new UiUpdateCoalescer(TimeSpan.FromMilliseconds(100), clock.Read);
        clock.AdvanceMs(1000);
        Assert.False(c.TryBeginApply());
    }

    [Fact]
    public void Coalescer_collapses_a_burst_into_one_apply()
    {
        var clock = new FakeClock();
        var c = new UiUpdateCoalescer(TimeSpan.FromMilliseconds(100), clock.Read);
        for (var i = 0; i < 5000; i++) c.MarkDirty();
        Assert.True(c.TryBeginApply());
        Assert.False(c.TryBeginApply());
        Assert.Equal(5000, c.Requests);
        Assert.Equal(1, c.Applies);
    }

    [Fact]
    public void Coalescer_limits_applies_to_ten_per_second()
    {
        var clock = new FakeClock();
        var c = new UiUpdateCoalescer(TimeSpan.FromMilliseconds(100), clock.Read);
        // 10 seconds of backup progress: 200 events per second, UI polled every 10 ms.
        var applies = 0;
        for (var t = 0; t < 10_000; t += 10)
        {
            clock.Now = (long)(t / 1000.0 * Stopwatch.Frequency);
            c.MarkDirty();
            c.MarkDirty();
            if (c.TryBeginApply()) applies++;
        }
        Assert.InRange(applies, 1, 101);
        Assert.True(applies >= 95, $"expected about 100 applies in 10 s, got {applies}");
    }

    [Fact]
    public void Coalescer_keeps_pending_change_until_interval_passes()
    {
        var clock = new FakeClock();
        var c = new UiUpdateCoalescer(TimeSpan.FromMilliseconds(100), clock.Read);
        c.MarkDirty();
        Assert.True(c.TryBeginApply());
        c.MarkDirty();
        clock.AdvanceMs(40);
        Assert.False(c.TryBeginApply());
        Assert.True(c.HasPending);
        clock.AdvanceMs(60);
        Assert.True(c.TryBeginApply());
        Assert.False(c.HasPending);
    }

    [Fact]
    public void LogViewCache_renders_only_when_visible_and_changed()
    {
        var cache = new LogViewCache();
        Assert.True(cache.NeedsRender(0));
        cache.MarkRendered(0);
        Assert.False(cache.NeedsRender(0));
        Assert.True(cache.NeedsRender(1));

        // Switch to the Backup tab: log changes are not painted while hidden.
        Assert.False(cache.SetVisible(false, 5));
        Assert.False(cache.NeedsRender(6));

        // Switch back: paint once from the cached log, then nothing until it changes again.
        Assert.True(cache.SetVisible(true, 6));
        cache.MarkRendered(6);
        Assert.False(cache.SetVisible(true, 6));
        Assert.False(cache.NeedsRender(6));
        Assert.True(cache.NeedsRender(7));
    }

    [Fact]
    public void LogViewCache_returning_to_unchanged_log_does_not_repaint()
    {
        var cache = new LogViewCache();
        cache.MarkRendered(3);
        cache.SetVisible(false, 3);
        Assert.False(cache.SetVisible(true, 3));
    }

    [Fact]
    public void StallDetector_flags_only_waits_over_threshold()
    {
        long ms(double v) => (long)(v / 1000.0 * Stopwatch.Frequency);
        Assert.Equal(0, UiStallDetector.StallMs(100, 50));
        var s = UiStallDetector.StallMs(0, ms(75));
        Assert.InRange(s, 74.9, 75.1);
        Assert.False(UiStallDetector.IsStall(50));
        Assert.False(UiStallDetector.IsStall(12));
        Assert.True(UiStallDetector.IsStall(50.5));
        Assert.True(UiStallDetector.IsStall(2400));
    }

    [Fact]
    public void StallDetector_formats_duration_and_context()
    {
        var t = new DateTime(2026, 12, 16, 12, 0, 0, 250);
        Assert.Equal("2026-12-16 12:00:00.250 ui-stall 1234 ms context=tab-switch:Backup", UiStallDetector.FormatLine(t, 1234.4, "tab-switch:Backup"));
        Assert.EndsWith("context=idle", UiStallDetector.FormatLine(t, 60, "  "));
        Assert.EndsWith("context=a b", UiStallDetector.FormatLine(t, 60, "a\nb"));
        var summary = UiStallDetector.FormatSummary(t, TimeSpan.FromSeconds(60), 600, 2, 310.2);
        Assert.Contains("heartbeats=600", summary);
        Assert.Contains("stalls-over-50ms=2", summary);
        Assert.Contains("max=310 ms", summary);
    }

    [Fact]
    public void CappedLogFile_rotates_when_over_limit()
    {
        var dir = Path.Combine(Path.GetTempPath(), "cryptomako-caplog-" + Guid.NewGuid().ToString("N"));
        try
        {
            var path = Path.Combine(dir, "ui-stalls.log");
            var log = new CappedLogFile(path, maxBytes: 1024);
            for (var i = 0; i < 200; i++)
                log.Append($"line {i:D4} " + new string('x', 40));
            Assert.True(File.Exists(path));
            Assert.True(File.Exists(log.BackupPath));
            Assert.True(new FileInfo(path).Length < 1024 + 100);
            Assert.True(new FileInfo(log.BackupPath).Length < 1024 + 100);
            Assert.Contains("line 0199", File.ReadAllText(path));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* ignore */ }
        }
    }

    [Fact]
    public void LogBuffer_append_is_bounded_and_versions_increase()
    {
        var buf = new LogBuffer(maxLines: 3);
        var v0 = buf.Version;
        for (var i = 1; i <= 5; i++) buf.Append("l" + i);
        Assert.Equal(3, buf.Count);
        Assert.Equal("l3\nl4\nl5", buf.Text);
        Assert.Equal(v0 + 5, buf.Version);
    }

    [Fact]
    public void LogBuffer_tail_returns_only_the_newest_lines()
    {
        var buf = new LogBuffer();
        for (var i = 1; i <= 1000; i++) buf.Append("l" + i);
        var tail = buf.Tail(3);
        Assert.Equal("l998\nl999\nl1000", tail);
        Assert.Equal(buf.Text, buf.Tail(5000));
        Assert.Equal(buf.Text, buf.Tail(1000));
        Assert.Equal("", buf.Tail(0));
    }

    [Fact]
    public void Log_coalescer_redraws_at_most_twice_per_second()
    {
        var clock = new FakeClock();
        var c = new UiUpdateCoalescer(TimeSpan.FromMilliseconds(500), clock.Read);
        var applies = 0;
        for (var t = 0; t < 2000; t += 100)
        {
            c.MarkDirty();
            if (c.TryBeginApply()) applies++;
            clock.AdvanceMs(100);
        }
        Assert.Equal(4, applies);
    }
}
