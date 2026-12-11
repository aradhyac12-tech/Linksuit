#!/usr/bin/env python3
"""
Minimal stand-in for the LinkSuite Windows service's pairing + clipboard
protocol (see windows-service/LinkSuite.Service), used only to prove the
Android app's new LinkSuitePlugin actually performs a real TLS pairing
handshake and real clipboard envelope exchange end-to-end in CI -- not to
replace the real Windows service.

Protocol (newline-delimited JSON), matching Core/Envelope.cs:
  {"type": "...", "id": "...", "ts": ..., "payload": {...}}

Accepts ANY code (this is a test double) and always accepts pairing,
responding with pair.accept. After pairing, any subsequent connection is
treated as the persistent peer channel: clipboard.push lines received are
logged to stdout (so the test harness can grep for them), and a
clipboard.push is sent back once per connection so the round trip can be
verified from the Android side too.
"""
import json
import socket
import ssl
import sys
import threading
import time
import uuid

HOST = "0.0.0.0"
PORT = 52122
DEVICE_ID = "mock-pc-ci"


def handle(conn):
    f = conn.makefile("rwb")
    try:
        line = f.readline()
        if not line:
            return
        msg = json.loads(line.decode("utf-8"))
        print(f"MOCKPC RECEIVED {msg['type']}", flush=True)
        if msg["type"] == "pair.request":
            resp = {
                "type": "pair.accept",
                "id": str(uuid.uuid4()),
                "ts": int(time.time() * 1000),
                "payload": {"deviceId": DEVICE_ID},
            }
            f.write((json.dumps(resp) + "\n").encode("utf-8"))
            f.flush()
            return  # pairing connection closes after this, same as PairingClient expects

        # Otherwise: this is the persistent peer channel.
        # Send a clipboard.push to the phone shortly after connecting, to prove
        # PC -> phone delivery too.
        def push_later():
            time.sleep(2)
            push = {
                "type": "clipboard.push",
                "id": str(uuid.uuid4()),
                "ts": int(time.time() * 1000),
                "payload": {"text": "hello-from-mock-pc"},
            }
            try:
                f.write((json.dumps(push) + "\n").encode("utf-8"))
                f.flush()
                print("MOCKPC SENT clipboard.push hello-from-mock-pc", flush=True)
            except Exception as e:
                print(f"MOCKPC push failed: {e}", flush=True)

        threading.Thread(target=push_later, daemon=True).start()

        while True:
            line = f.readline()
            if not line:
                break
            msg = json.loads(line.decode("utf-8"))
            print(f"MOCKPC RECEIVED {msg['type']} payload={msg.get('payload')}", flush=True)
            if msg["type"] == "screenshot.request":
                # 1x1 red PNG, base64-encoded -- enough to prove the round trip end to end.
                tiny_png = (
                    "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII="
                )
                resp = {
                    "type": "screenshot.result",
                    "id": str(uuid.uuid4()),
                    "ts": int(time.time() * 1000),
                    "payload": {"ok": True, "data": tiny_png, "width": 1, "height": 1},
                }
                f.write((json.dumps(resp) + "\n").encode("utf-8"))
                f.flush()
                print("MOCKPC SENT screenshot.result", flush=True)
    except Exception as e:
        print(f"MOCKPC connection error: {e}", flush=True)
    finally:
        conn.close()


def main():
    certfile = sys.argv[1]
    keyfile = sys.argv[2]
    ctx = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
    ctx.load_cert_chain(certfile=certfile, keyfile=keyfile)

    raw = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
    raw.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
    raw.bind((HOST, PORT))
    raw.listen(5)
    print(f"MOCKPC listening on {HOST}:{PORT}", flush=True)

    while True:
        client, addr = raw.accept()
        try:
            tls_conn = ctx.wrap_socket(client, server_side=True)
        except Exception as e:
            print(f"MOCKPC TLS handshake failed: {e}", flush=True)
            continue
        threading.Thread(target=handle, args=(tls_conn,), daemon=True).start()


if __name__ == "__main__":
    main()
