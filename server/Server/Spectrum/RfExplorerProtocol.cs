using System.Globalization;
using System.Text;
using GSBC.ElvantoDisplay.Contracts;

namespace GSBC.ElvantoDisplay.Server.Spectrum;

/// <summary>
/// What the RF Explorer says over its serial port, read from a stream of bytes as they come (RF Explorer's RS232 interface
/// spec). Text lines start with '#' and end "\r\n"; a sweep is "$S", a count byte and that many readings, then "\r\n". A
/// reading's bytes can themselves be '\r' or '\n', so sweeps are read by their count, never by line.
/// </summary>
public sealed class RfExplorerReader
{
    /// <summary>Longer than any line or sweep (a "$z" sweep holds at most 65535 readings).</summary>
    const int MaxPending = 70_000;

    byte[] _pending = new byte[4096];
    int _length;

    /// <summary>A config line: what it sweeps now.</summary>
    public event Action<SpectrumRange>? Config;

    /// <summary>The model line: the main model's name and the firmware version.</summary>
    public event Action<string, string>? Model;

    /// <summary>A sweep: each reading in half-dB below 0 dBm (a reading of 180 is -90 dBm), as the device sends them.</summary>
    public event Action<byte[]>? Sweep;

    /// <summary>Any other '#' line, without the '#' (the bridge's "BRIDGE:NODEVICE" among them).</summary>
    public event Action<string>? Line;

    public void Feed(ReadOnlySpan<byte> bytes)
    {
        if (_length + bytes.Length > _pending.Length)
            Array.Resize(ref _pending, Math.Max(_pending.Length * 2, _length + bytes.Length));
        bytes.CopyTo(_pending.AsSpan(_length));
        _length += bytes.Length;

        int at = 0;
        while (at < _length)
        {
            int used = Next(_pending.AsSpan(at, _length - at));
            if (used == 0) break;   // the rest hasn't all arrived yet
            at += used;
        }
        _pending.AsSpan(at, _length - at).CopyTo(_pending);
        _length -= at;
        if (_length > MaxPending)   // lost: start again from what comes next
            _length = 0;
    }

    /// <summary>Reads one line or sweep from the start of <paramref name="b"/>: the bytes it used, or 0 for "not all here yet".</summary>
    int Next(ReadOnlySpan<byte> b)
    {
        if (b[0] == '$')
        {
            if (b.Length < 3) return 0;
            (int count, int header) = b[1] switch
            {
                (byte)'S' => (b[2], 3),
                (byte)'s' => ((b[2] + 1) * 16, 3),
                (byte)'z' => b.Length < 4 ? (-1, 0) : (b[2] << 8 | b[3], 4),
                _ => (-2, 0),
            };
            if (count == -1) return 0;
            if (count >= 0)
            {
                if (b.Length < header + count + 2) return 0;
                if (b[header + count] == '\r' && b[header + count + 1] == '\n')
                {
                    Sweep?.Invoke(b.Slice(header, count).ToArray());
                    return header + count + 2;
                }
            }
            return 1;   // not a sweep after all (or one we don't read): look for the next thing from the byte after
        }

        int end = b.IndexOf("\r\n"u8);
        if (end < 0) return 0;
        if (b[0] == '#')
            Text(Encoding.Latin1.GetString(b[1..end]));
        return end + 2;   // anything else (the greeting line, noise) is skipped a line at a time
    }

    void Text(string line)
    {
        if (line.StartsWith("C2-F:", StringComparison.Ordinal) && ParseConfig(line[5..]) is { } range)
            Config?.Invoke(range);
        else if (line.StartsWith("C2-M:", StringComparison.Ordinal) && line[5..].Split(',') is [var main, _, var firmware, ..])
            Model?.Invoke(ModelName(main), firmware.Trim());
        else
            Line?.Invoke(line);
    }

    /// <summary>
    /// "Start_Freq (kHz), Freq_Step (Hz), Amp_Top, Amp_Bottom, Sweep_Steps, ExpModuleActive, CurrentMode, Min_Freq (kHz), Max_Freq (kHz),
    /// Max_Span (kHz), RBW (kHz), …": later firmware adds fields at the end, which are ignored.
    /// </summary>
    public static SpectrumRange? ParseConfig(string fields)
    {
        string[] f = fields.Split(',');
        if (f.Length < 11) return null;
        static bool Num(string s, out long v) => long.TryParse(s.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out v);
        if (!Num(f[0], out long startKHz) || !Num(f[1], out long stepHz) || !Num(f[2], out long top) || !Num(f[3], out long bottom)
            || !Num(f[4], out long points) || !Num(f[7], out long min) || !Num(f[8], out long max) || !Num(f[9], out long span) || !Num(f[10], out long rbw))
            return null;
        return new SpectrumRange(startKHz * 1000, stepHz, (int)points, min, max, span, (int)rbw, (int)top, (int)bottom);
    }

    /// <summary>The main model's code, by RF Explorer's own names.</summary>
    public static string ModelName(string code) => int.TryParse(code, CultureInfo.InvariantCulture, out int c) ? c switch
    {
        0 => "433M",
        1 => "868M",
        2 => "915M",
        3 => "WSUB1G",
        4 => "2.4G",
        5 => "WSUB3G",
        6 => "6G",
        10 => "WSUB1G+",
        _ => $"model {c}",
    } : code;
}

/// <summary>What the server sends the RF Explorer.</summary>
public static class RfExplorerCommands
{
    /// <summary>"Send me your config, then sweeps": the device answers with its model and config lines, then streams.</summary>
    public static readonly byte[] Start = Command("C0");

    /// <summary>
    /// Sweep from <paramref name="startKHz"/> to <paramref name="stopKHz"/>, keeping its own amplitude scale (only its screen uses it).
    /// The device answers with its new config line.
    /// </summary>
    public static byte[] Range(long startKHz, long stopKHz, int topDbm, int bottomDbm) =>
        Command(string.Create(CultureInfo.InvariantCulture, $"C2-F:{startKHz:D7},{stopKHz:D7},{Amp(topDbm)},{Amp(bottomDbm)}"));

    /// <summary>Four characters with the sign: "-120", "0010".</summary>
    static string Amp(int dbm) => dbm < 0 ? "-" + Math.Min(-dbm, 999).ToString("D3", CultureInfo.InvariantCulture) : Math.Min(dbm, 9999).ToString("D4", CultureInfo.InvariantCulture);

    /// <summary>'#', the whole command's length (these two bytes included), then the command.</summary>
    static byte[] Command(string body)
    {
        byte[] b = new byte[body.Length + 2];
        b[0] = (byte)'#';
        b[1] = (byte)b.Length;
        Encoding.ASCII.GetBytes(body, b.AsSpan(2));
        return b;
    }
}
