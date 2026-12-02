#!/usr/bin/env bash
# Install a socket-activated native messaging relay without Flatpak overrides.
set -euo pipefail
umask 077
here=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)
helper=$(realpath -- "${1:-$HOME/.local/share/vesper-app/vesper-host}")
[[ -x "$helper" ]] || { echo "VESPER native host not found: $helper" >&2; exit 1; }
flatpak info com.google.Chrome >/dev/null
app="$HOME/.var/app/com.google.Chrome"
[[ -d "$app/config" ]] || { echo "Launch Flatpak Chrome once first." >&2; exit 1; }
# The Chrome runtime supplies Python; fail before writing if it does not.
flatpak run --command=sh com.google.Chrome -c 'test -x /usr/bin/python3'
units="${XDG_CONFIG_HOME:-$HOME/.config}/systemd/user"
registration="$app/config/google-chrome/NativeMessagingHosts"
mkdir -p "$units" "$registration"
install -m 700 "$here/vesper-flatpak-relay.py" "$app/vesper-native-relay"
python3 - "$helper" "$units" "$app" <<'PY'
import json, pathlib, sys
helper, units, app = sys.argv[1:]
units = pathlib.Path(units)
app = pathlib.Path(app)
# systemd expands percent specifiers and dollar variables even inside quotes.
# Reject unusual paths rather than interpolate unsafe unit syntax.
if any(c in helper for c in '\n\r\x00%"$\\'):
    raise SystemExit("Unsupported helper path")
(units / "vesper-flatpak-native.socket").write_text(
    "[Unit]\nDescription=VESPER Flatpak Chrome native messaging socket\n\n"
    "[Socket]\nListenStream=%h/.var/app/com.google.Chrome/vesper-native.sock\n"
    "SocketMode=0600\nAccept=yes\nRemoveOnStop=yes\nMaxConnections=32\n\n"
    "[Install]\nWantedBy=sockets.target\n")
(units / "vesper-flatpak-native@.service").write_text(
    "[Unit]\nDescription=VESPER native messaging connection\n\n"
    f'[Service]\nExecStart="{helper}"\n'
    "StandardInput=socket\nStandardOutput=socket\nStandardError=journal\n")
manifest = {
    "name": "com.vesper.downloader",
    "description": "VESPER download manager (Flatpak relay)",
    "path": str(app / "vesper-native-relay"),
    "type": "stdio",
    "allowed_origins": ["chrome-extension://aidnpdcnkhgojimnkcgieebdjdicfemi/"],
}
# Use the literal HOME path seen from Flatpak (do not resolve /home to /var/home).
path = app / "config/google-chrome/NativeMessagingHosts/com.vesper.downloader.json"
tmp = path.with_suffix(".tmp")
tmp.write_text(json.dumps(manifest, indent=2) + "\n")
tmp.replace(path)
PY
systemctl --user daemon-reload
systemctl --user enable --now vesper-flatpak-native.socket
systemctl --user is-active vesper-flatpak-native.socket
