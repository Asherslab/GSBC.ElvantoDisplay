using System.Net.Sockets;
using GSBC.ElvantoDisplay.Contracts;

namespace GSBC.ElvantoDisplay.Server.Spectrum;

/// <summary>
/// The RF Explorer, through its bridge (tools/rfbridge): the server runs in a VM on the Mac mini, which can't reach the USB
/// port, so the bridge on the Mac mini holds the port and passes its bytes both ways over TCP. RF_EXPLORER is the bridge's
/// address ("192.168.5.2:7352": the Mac mini's own loopback, as Lima's VM reaches it). Unset, there is no RF Explorer.
///
/// Stays connected for as long as the server runs, so the page opens on a sweep at once. A connection that goes 10 s without
/// a sweep is asked to start again, then dropped after another 10 s; a lost or refused one is tried again every 5 s, backing
/// off to 30 s.
/// </summary>
public sealed class RfExplorer(IConfiguration config, ILogger<RfExplorer> log) : BackgroundService
{
    static readonly TimeSpan Quiet = TimeSpan.FromSeconds(10);

    /// <summary>The state the page shows, and the latest sweep. A new one replaces it whole, so a reader never sees half of one.</summary>
    public sealed record Snapshot(SpectrumStatus Status, int StatusVersion, byte[]? Sweep, long SweepNumber);

    readonly string? _address = config["RF_EXPLORER"] is { Length: > 0 } a ? a.Trim() : null;
    readonly SemaphoreSlim _write = new(1, 1);
    readonly Lock _gate = new();
    Snapshot _now = null!;
    TaskCompletionSource _next = new(TaskCreationOptions.RunContinuationsAsynchronously);
    TaskCompletionSource<SpectrumRange> _nextConfig = new(TaskCreationOptions.RunContinuationsAsynchronously);
    NetworkStream? _stream;

    public Snapshot Now
    {
        get
        {
            lock (_gate)
                return _now ??= new Snapshot(new SpectrumStatus(_address is not null, false,
                    _address is null ? "The server hasn't been told where the RF Explorer is (RF_EXPLORER)." : "Connecting to the RF Explorer…",
                    null, null, null), 0, null, 0);
        }
    }

    /// <summary>Completes at the next change: a sweep, or the status.</summary>
    public Task Next => Volatile.Read(ref _next).Task;

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        if (_address is null) return;
        if (!TryParse(_address, out string host, out int port))
        {
            SetStatus(s => s with { Problem = $"RF_EXPLORER should be the bridge's host:port, such as 192.168.5.2:7352, not \"{_address}\"." });
            return;
        }

        TimeSpan wait = TimeSpan.FromSeconds(5);
        while (!stop.IsCancellationRequested)
        {
            bool heard = false;
            try
            {
                heard = await RunAsync(host, port, stop);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
            catch (Exception e) when (e is SocketException or IOException or OperationCanceledException or TimeoutException)
            {
                log.LogDebug(e, "RF Explorer bridge at {Address}", _address);
                if (Now.Status.Problem is null || Now.Status.Connected)
                    SetStatus(s => s with { Connected = false, Problem = e is SocketException
                        ? "Can't reach the RF Explorer's bridge on the Mac mini."
                        : "The RF Explorer stopped answering." });
            }
            finally
            {
                _stream = null;
            }
            wait = heard ? TimeSpan.FromSeconds(5) : TimeSpan.FromSeconds(Math.Min(30, wait.TotalSeconds * 2));
            await Task.Delay(wait, stop).ContinueWith(_ => { }, TaskScheduler.Default);
        }
    }

    /// <summary>One connection to the bridge, until it drops: whether a sweep came through it.</summary>
    async Task<bool> RunAsync(string host, int port, CancellationToken stop)
    {
        using var client = new TcpClient { NoDelay = true };
        using (var connecting = CancellationTokenSource.CreateLinkedTokenSource(stop))
        {
            connecting.CancelAfter(TimeSpan.FromSeconds(5));
            await client.ConnectAsync(host, port, connecting.Token);
        }
        var stream = client.GetStream();
        _stream = stream;
        await SendAsync(RfExplorerCommands.Start, stop);

        var reader = new RfExplorerReader();
        bool heard = false;
        string? model = null, firmware = null;
        reader.Model += (m, f) => (model, firmware) = (m, f);
        reader.Config += range =>
        {
            SetStatus(s => s with { Range = range, Model = model ?? s.Model, Firmware = firmware ?? s.Firmware });
            Interlocked.Exchange(ref _nextConfig, new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult(range);
        };
        reader.Line += line =>
        {
            if (line.StartsWith("BRIDGE:NODEVICE", StringComparison.Ordinal))
                SetStatus(s => s with { Connected = false, Problem = "No RF Explorer is plugged into the Mac mini." });
        };
        reader.Sweep += sweep =>
        {
            heard = true;
            lock (_gate)
            {
                // A sweep only counts once the config says what it covers.
                if (_now.Status.Range is not { } range || range.Points != sweep.Length) return;
                var status = _now.Status.Connected ? _now.Status : _now.Status with { Connected = true, Problem = null };
                _now = _now with { Status = status, StatusVersion = _now.StatusVersion + (status == _now.Status ? 0 : 1), Sweep = sweep, SweepNumber = _now.SweepNumber + 1 };
            }
            Wake();
        };

        byte[] buffer = new byte[8192];
        DateTime lastSweep = DateTime.UtcNow;
        bool nudged = false;
        long seen = Now.SweepNumber;
        while (true)
        {
            using var read = CancellationTokenSource.CreateLinkedTokenSource(stop);
            read.CancelAfter(Quiet);
            int n;
            try
            {
                n = await stream.ReadAsync(buffer, read.Token);
            }
            catch (OperationCanceledException) when (!stop.IsCancellationRequested)
            {
                n = -1;   // quiet for a while: decided below
            }
            if (n == 0)
            {
                if (Now.Status.Problem is null || Now.Status.Connected)
                    SetStatus(s => s with { Connected = false, Problem = "The RF Explorer stopped answering." });
                return heard;
            }
            if (n > 0)
                reader.Feed(buffer.AsSpan(0, n));
            if (Now.SweepNumber != seen)
            {
                (seen, lastSweep, nudged) = (Now.SweepNumber, DateTime.UtcNow, false);
                continue;
            }
            if (DateTime.UtcNow - lastSweep < Quiet) continue;
            if (nudged) throw new TimeoutException("No sweep from the RF Explorer");
            // Its own menu, or a moment unplugged, can stop the stream: ask again once.
            await SendAsync(RfExplorerCommands.Start, stop);
            (lastSweep, nudged) = (DateTime.UtcNow, true);
        }
    }

    /// <summary>
    /// Sweeps from <paramref name="startKHz"/> to <paramref name="stopKHz"/>: the range it took (the device rounds to what it can do),
    /// or why it can't.
    /// </summary>
    public async Task<(SpectrumRange? Range, string? Problem)> TuneAsync(long startKHz, long stopKHz, CancellationToken ct)
    {
        SpectrumStatus status = Now.Status;
        if (!status.Connected || status.Range is not { } range)
            return (null, status.Problem ?? "The RF Explorer isn't connected.");
        if (stopKHz <= startKHz)
            return (null, "The stop frequency has to be above the start.");
        if (startKHz < range.MinKHz || stopKHz > range.MaxKHz)
            return (null, $"This RF Explorer sweeps {Mhz(range.MinKHz)} to {Mhz(range.MaxKHz)} MHz.");
        if (stopKHz - startKHz > range.MaxSpanKHz)
            return (null, $"It sweeps at most {Mhz(range.MaxSpanKHz)} MHz at once.");

        Task<SpectrumRange> answer = Volatile.Read(ref _nextConfig).Task;
        await SendAsync(RfExplorerCommands.Range(startKHz, stopKHz, range.TopDbm, range.BottomDbm), ct);
        log.LogInformation("spectrum: tuned to {Start}-{Stop} kHz", startKHz, stopKHz);
        try
        {
            return (await answer.WaitAsync(TimeSpan.FromSeconds(3), ct), null);
        }
        catch (TimeoutException)
        {
            return (null, "The RF Explorer didn't take the new range. Check its screen isn't in a menu.");
        }
    }

    static string Mhz(long kHz) => (kHz / 1000.0).ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);

    async Task SendAsync(byte[] command, CancellationToken ct)
    {
        var stream = _stream ?? throw new IOException("Not connected to the RF Explorer's bridge");
        await _write.WaitAsync(ct);
        try
        {
            await stream.WriteAsync(command, ct);
        }
        finally
        {
            _write.Release();
        }
    }

    void SetStatus(Func<SpectrumStatus, SpectrumStatus> change)
    {
        _ = Now;
        lock (_gate)
        {
            var status = change(_now.Status);
            if (status == _now.Status) return;
            _now = _now with { Status = status, StatusVersion = _now.StatusVersion + 1, Sweep = status.Connected ? _now.Sweep : null };
        }
        Wake();
    }

    void Wake() => Interlocked.Exchange(ref _next, new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();

    static bool TryParse(string address, out string host, out int port)
    {
        int colon = address.LastIndexOf(':');
        host = colon > 0 ? address[..colon] : "";
        port = 0;
        return colon > 0 && int.TryParse(address[(colon + 1)..], out port) && port is > 0 and < 65536;
    }
}
