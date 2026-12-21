using System.Diagnostics;

internal sealed record FileReceipt(string FileName, long Bytes, string Sha256, int UploadCount, double DurationMs,
    double? KibibytesPerSecond);

internal sealed class Printer(PrinterOptions options)
{
    private readonly object gate = new();
    private readonly Dictionary<string, FileReceipt> files = new(StringComparer.Ordinal);
    private string status = "ready";
    private string fileName = "";
    private double elapsedSeconds;
    private long startedAt;
    private int uploadAttempts;
    private int startCount;
    private int remainingDroppedStarts = options.DropStartResponses;
    private bool errorInjected;

    public PrinterOptions Options => options;

    public bool Matches(string? serialNumber, string? checkCode) =>
        serialNumber == options.SerialNumber && checkCode == options.CheckCode;

    public bool ShouldFailUpload()
    {
        lock (gate)
            return ++uploadAttempts <= options.FailUploadAttempts;
    }

    public void Receive(string name, long bytes, string sha256, TimeSpan duration)
    {
        lock (gate)
        {
            var count = files.GetValueOrDefault(name)?.UploadCount ?? 0;
            files[name] = new(name, bytes, sha256, count + 1, duration.TotalMilliseconds,
                duration > TimeSpan.Zero ? bytes / 1024d / duration.TotalSeconds : null);
        }
    }

    public (int Code, bool DropResponse) Start(string name)
    {
        lock (gate)
        {
            Update();
            if (status != "ready")
                return (2, false);
            if (!files.ContainsKey(name))
                return (3, false);

            fileName = name;
            status = "printing";
            elapsedSeconds = 0;
            startedAt = Stopwatch.GetTimestamp();
            errorInjected = false;
            startCount++;
            if (remainingDroppedStarts > 0)
            {
                remainingDroppedStarts--;
                return (0, true);
            }

            return (0, false);
        }
    }

    public void Control(string? command, string? action)
    {
        lock (gate)
        {
            Update();
            switch (command, action, status)
            {
                case ("jobCtl_cmd", "pause", "printing"):
                    status = "pause";
                    break;
                case ("jobCtl_cmd", "continue", "pause" or "error"):
                    status = "printing";
                    startedAt = Stopwatch.GetTimestamp();
                    break;
                case ("jobCtl_cmd", "cancel", "printing" or "pause" or "error"):
                    status = "cancel";
                    break;
                case ("stateCtrl_cmd", "setClearPlatform", "completed" or "cancel"):
                    status = "ready";
                    elapsedSeconds = 0;
                    fileName = "";
                    break;
            }
        }
    }

    public object Detail()
    {
        lock (gate)
        {
            Update();
            var printSeconds = Math.Clamp(elapsedSeconds - options.PreparationSeconds, 0, options.PrintSeconds);
            var progress = printSeconds / options.PrintSeconds;
            return new
            {
                name = options.Name,
                pid = 0x23,
                status,
                printFileName = fileName,
                printDuration = (int)printSeconds,
                estimatedTime = status is "ready" or "cancel" ? 0 : options.PrintSeconds - printSeconds,
                printLayer = printSeconds > 0 ? Math.Max(1, (int)(100 * progress)) : 0,
                targetPrintLayer = fileName.Length == 0 ? 0 : 100,
                printProgress = progress,
            };
        }
    }

    public object Statistics()
    {
        lock (gate)
            return new { uploadAttempts, startCount, files = files.Values.OrderBy(file => file.FileName).ToArray() };
    }

    private void Update()
    {
        if (status != "printing")
            return;

        var now = Stopwatch.GetTimestamp();
        elapsedSeconds += Stopwatch.GetElapsedTime(startedAt, now).TotalSeconds;
        startedAt = now;
        if (!errorInjected && options.ErrorAtProgress is { } progress &&
            elapsedSeconds >= options.PreparationSeconds + options.PrintSeconds * progress)
        {
            elapsedSeconds = options.PreparationSeconds + options.PrintSeconds * progress;
            errorInjected = true;
            status = "error";
        }
        else if (elapsedSeconds >= (double)options.PreparationSeconds + options.PrintSeconds)
        {
            status = "completed";
        }
    }
}
