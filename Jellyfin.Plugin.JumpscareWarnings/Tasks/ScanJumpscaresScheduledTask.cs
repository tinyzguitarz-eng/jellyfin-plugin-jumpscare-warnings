using Jellyfin.Plugin.JumpscareWarnings.Services;
using MediaBrowser.Model.Tasks;

namespace Jellyfin.Plugin.JumpscareWarnings.Tasks;

public sealed class ScanJumpscaresScheduledTask : IScheduledTask
{
    public const string TaskKey = "JumpscareWarningsLibraryScan";

    private readonly JumpscareScannerService _scanner;

    public ScanJumpscaresScheduledTask(JumpscareScannerService scanner)
    {
        _scanner = scanner;
    }

    public string Name => "Scan Library for Jumpscare Warnings";

    public string Key => TaskKey;

    public string Description =>
        "Scans movies and episodes using community jumpscare databases with local FFmpeg audio-spike fallback " +
        "and generates standalone and merged .srt warning subtitles.";

    public string Category => "Jumpscare Warnings";

    public Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        return _scanner.ScanLibraryAsync(progress, cancellationToken);
    }

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
    {
        yield return new TaskTriggerInfo
        {
            Type = TaskTriggerInfoType.DailyTrigger,
            TimeOfDayTicks = TimeSpan.FromHours(3).Ticks
        };
    }
}
