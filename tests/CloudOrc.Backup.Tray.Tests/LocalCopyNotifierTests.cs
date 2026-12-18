using System.Windows.Forms;
using CloudOrc.Backup.Tray.Protocol;

namespace CloudOrc.Backup.Tray.Tests;

public sealed class LocalCopyNotifierTests
{
    private static LocalStatusResponse Status(string? jobId, string state = "SUCCEEDED", string? reason = null) => new()
    {
        Ok = true,
        State = "CONNECTED",
        LastLocalCopy = jobId is null ? null : new LocalCopyNotice { JobId = jobId, State = state, ReasonCode = reason }
    };

    [Fact]
    public void WhatWasFinishedBeforeTheTrayStartedIsNotAnnounced()
    {
        var n = new LocalCopyNotifier();
        Assert.Null(n.Next(Status("job-1")));
        Assert.Null(n.Next(Status("job-1")));
    }

    [Fact]
    public void ANewFinishedDownloadIsAnnouncedOnce()
    {
        var n = new LocalCopyNotifier();
        Assert.Null(n.Next(Status(null)));
        var first = n.Next(Status("job-2"));
        Assert.NotNull(first);
        Assert.Equal("Server backup downloaded", first!.Title);
        Assert.Equal(ToolTipIcon.Info, first.Icon);
        Assert.Null(n.Next(Status("job-2")));
    }

    [Fact]
    public void FailuresAndWarningsSaySoInPlainWords()
    {
        var n = new LocalCopyNotifier();
        n.Next(Status("a"));
        var failed = n.Next(Status("b", "FAILED", "LOCAL_DISK_FULL"));
        Assert.Equal(ToolTipIcon.Error, failed!.Icon);
        Assert.Contains("disk space", failed.Text);
        var guard = n.Next(Status("c", "PARTIAL", "LOCAL_MIRROR_GUARD"));
        Assert.Equal(ToolTipIcon.Warning, guard!.Icon);
        Assert.Contains("kept its copies", guard.Text);
    }

    [Fact]
    public void ErrorsAndCancelledJobsShowNothing()
    {
        var n = new LocalCopyNotifier();
        n.Next(Status("a"));
        Assert.Null(n.Next(new LocalStatusResponse { Ok = false, State = "OFFLINE" }));
        Assert.Null(n.Next(Status("b", "CANCELLED")));
    }

    [Fact]
    public void StatusJsonFromTheAgentCarriesTheLastDownload()
    {
        const string json = """{"ok":true,"state":"CONNECTED","lastLocalCopy":{"jobId":"j9","state":"SUCCEEDED","endedAt":"2026-12-18T10:00:00+05:30","reasonCode":null}}""";
        var status = System.Text.Json.JsonSerializer.Deserialize<LocalStatusResponse>(json)!;
        Assert.Equal("j9", status.LastLocalCopy!.JobId);
        Assert.Equal("SUCCEEDED", status.LastLocalCopy.State);
    }
}
