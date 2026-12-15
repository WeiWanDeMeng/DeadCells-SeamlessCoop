using System.Diagnostics;
using System.Threading;
using Serilog;

namespace SeamlessCoop.Network;

/// <summary>Allocation-free aggregate transport diagnostics. Individual packets are never logged.</summary>
internal static class NetTrafficDiagnostics
{
    private static long _sentLines;
    private static long _sentBytes;
    private static long _receivedLines;
    private static long _receivedBytes;
    private static long _sendErrors;
    private static long _budgetDrops;
    private static long _lastFlushTicks;
    private static long _maxDispatchTicks, _positionLines, _stateBytes, _moveBytes;

    public static void RecordSent(int bytes, string line)
    {
        Interlocked.Increment(ref _sentLines);
        Interlocked.Add(ref _sentBytes, Math.Max(0, bytes));
        if (line.Length > 0 && char.IsAsciiDigit(line[0])) Interlocked.Increment(ref _positionLines);
        else if (line.StartsWith("MOBSTATE", StringComparison.Ordinal)) Interlocked.Add(ref _stateBytes, bytes);
        else if (line.StartsWith("MOBMOVE|", StringComparison.Ordinal)) Interlocked.Add(ref _moveBytes, bytes);
    }

    internal static void RecordDispatchDelay(long queuedAt)
    {
        long ticks = Stopwatch.GetTimestamp() - queuedAt;
        long previous = Volatile.Read(ref _maxDispatchTicks);
        while (ticks > previous)
        {
            long seen = Interlocked.CompareExchange(ref _maxDispatchTicks, ticks, previous);
            if (seen == previous) break;
            previous = seen;
        }
    }

    // Count bytes at the transport boundary (including UTF-8 and delimiters),
    // and count complete non-empty records once, before fast/main thread dispatch.
    public static void RecordReceivedBytes(int bytes) => Interlocked.Add(ref _receivedBytes, bytes);
    public static void RecordReceivedLine() => Interlocked.Increment(ref _receivedLines);

    public static void RecordSendError()
    {
        Interlocked.Increment(ref _sendErrors);
    }

    public static void RecordBudgetDrop()
    {
        Interlocked.Increment(ref _budgetDrops);
    }

    public static void TryFlush(ILogger log, string role)
    {
        var now = Stopwatch.GetTimestamp();
        var previous = Interlocked.Read(ref _lastFlushTicks);
        if (previous != 0 && now - previous < Stopwatch.Frequency * 5L)
            return;
        if (Interlocked.CompareExchange(ref _lastFlushTicks, now, previous) != previous) return;

        var sentLines = Interlocked.Exchange(ref _sentLines, 0);
        var sentBytes = Interlocked.Exchange(ref _sentBytes, 0);
        var receivedLines = Interlocked.Exchange(ref _receivedLines, 0);
        var receivedBytes = Interlocked.Exchange(ref _receivedBytes, 0);
        var sendErrors = Interlocked.Exchange(ref _sendErrors, 0);
        var budgetDrops = Interlocked.Exchange(ref _budgetDrops, 0);
        var waitMs = Interlocked.Exchange(ref _maxDispatchTicks, 0) * 1000.0 / Stopwatch.Frequency;

        log.Information(
            "[NetTraffic] PERF role={Role} sentLines={SentLines} sentBytes={SentBytes} receivedLines={ReceivedLines} receivedBytes={ReceivedBytes} sendErrors={SendErrors} budgetDrops={BudgetDrops} positionLines={Positions} mobStateBytes={State} mobMoveBytes={Move} maxDispatchWaitMs={Wait:F1} windowMs={Window:F0}",
            role ?? string.Empty,
            sentLines,
            sentBytes,
            receivedLines,
            receivedBytes,
            sendErrors,
            budgetDrops, Interlocked.Exchange(ref _positionLines, 0), Interlocked.Exchange(ref _stateBytes, 0),
            Interlocked.Exchange(ref _moveBytes, 0), waitMs, previous == 0 ? 0 : Stopwatch.GetElapsedTime(previous, now).TotalMilliseconds);
    }
}
