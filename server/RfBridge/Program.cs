// The RF Explorer's bridge (docs/spectrum.md). The server runs in Lima's VM on the Mac mini, which can't reach a USB port,
// so this runs on the Mac mini itself: it holds the RF Explorer's serial port (500000 baud) and passes its bytes, untouched,
// both ways to one TCP client, the server. It knows nothing of the protocol beyond finding the device, so it never needs
// changing when the server's handling of it does.
//
//   rfbridge [--listen 127.0.0.1:7352] [--port /dev/cu.usbserial-10]
//
// Listens on the Mac mini's loopback only: the VM reaches that as 192.168.5.2, and nothing on the LAN can. Without --port
// it tries each /dev/cu.usbserial-* and /dev/cu.SLAB_USBtoUART* and keeps the one that answers as an RF Explorer (opening a
// port resets an ESP32 board on it, so give --port if one shares the Mac mini). A new client replaces the one before (the
// server's pod restarting leaves no half-open connection holding it). With no RF Explorer plugged in, a client hears
// "#BRIDGE:NODEVICE" and is closed; unplugging one closes the client, and the bridge looks again every 3 s.

using System.Net;
using System.Net.Sockets;
using System.IO.Ports;
using System.Text;

const int Baud = 500_000;
string listen = Arg("--listen") ?? "127.0.0.1:7352";
string? only = Arg("--port");
if (!IPEndPoint.TryParse(listen, out IPEndPoint? endpoint))
{
    Console.Error.WriteLine($"--listen should be an address and port, such as 127.0.0.1:7352, not \"{listen}\"");
    return 2;
}

var gate = new Lock();
SerialPort? device = null;
TcpClient? client = null;

var listener = new TcpListener(endpoint);
listener.Start();
Log($"listening on {endpoint}");
_ = Task.Run(AcceptAsync);

byte[] buffer = new byte[8192];
while (true)
{
    SerialPort? port;
    lock (gate) port = device;
    if (port is null)
    {
        port = Find();
        if (port is null)
        {
            Thread.Sleep(3000);
            continue;
        }
        lock (gate) device = port;
        Log($"RF Explorer on {port.PortName}");
    }

    int n;
    try
    {
        n = port.Read(buffer, 0, buffer.Length);
    }
    catch (TimeoutException) { continue; }
    catch (Exception e) when (e is IOException or InvalidOperationException or UnauthorizedAccessException)
    {
        Log($"lost the RF Explorer: {e.Message}");
        lock (gate)
        {
            device = null;
            Drop();
        }
        try { port.Dispose(); } catch (IOException) { }
        continue;
    }

    TcpClient? to;
    lock (gate) to = client;
    if (to is null || n <= 0) continue;   // nobody listening: the device keeps sweeping, and its bytes are dropped
    try
    {
        to.GetStream().Write(buffer, 0, n);
    }
    catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException)
    {
        lock (gate)
            if (client == to) Drop();
    }
}

async Task AcceptAsync()
{
    while (true)
    {
        TcpClient c = await listener.AcceptTcpClientAsync();
        c.NoDelay = true;
        SerialPort? port;
        lock (gate)
        {
            port = device;
            if (port is not null)
            {
                Drop();
                client = c;
            }
        }
        if (port is null)
        {
            try { await c.GetStream().WriteAsync("#BRIDGE:NODEVICE\r\n"u8.ToArray()); } catch (IOException) { }
            c.Dispose();
            continue;
        }
        Log($"client {c.Client.RemoteEndPoint}");
        _ = Task.Run(() => ToDevice(c, port));
    }
}

// What the client sends goes to the device, until either goes.
void ToDevice(TcpClient c, SerialPort port)
{
    byte[] b = new byte[1024];
    try
    {
        var stream = c.GetStream();
        int n;
        while ((n = stream.Read(b, 0, b.Length)) > 0)
            port.Write(b, 0, n);
    }
    catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException or TimeoutException) { }
    lock (gate)
        if (client == c) Drop();
}

// Closes the client, if any. Called holding the gate.
void Drop()
{
    if (client is null) return;
    Log("client gone");
    client.Dispose();
    client = null;
}

// The serial port with an RF Explorer on it, open: one that answers "#C2-M:" (its model) to "send me your config".
SerialPort? Find()
{
    IEnumerable<string> candidates = only is not null ? [only]
        : Directory.GetFiles("/dev", "cu.usbserial*").Concat(Directory.GetFiles("/dev", "cu.SLAB_USBtoUART*")).Order();
    foreach (string path in candidates)
    {
        var port = new SerialPort(path, Baud) { ReadTimeout = 1000, WriteTimeout = 1000 };
        try
        {
            port.Open();
            port.DiscardInBuffer();
            port.Write([(byte)'#', 4, (byte)'C', (byte)'0'], 0, 4);
            var heard = new StringBuilder();
            byte[] b = new byte[4096];
            var until = DateTime.UtcNow.AddSeconds(2);
            while (DateTime.UtcNow < until && heard.Length < 64_000)
            {
                try { heard.Append(Encoding.Latin1.GetString(b, 0, port.Read(b, 0, b.Length))); } catch (TimeoutException) { }
                if (heard.ToString().Contains("#C2-M:", StringComparison.Ordinal))
                    return port;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            if (only is not null) Log($"{path}: {e.Message}");
        }
        port.Dispose();
    }
    return null;
}

string? Arg(string name) => Array.IndexOf(args, name) is int i and >= 0 && i + 1 < args.Length ? args[i + 1] : null;

static void Log(string message) => Console.WriteLine($"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}");
