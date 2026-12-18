using System.Windows.Forms;
using CloudOrc.Backup.Tray.Protocol;

namespace CloudOrc.Backup.Tray;

/// <summary>
/// "Download to my computer": shows ONE notification when a new download of the server backup has
/// finished (downloaded / downloaded with warnings / failed). What was already finished when the tray
/// started is not announced again.
/// </summary>
public sealed class LocalCopyNotifier
{
    private bool _primed;
    private string? _lastJobId;

    public sealed record Notice(string Title, string Text, ToolTipIcon Icon);

    /// <summary>Feeds the latest status; returns the notification to show, or null.</summary>
    public Notice? Next(LocalStatusResponse? status)
    {
        if (status is null || !status.Ok)
        {
            return null;
        }

        var copy = status.LastLocalCopy;
        if (!_primed)
        {
            _primed = true;
            _lastJobId = copy?.JobId;
            return null;
        }

        if (copy is null || string.IsNullOrEmpty(copy.JobId) || copy.JobId == _lastJobId)
        {
            return null;
        }

        _lastJobId = copy.JobId;
        return Describe(copy);
    }

    public static Notice? Describe(LocalCopyNotice copy) => copy.State switch
    {
        "SUCCEEDED" => new Notice("Server backup downloaded", "The newest backup of your CloudOrc server is now on this computer.", ToolTipIcon.Info),
        "PARTIAL" => new Notice(
            "Server backup downloaded with warnings",
            copy.ReasonCode == "LOCAL_MIRROR_GUARD"
                ? "Many files were removed on the server, so this computer kept its copies to be safe."
                : "Some files could not be downloaded. Open the CloudOrc portal for details.",
            ToolTipIcon.Warning),
        "FAILED" => new Notice("Server backup download failed", FailureText(copy.ReasonCode), ToolTipIcon.Error),
        _ => null
    };

    private static string FailureText(string? reasonCode) => reasonCode switch
    {
        "LOCAL_DISK_FULL" => "Not enough free disk space. Free up space or choose another drive in the portal.",
        "LOCAL_TARGET_INVALID" => "The download folder cannot be used. Choose another folder in the portal.",
        _ => "The download will be tried again at the next scheduled time. Open the CloudOrc portal for details."
    };
}
