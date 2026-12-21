using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using GSBC.ElvantoDisplay.Contracts;
using GSBC.ElvantoDisplay.Server.Spectrum;

namespace GSBC.ElvantoDisplay.Tests;

/// <summary>Reading what the RF Explorer says, from bytes a real one sent.</summary>
public sealed class RfExplorerReaderTests
{
    static byte[] Capture() => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "rfe-capture.bin"));

    static (List<SpectrumRange> Configs, List<(string, string)> Models, List<byte[]> Sweeps) Read(IEnumerable<byte[]> chunks)
    {
        var reader = new RfExplorerReader();
        List<SpectrumRange> configs = [];
        List<(string, string)> models = [];
        List<byte[]> sweeps = [];
        reader.Config += configs.Add;
        reader.Model += (m, f) => models.Add((m, f));
        reader.Sweep += sweeps.Add;
        foreach (byte[] chunk in chunks)
            reader.Feed(chunk);
        return (configs, models, sweeps);
    }

    [Fact]
    public void A_real_RF_Explorer_s_config_model_and_sweeps_are_read()
    {
        var (configs, models, sweeps) = Read([Capture()]);
        Assert.Equal([("WSUB1G", "01.34")], models);
        SpectrumRange range = Assert.Single(configs);
        Assert.Equal(new SpectrumRange(657_667_000, 99_081, 112, 240_000, 960_000, 300_000, 110, 30, -120), range);
        Assert.Equal(668_664_991, range.StopHz);
        Assert.True(sweeps.Count >= 5);
        Assert.All(sweeps, s => Assert.Equal(112, s.Length));
        // Readings are half-dB below 0 dBm: a quiet band reads around -100 to -115 dBm.
        Assert.All(sweeps.SelectMany(s => s), b => Assert.InRange(-b / 2.0, -130, 0));
    }

    [Fact]
    public void Bytes_arriving_one_at_a_time_read_the_same()
    {
        byte[] capture = Capture();
        var whole = Read([capture]);
        var trickled = Read(capture.Select(b => new[] { b }));
        Assert.Equal(whole.Configs, trickled.Configs);
        Assert.Equal(whole.Sweeps.Count, trickled.Sweeps.Count);
        Assert.True(whole.Sweeps.Zip(trickled.Sweeps).All(p => p.First.SequenceEqual(p.Second)));
    }

    [Fact]
    public void A_sweep_holding_CR_LF_readings_is_read_by_its_count()
    {
        byte[] readings = [200, (byte)'\r', (byte)'\n', 190, (byte)'#', (byte)'$'];
        byte[] sweep = [(byte)'$', (byte)'S', (byte)readings.Length, .. readings, (byte)'\r', (byte)'\n'];
        var (_, _, sweeps) = Read([[.. "noise\r\n"u8], sweep, sweep]);
        Assert.Equal(2, sweeps.Count);
        Assert.All(sweeps, s => Assert.Equal(readings, s));
    }

    [Fact]
    public void Commands_are_framed_with_their_length()
    {
        Assert.Equal("#\u0004C0", Encoding.Latin1.GetString(RfExplorerCommands.Start));
        Assert.Equal("# C2-F:0520000,0694000,0030,-120", Encoding.Latin1.GetString(RfExplorerCommands.Range(520_000, 694_000, 30, -120)));
        Assert.Equal(32, RfExplorerCommands.Range(520_000, 694_000, 30, -120)[1]);
    }
}

/// <summary>The spectrum through the server, from a fake bridge that answers as the RF Explorer does.</summary>
public sealed class SpectrumTests(DeskFactory desk) : IClassFixture<DeskFactory>
{
    static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    async Task<SpectrumStatus> ConnectedAsync(HttpClient client)
    {
        var until = DateTime.UtcNow + Patience;
        while (true)
        {
            SpectrumStatus status = await (await client.GetAsync("/api/spectrum")).JsonAsync<SpectrumStatus>();
            if (status.Connected || DateTime.UtcNow > until) return status;
            await Task.Delay(50);
        }
    }

    [Fact]
    public async Task Watching_shows_the_range_and_streams_its_sweeps()
    {
        HttpClient viewer = await desk.SignedInAsync(Permissions.SpectrumView);
        SpectrumStatus status = await ConnectedAsync(viewer);
        Assert.True(status is { SetUp: true, Connected: true, Problem: null, Model: "WSUB1G", Firmware: "01.34" });
        Assert.Equal(112, status.Range!.Points);

        using var stream = new StreamReader(await viewer.GetStreamAsync("/api/spectrum/stream"));
        using var cts = new CancellationTokenSource(Patience);
        var (name, data) = await EventAsync(stream, cts.Token);
        Assert.Equal(("status", true), (name, data.StartsWith('{')));
        (name, data) = await EventAsync(stream, cts.Token);
        Assert.Equal(("channels", true), (name, data.StartsWith('[')));
        (name, data) = await EventAsync(stream, cts.Token);
        Assert.Equal("message", name);
        byte[] sweep = Convert.FromBase64String(data);
        Assert.Equal(112, sweep.Length);
        Assert.Equal(FakeRfExplorer.Peak, sweep[FakeRfExplorer.PeakAt]);
    }

    [Fact]
    public async Task Tuning_needs_its_permission_and_a_range_the_device_can_sweep()
    {
        HttpClient nobody = await desk.SignedInAsync();
        HttpClient viewer = await desk.SignedInAsync(Permissions.SpectrumView);
        HttpClient tuner = await desk.SignedInAsync(Permissions.SpectrumView, Permissions.SpectrumTune);
        Assert.Equal(HttpStatusCode.Forbidden, (await nobody.GetAsync("/api/spectrum")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await nobody.GetAsync("/api/spectrum/stream")).StatusCode);
        await ConnectedAsync(tuner);

        Assert.Equal(HttpStatusCode.Forbidden, (await Post(viewer, new SpectrumTuneRequest(520_000, 694_000))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Post(tuner, new SpectrumTuneRequest(694_000, 520_000))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Post(tuner, new SpectrumTuneRequest(100_000, 200_000))).StatusCode);   // below 240 MHz
        Assert.Equal(HttpStatusCode.Conflict, (await Post(tuner, new SpectrumTuneRequest(240_000, 900_000))).StatusCode);   // wider than 300 MHz

        HttpResponseMessage tuned = await Post(tuner, new SpectrumTuneRequest(520_000, 694_000));
        Assert.Equal(HttpStatusCode.OK, tuned.StatusCode);
        SpectrumRange range = (await tuned.JsonAsync<SpectrumStatus>()).Range!;
        Assert.Equal(520_000_000, range.StartHz);
        Assert.InRange(range.StopHz, 693_000_000, 695_000_000);
        Assert.Equal(range, (await ConnectedAsync(viewer)).Range);
    }

    [Fact]
    public async Task Mic_channels_are_kept_checked_and_streamed_to_everyone_watching()
    {
        HttpClient viewer = await desk.SignedInAsync(Permissions.SpectrumView);
        HttpClient tuner = await desk.SignedInAsync(Permissions.SpectrumView, Permissions.SpectrumTune);
        using var stream = new StreamReader(await viewer.GetStreamAsync("/api/spectrum/stream"));
        using var cts = new CancellationTokenSource(Patience);
        async Task<List<MicChannelView>> NextChannelsAsync()
        {
            while (true)
                if (await EventAsync(stream, cts.Token) is ("channels", var json))
                    return System.Text.Json.JsonSerializer.Deserialize<List<MicChannelView>>(json, System.Text.Json.JsonSerializerOptions.Web)!;
        }
        List<MicChannelView> before = await NextChannelsAsync();

        Assert.Equal(HttpStatusCode.Forbidden, (await Send(viewer, HttpMethod.Post, "/api/spectrum/channels", new MicChannelRequest("Lapel", 606_500))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(tuner, HttpMethod.Post, "/api/spectrum/channels", new MicChannelRequest(" ", 606_500))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(tuner, HttpMethod.Post, "/api/spectrum/channels", new MicChannelRequest("Lapel", 606))).StatusCode);

        await Send(tuner, HttpMethod.Post, "/api/spectrum/channels", new MicChannelRequest(" Pastor lapel ", 606_500));
        List<MicChannelView> added = await NextChannelsAsync();
        MicChannelView lapel = Assert.Single(added.Except(before));
        Assert.Equal(("Pastor lapel", 606_500L), (lapel.Name, lapel.FrequencyKHz));

        await Send(tuner, HttpMethod.Put, $"/api/spectrum/channels/{lapel.Id}", new MicChannelRequest("Pastor lapel", 607_125));
        Assert.Contains(await NextChannelsAsync(), c => c.Id == lapel.Id && c.FrequencyKHz == 607_125);

        await Send(tuner, HttpMethod.Delete, $"/api/spectrum/channels/{lapel.Id}", null);
        Assert.DoesNotContain(await NextChannelsAsync(), c => c.Id == lapel.Id);
    }

    /// <summary>The next event: its name ("message" for a sweep) and its data.</summary>
    static async Task<(string Name, string Data)> EventAsync(StreamReader stream, CancellationToken ct)
    {
        string name = "message", data = "";
        while (await stream.ReadLineAsync(ct) is { } line)
        {
            if (line.StartsWith("event: ", StringComparison.Ordinal)) name = line[7..];
            else if (line.StartsWith("data: ", StringComparison.Ordinal)) data = line[6..];
            else if (line.Length == 0 && data.Length > 0) return (name, data);
        }
        throw new EndOfStreamException();
    }

    static Task<HttpResponseMessage> Send(HttpClient client, HttpMethod method, string path, object? body)
    {
        var request = new HttpRequestMessage(method, path) { Content = body is null ? null : JsonContent.Create(body) };
        request.Headers.Add("Origin", DeskFactory.PublicUrl);
        return client.SendAsync(request);
    }

    static Task<HttpResponseMessage> Post(HttpClient client, object body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/spectrum/range") { Content = JsonContent.Create(body) };
        request.Headers.Add("Origin", DeskFactory.PublicUrl);
        return client.SendAsync(request);
    }
}

/// <summary>
/// The RF Explorer's bridge as a test sees it: answers "#\u0004C0" with the model and config lines, then sweeps every 50 ms (one
/// reading <see cref="Peak"/> at <see cref="PeakAt"/>, and CR LF among the readings), and takes a new range as the device does.
/// </summary>
public sealed class FakeRfExplorer : IDisposable
{
    public const int PeakAt = 40;
    public const byte Peak = 80;   // -40 dBm
    const int Points = 112;

    readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    readonly CancellationTokenSource _stop = new();
    long _startKHz = 657_667, _stepHz = 99_081;

    public FakeRfExplorer()
    {
        _listener.Start();
        _ = AcceptAsync();
    }

    public string Address => $"127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";

    async Task AcceptAsync()
    {
        try
        {
            while (true)
                _ = ServeAsync(await _listener.AcceptTcpClientAsync(_stop.Token));
        }
        catch (Exception e) when (e is OperationCanceledException or SocketException or ObjectDisposedException) { }
    }

    string Config() => $"#C2-F:{_startKHz:D7},{_stepHz:D7},0030,-120,{Points:D4},0,000,0240000,0960000,0300000,00110,0000,000\r\n";

    async Task ServeAsync(TcpClient client)
    {
        using var _ = client;
        var stream = client.GetStream();
        var write = new SemaphoreSlim(1, 1);
        async Task Send(byte[] bytes)
        {
            await write.WaitAsync(_stop.Token);
            try { await stream.WriteAsync(bytes, _stop.Token); } finally { write.Release(); }
        }
        Task? sweeping = null;
        byte[] buffer = new byte[256];
        string heard = "";
        try
        {
            int n;
            while ((n = await stream.ReadAsync(buffer, _stop.Token)) > 0)
            {
                heard += Encoding.Latin1.GetString(buffer, 0, n);
                if (heard.Contains("#\u0004C0"))
                {
                    heard = heard.Replace("#\u0004C0", "");
                    await Send(Encoding.Latin1.GetBytes("RF Explorer 01.34 27-Apr-22 01.04.06\r\n#C2-M:003,255,01.34\r\n" + Config()));
                    sweeping ??= SweepAsync(Send);
                }
                if (heard.IndexOf("C2-F:", StringComparison.Ordinal) is int at and >= 0 && heard.Length >= at + 30)
                {
                    string[] f = heard.Substring(at + 5, 25).Split(',');
                    long start = long.Parse(f[0]), stop = long.Parse(f[1]);
                    (_startKHz, _stepHz) = (start, (stop - start) * 1000 / (Points - 1));
                    heard = heard[(at + 30)..];
                    await Send(Encoding.Latin1.GetBytes(Config()));
                }
            }
        }
        catch (Exception e) when (e is OperationCanceledException or IOException or ObjectDisposedException) { }
    }

    async Task SweepAsync(Func<byte[], Task> send)
    {
        byte[] sweep = new byte[3 + Points + 2];
        (sweep[0], sweep[1], sweep[2]) = ((byte)'$', (byte)'S', Points);
        for (int i = 0; i < Points; i++)
            sweep[3 + i] = 210;   // -105 dBm
        (sweep[3 + PeakAt], sweep[3 + 10], sweep[3 + 11]) = (Peak, (byte)'\r', (byte)'\n');
        (sweep[^2], sweep[^1]) = ((byte)'\r', (byte)'\n');
        while (true)
        {
            await Task.Delay(50, _stop.Token);
            await send(sweep);
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Stop();
    }
}
