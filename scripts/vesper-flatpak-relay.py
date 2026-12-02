#!/usr/bin/python3 -I
"""Relay Chrome native messaging bytes through a user-owned Unix socket."""
import os
import socket
import sys
import threading

address = os.path.join(os.path.expanduser("~"), ".var", "app",
                       "com.google.Chrome", "vesper-native.sock")

def write_all(fd, data):
    view = memoryview(data)
    while view:
        view = view[os.write(fd, view):]

def forward_input(peer):
    try:
        while True:
            data = os.read(0, 65536)
            if not data:
                break
            peer.sendall(data)
    except OSError:
        pass
    finally:
        try:
            peer.shutdown(socket.SHUT_WR)
        except OSError:
            pass

def main():
    try:
        with socket.socket(socket.AF_UNIX, socket.SOCK_STREAM) as peer:
            peer.connect(address)
            threading.Thread(target=forward_input, args=(peer,), daemon=True).start()
            while True:
                data = peer.recv(65536)
                if not data:
                    return 0
                write_all(1, data)
    except OSError as error:
        print(f"VESPER Flatpak relay: {error}", file=sys.stderr)
        return 1

if __name__ == "__main__":
    sys.exit(main())
