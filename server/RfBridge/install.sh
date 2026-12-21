#!/bin/sh
# Installs the RF Explorer's bridge (Program.cs, docs/spectrum.md) on the Mac mini, as a LaunchAgent in the same login as
# Lima's VM (au.adp.lima-k3s in gsbc.argo): it starts at login (the Mac mini logs in by itself after a reboot, which the VM
# needs too) and launchd starts it again if it ever stops.
#
#   ./install.sh               build it and install it for this user
#   ./install.sh --uninstall   stop it and remove it
#
# Runs on Homebrew's .NET 10 (brew install dotnet@10, keg-only at /opt/homebrew/opt/dotnet@10), framework-dependent: a
# self-contained or AOT build from Homebrew's SDK links Homebrew's OpenSSL and brotli, so it only runs where those are anyway.
#
# It listens on 127.0.0.1:7352 only: the server's pod reaches that as 192.168.5.2:7352 (RF_EXPLORER), through Lima's user network.
# Its log is ~/Library/Logs/rfbridge.log.
set -e
cd "$(dirname "$0")"
LABEL=au.adp.rfbridge
DEST="$HOME/Library/Application Support/rfbridge"
DOTNET=/opt/homebrew/opt/dotnet@10/bin/dotnet
[ -x "$DOTNET" ] || { echo "Needs .NET 10: brew install dotnet@10" >&2; exit 1; }
PLIST="$HOME/Library/LaunchAgents/$LABEL.plist"

launchctl bootout "gui/$(id -u)/$LABEL" 2>/dev/null || true
if [ "$1" = "--uninstall" ]; then
  rm -f "$PLIST"
  rm -rf "$DEST"
  echo "Removed the RF Explorer bridge."
  exit 0
fi

rm -rf "$DEST"
"$DOTNET" publish -c Release -p:DebugType=none -o "$DEST"

mkdir -p "$HOME/Library/LaunchAgents" "$HOME/Library/Logs"
cat > "$PLIST" <<EOF
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
    <key>Label</key>
    <string>$LABEL</string>
    <key>ProgramArguments</key>
    <array>
        <string>$DOTNET</string>
        <string>$DEST/rfbridge.dll</string>
        <string>--listen</string>
        <string>127.0.0.1:7352</string>
    </array>
    <key>RunAtLoad</key>
    <true/>
    <key>KeepAlive</key>
    <true/>
    <key>StandardOutPath</key>
    <string>$HOME/Library/Logs/rfbridge.log</string>
    <key>StandardErrorPath</key>
    <string>$HOME/Library/Logs/rfbridge.log</string>
</dict>
</plist>
EOF
launchctl bootstrap "gui/$(id -u)" "$PLIST"
echo "Installed. Its log: tail -f ~/Library/Logs/rfbridge.log"
