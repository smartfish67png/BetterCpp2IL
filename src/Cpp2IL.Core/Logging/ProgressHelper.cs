using System;
using System.Diagnostics;
using System.Text;

namespace Cpp2IL.Core.Logging;

/// <summary>
/// Renders progress bars and timing information through the Logger system.
/// </summary>
public static class ProgressHelper
{
    private static readonly object _lock = new();
    private static string _lastProgressMessage = "";
    private static readonly Stopwatch _globalStopwatch = Stopwatch.StartNew();

    /// <summary>
    /// Renders a progress bar to the logger. Uses \r to overwrite the previous line.
    /// </summary>
    public static void Report(string label, int current, int total, string? extraInfo = null)
    {
        if (total <= 0) return;

        var percent = Math.Min(100, (int)((current / (float)total) * 100));
        var barWidth = 30;
        var filled = (int)((current / (float)total) * barWidth);
        filled = Math.Min(filled, barWidth);

        var bar = new StringBuilder();
        bar.Append('[');
        for (var i = 0; i < barWidth; i++)
            bar.Append(i < filled ? '\u2588' : '\u2591');
        bar.Append(']');
        bar.Append($" {percent,3}%");
        bar.Append($" ({current:N0}/{total:N0})");

        if (!string.IsNullOrEmpty(extraInfo))
            bar.Append($" | {extraInfo}");

        var elapsed = _globalStopwatch.Elapsed;
        bar.Append($" | {elapsed.Minutes:D2}:{elapsed.Seconds:D2}.{elapsed.Milliseconds:D3}");

        if (current > 0 && current < total)
        {
            var remaining = TimeSpan.FromTicks((long)((elapsed.Ticks / (float)current) * (total - current)));
            bar.Append($" | ETA {remaining.Minutes:D2}:{remaining.Seconds:D2}");
        }

        var message = $"\r{label} {bar}";

        lock (_lock)
        {
            Logger.Info(message, "Progress");
            _lastProgressMessage = message;
        }
    }

    /// <summary>
    /// Finalizes the progress bar (writes a newline to move past it).
    /// </summary>
    public static void Finish(string? finalMessage = null)
    {
        lock (_lock)
        {
            if (!string.IsNullOrEmpty(finalMessage))
                Logger.InfoNewline(finalMessage!, "Progress");
            else
                Logger.InfoNewline("", "Progress");
            _lastProgressMessage = "";
        }
    }

    /// <summary>
    /// Reports a timed step with a checkmark.
    /// </summary>
    public static void StepComplete(string stepName, TimeSpan elapsed)
    {
        var timeStr = elapsed.TotalMinutes >= 1
            ? $"{elapsed.TotalMinutes:F1}m"
            : elapsed.TotalSeconds >= 1
                ? $"{elapsed.TotalSeconds:F2}s"
                : $"{elapsed.TotalMilliseconds:F0}ms";

        Logger.InfoNewline($"  \u2713 {stepName} ({timeStr})", "Progress");
    }

    /// <summary>
    /// Reports an info line during a multi-step process.
    /// </summary>
    public static void Info(string message)
    {
        Logger.InfoNewline($"  {message}", "Progress");
    }

    /// <summary>
    /// Prints a separator line.
    /// </summary>
    public static void Separator()
    {
        Logger.InfoNewline(new string('\u2500', 60), "Progress");
    }

    /// <summary>
    /// Elapsed time since the helper was created.
    /// </summary>
    public static TimeSpan Elapsed => _globalStopwatch.Elapsed;

    /// <summary>
    /// Resets the global stopwatch (for benchmarking a specific section).
    /// </summary>
    public static void ResetTimer()
    {
        _globalStopwatch.Restart();
    }
}
