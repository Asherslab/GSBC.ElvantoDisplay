# RF spectrum

The web UI's **Spectrum** page shows the RF Explorer's live spectrum. It's for checking that the wireless mics' channels are
clear before a service, and for watching them during one, at the desk or on a phone. It has the live trace, a peak hold,
a waterfall, and each mic's channel marked with its name and its live level.

## How it's wired

```
RF Explorer ──USB──▶ Mac mini: rfbridge (LaunchAgent, 127.0.0.1:7352)
                         ▲
                         │ TCP, the device's own bytes both ways
                         │
              Lima VM (k3s) ─ server pod: RF_EXPLORER=192.168.5.2:7352
                         │
                         ▼ server-sent events (GET /api/spectrum/stream)
              browsers: /spectrum
```

- **The server can't reach the USB port.** It runs in Lima's QEMU VM on the Mac mini. So **`rfbridge`**
  (`server/RfBridge`) runs on the Mac mini itself. It holds the serial port at 500000 baud and passes the bytes,
  untouched, to one TCP client. It knows nothing of the protocol beyond finding the device (the port that answers
  `#C2-M:`), so it never needs changing when the server's handling changes.
- **It listens on the Mac mini's loopback only.** Inside the VM, Lima's user network reaches the host's loopback as
  `192.168.5.2` (`host.lima.internal`, which the pod's DNS doesn't know, hence the address). Nothing on the LAN can
  reach it.
- **The server** (`Server/Spectrum/`) connects to the bridge, sends "send me your config" (`#\x04C0`), and reads the
  model line, the config lines (`#C2-F:`) and the sweeps (`$S`, a count, then that many readings, each in half-dB below
  0 dBm). It stays connected for as long as it runs. A connection that goes 10 s without a sweep is asked again, then
  dropped. A lost one is retried every 5 s, backing off to 30 s.
- **The browser** gets one event stream: the status (JSON), the mics' channels (JSON), and each sweep as base64, at
  most 10 a second (the device makes about 8). `js/spectrum.js` draws them on a canvas without going through Blazor.

A new client replaces the bridge's previous one, so a restarted pod never finds the port held by its old connection.
With no RF Explorer plugged in, a client hears `#BRIDGE:NODEVICE`, which the page shows as "No RF Explorer is plugged
into the Mac mini".

## Permissions

- **`spectrum.view`** ("Watch the RF Explorer's live spectrum"): the page, the stream, the status and the channels.
- **`spectrum.tune`** ("Change the frequency range the RF Explorer sweeps"): the range, and adding, changing and
  removing mics' channels. Both are shared: everyone watching sees a new range or channel at once.

The built-in Admin role holds both. Give them to other roles on the People page.

## The range

The RF Explorer (a WSUB1G here: 240 to 960 MHz, at most 300 MHz at once) sweeps 112 readings across whatever range it's
given. The narrower the range, the finer the resolution: 520 to 694 MHz gives a reading every 1.6 MHz (578 kHz RBW);
10 MHz gives one every 90 kHz. The page's preset is the Australian wireless mic band, **520 to 694 MHz**. Type a narrower
range to look closely at one channel.

The device rounds a range to what it can do and answers with its new config, which the page then shows. The range is
the device's own: it stays after the server or bridge restarts, but its own menu can change it too.

## Mic channels

Each channel is a name and a frequency, kept in the database (`MicChannels`). The page marks each one on the plot and
lists it with its live level: the strongest reading within 100 kHz of its frequency (a mic's carrier is about 200 kHz
wide), or the nearest reading on a wide sweep. Before a service, with the mics off, a channel should read near the noise
floor (about −100 dBm). With a mic on, it stands well above it.

## Setting it up on the Mac mini

Done on gsbc-mac-mini-server-01 (192.168.3.149) on 2026-12-21. To do it again:

1. Plug the RF Explorer into the Mac mini.
2. Install .NET 10: `brew install dotnet@10` (keg-only, at `/opt/homebrew/opt/dotnet@10`). The bridge runs on it,
   framework-dependent. A self-contained or AOT build from Homebrew's .NET SDK links Homebrew's OpenSSL and brotli, so
   it won't run on a Mac without them.
3. In the same login as Lima's VM (`admin`), from a copy of `server/RfBridge`: `./install.sh`. It builds the bridge into
   `~/Library/Application Support/rfbridge` and installs a LaunchAgent, `au.adp.rfbridge` (like `au.adp.lima-k3s`), with
   RunAtLoad and KeepAlive. `--uninstall` removes it.
4. Check the bridge: `tail ~/Library/Logs/rfbridge.log` should say "RF Explorer on /dev/cu.usbserial-…".
5. gsbc.argo gives the elvanto-display deployment `RF_EXPLORER=192.168.5.2:7352`.

It comes back by itself after a reboot or power cut. The Mac mini restarts after a power failure (`pmset autorestart`),
logs `admin` in automatically (FileVault is off, which auto-login needs), and then launchd starts both Lima's VM and the
bridge. Without that login neither runs: the bridge is a LaunchAgent because the VM it serves is one.

To check the path from inside the cluster, connect from the server's pod. It should print a few thousand bytes:

```sh
limactl shell k3s sudo k3s kubectl -n elvanto-display exec deploy/elvanto-display -- \
  bash -c 'exec 3<>/dev/tcp/192.168.5.2/7352 && printf "#\x04C0" >&3 && timeout 2 cat <&3 | wc -c'
```

That connection briefly replaces the server's own, which reconnects within seconds.

If another USB serial device shares the Mac mini (an ESP32 screen being flashed, say), give the bridge `--port` in the
LaunchAgent: probing a port opens it, and opening an ESP32's port resets the board.

## Development

Run the bridge on the computer the RF Explorer is plugged into, then point the dev server at it:

```sh
cd server
dotnet run --project RfBridge            # finds the RF Explorer, listens on 127.0.0.1:7352
RF_EXPLORER=127.0.0.1:7352 ./dev.sh
```

The tests (`Tests/SpectrumTests.cs`) read bytes a real RF Explorer sent (`Tests/Fixtures/rfe-capture.bin`), and drive the
server through a fake bridge that answers as the device does.

## Caching

The stream and the API are `no-store`, like every API response. `js/spectrum.js` and `css/desk.css` aren't fingerprinted
and are served `no-store` too (Cloudflare: `BYPASS`), so a browser never holds a stale copy.
