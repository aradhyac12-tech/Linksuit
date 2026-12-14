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
import base64
import json
import socket
import ssl
import struct
import sys
import threading
import time
import uuid

HOST = "0.0.0.0"
PORT = 52122
DEVICE_ID = "mock-pc-ci"
AUTH_TOKEN = "mock-permanent-token"   # issued at pairing; never expires, like the real service
brightness_level = 60
volume_level = 40
volume_muted = False

# Reused as an opaque test payload for both the screenshot.result and the
# webcam binary-stream test frame -- a real 1x1 PNG; what matters for these
# tests is that the exact bytes round-trip, not that it's a "real" JPEG.
TINY_IMAGE_B64 = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII="

# Set by main() so handle() (and the webcam/mic stream spawner) can reuse
# the same cert for the binary stream servers -- StreamClient pins against
# the fingerprint captured from the *pairing* cert, so the stream server
# must present that same cert or the phone will refuse the connection.
CERTFILE = None
KEYFILE = None

STREAM_FRAME_WEBCAM_JPEG = 1
STREAM_FRAME_MIC_OPUS = 2
STREAM_FRAME_MIC_PCM = 3
STREAM_FRAME_SCREEN_JPEG = 4  # must match StreamServer.TypeScreenJpeg (PC) / StreamFrameType.SCREEN_JPEG (phone)


def spawn_stream_server(frame_type, payload):
    """Starts a one-shot binary stream server (docs/PROTOCOL.md's "binary
    stream channel", see StreamClient.kt): accepts one TLS connection,
    reads the "TOKEN:<token>\\n" line StreamClient sends, writes one
    length-prefixed frame ([len:4][type:1][payload]), then closes. Returns
    the ephemeral port it's listening on, so the caller can hand it to the
    phone in a webcam.stream.info / audio.mic.stream.info envelope.
    """
    ctx = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
    ctx.load_cert_chain(certfile=CERTFILE, keyfile=KEYFILE)
    raw = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
    raw.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
    raw.bind((HOST, 0))
    raw.listen(1)
    port = raw.getsockname()[1]

    def serve():
        try:
            client, _ = raw.accept()
            tls_conn = ctx.wrap_socket(client, server_side=True)
            sf = tls_conn.makefile("rwb")
            sf.readline()  # "TOKEN:<token>\n" -- a test double, not checked
            frame = struct.pack(">I", len(payload) + 1) + bytes([frame_type]) + payload
            sf.write(frame)
            sf.flush()
            time.sleep(1)  # give the client time to read before we close
        except Exception as e:
            print(f"MOCKPC stream server error: {e}", flush=True)
        finally:
            raw.close()

    threading.Thread(target=serve, daemon=True).start()
    return port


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
                "payload": {"deviceId": DEVICE_ID, "authToken": AUTH_TOKEN},
            }
            f.write((json.dumps(resp) + "\n").encode("utf-8"))
            f.flush()
            return  # pairing connection closes after this, same as PairingClient expects

        # Persistent channel: the first message must be auth.hello carrying the permanent token.
        if msg["type"] == "auth.hello":
            if msg.get("payload", {}).get("token") != AUTH_TOKEN:
                reject = {"type": "auth.reject", "id": str(uuid.uuid4()),
                          "ts": int(time.time() * 1000), "payload": {"reason": "unknown-device"}}
                f.write((json.dumps(reject) + "\n").encode("utf-8"))
                f.flush()
                print("MOCKPC SENT auth.reject", flush=True)
                return
            ok = {"type": "auth.ok", "id": str(uuid.uuid4()),
                  "ts": int(time.time() * 1000), "payload": {"deviceId": DEVICE_ID}}
            f.write((json.dumps(ok) + "\n").encode("utf-8"))
            f.flush()
            print("MOCKPC SENT auth.ok", flush=True)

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

        # Proactively offer a small file to the phone a few seconds in, to
        # exercise the PC -> phone inbound file transfer path too (the
        # phone -> PC outbound path is exercised separately via
        # LinkSuitePlugin.debugSendTestFile, since a scripted test can't
        # drive the Android file-picker UI).
        file_lock = threading.Lock()
        pending_file_ack = {"id": None}

        def offer_file_later():
            time.sleep(7)
            transfer_id = str(uuid.uuid4())
            content = b"hello-from-mock-pc-file"
            with file_lock:
                pending_file_ack["id"] = transfer_id
                pending_file_ack["content"] = content
            offer = {
                "type": "file.offer",
                "id": transfer_id,
                "ts": int(time.time() * 1000),
                "payload": {"name": "mockpc-test.txt", "size": len(content)},
            }
            try:
                f.write((json.dumps(offer) + "\n").encode("utf-8"))
                f.flush()
                print(f"MOCKPC SENT file.offer {transfer_id}", flush=True)
            except Exception as e:
                print(f"MOCKPC file offer failed: {e}", flush=True)

        threading.Thread(target=offer_file_later, daemon=True).start()

        received_chunks = {}

        # Dispatches one message on the persistent channel. Pulled out into
        # its own function so the connection's very first message (which the
        # code above already consumed from the socket just to check whether
        # it was "pair.request") still gets processed here too, instead of
        # being silently dropped -- a real bug this mock had until a CI run
        # exercised a request/response command (terminal.exec) as the first
        # thing sent right after connect(), with no clipboard/stats call
        # ahead of it to "absorb" the dropped message. Every earlier test
        # happened to send something else first, which is why this went
        # unnoticed.
        def dispatch(msg):
            if msg["type"] == "file.ack":
                with file_lock:
                    if msg.get("id") == pending_file_ack.get("id") and msg.get("payload", {}).get("accepted"):
                        content = pending_file_ack["content"]
                        chunk = {
                            "type": "file.chunk",
                            "id": str(uuid.uuid4()),
                            "ts": int(time.time() * 1000),
                            "payload": {
                                "transferId": pending_file_ack["id"],
                                "data": base64.b64encode(content).decode("ascii"),
                                "final": True,
                            },
                        }
                        f.write((json.dumps(chunk) + "\n").encode("utf-8"))
                        f.flush()
                        print("MOCKPC SENT file.chunk (final) for PC->phone test file", flush=True)

            elif msg["type"] == "file.offer":
                # Phone -> PC outbound test (via debugSendTestFile): accept
                # every offer and reassemble the chunks that follow.
                transfer_id = msg.get("id")
                received_chunks[transfer_id] = {"name": msg.get("payload", {}).get("name"), "data": b""}
                ack = {
                    "type": "file.ack",
                    "id": transfer_id,
                    "ts": int(time.time() * 1000),
                    "payload": {"accepted": True, "forSend": True},
                }
                f.write((json.dumps(ack) + "\n").encode("utf-8"))
                f.flush()
                print(f"MOCKPC SENT file.ack for inbound offer {transfer_id}", flush=True)

            elif msg["type"] == "file.chunk":
                payload = msg.get("payload", {})
                tid = payload.get("transferId")
                entry = received_chunks.get(tid)
                if entry is not None:
                    entry["data"] += base64.b64decode(payload.get("data", ""))
                    if payload.get("final"):
                        print(
                            f"MOCKPC FILE RECEIVED name={entry['name']} "
                            f"bytes={len(entry['data'])} content={entry['data']!r}",
                            flush=True,
                        )

            elif msg["type"] == "ping":
                f.write((json.dumps({"type": "pong", "id": str(uuid.uuid4()),
                                     "ts": int(time.time() * 1000), "payload": {}}) + "\n").encode("utf-8"))
                f.flush()

            elif msg["type"] == "lock.state.request":
                resp = {"type": "lock.state", "id": msg.get("id"),
                        "ts": int(time.time() * 1000), "payload": {"locked": False}}
                f.write((json.dumps(resp) + "\n").encode("utf-8"))
                f.flush()
                print("MOCKPC SENT lock.state (locked=false)", flush=True)

            elif msg["type"] == "media.nowplaying.request":
                resp = {"type": "media.nowplaying", "id": msg.get("id"),
                        "ts": int(time.time() * 1000),
                        "payload": {"available": True, "title": "Mock Track", "artist": "Mock Artist",
                                    "appName": "MockPlayer.exe", "playing": True}}
                f.write((json.dumps(resp) + "\n").encode("utf-8"))
                f.flush()
                print("MOCKPC SENT media.nowplaying", flush=True)

            elif msg["type"] == "power.action":
                action = msg.get("payload", {}).get("action")
                ok = action in ("lock", "sleep", "hibernate", "restart", "shutdown")
                resp = {"type": "power.result", "id": msg.get("id"),   # echo the request id
                        "ts": int(time.time() * 1000),
                        "payload": {"ok": ok, "action": action} if ok
                                   else {"ok": False, "action": action, "error": "Unknown power action"}}
                f.write((json.dumps(resp) + "\n").encode("utf-8"))
                f.flush()
                print(f"MOCKPC SENT power.result action={action} (not executed - test double)", flush=True)

            elif msg["type"] == "fs.list":
                path = msg.get("payload", {}).get("path", "")
                if path == "":
                    entries = [{"name": "C:\\", "isDir": True, "size": 0, "mtime": 0}]
                else:
                    entries = [
                        {"name": "Documents", "isDir": True, "size": 0, "mtime": 0},
                        {"name": "mock-report.docx", "isDir": False, "size": 2048, "mtime": 0},
                    ]
                resp = {"type": "fs.list.result", "id": msg.get("id"), "ts": int(time.time() * 1000),
                        "payload": {"ok": True, "path": path, "entries": entries}}
                f.write((json.dumps(resp) + "\n").encode("utf-8"))
                f.flush()
                print(f"MOCKPC SENT fs.list.result path={path!r} entries={len(entries)}", flush=True)

            elif msg["type"] == "fs.search":
                query = msg.get("payload", {}).get("query", "")
                matches = [{"path": "C:\\Documents\\" + query, "name": query, "isDir": False, "size": 1024}] if query else []
                resp = {"type": "fs.search.result", "id": msg.get("id"), "ts": int(time.time() * 1000),
                        "payload": {"ok": True, "query": query, "matches": matches, "truncated": False}}
                f.write((json.dumps(resp) + "\n").encode("utf-8"))
                f.flush()
                print(f"MOCKPC SENT fs.search.result query={query!r} matches={len(matches)}", flush=True)

            elif msg["type"] == "fs.open":
                resp = {"type": "fs.open.result", "id": msg.get("id"), "ts": int(time.time() * 1000),
                        "payload": {"ok": True}}
                f.write((json.dumps(resp) + "\n").encode("utf-8"))
                f.flush()
                print("MOCKPC SENT fs.open.result (not executed - test double)", flush=True)

            elif msg["type"] == "fs.delete":
                resp = {"type": "fs.delete.result", "id": msg.get("id"), "ts": int(time.time() * 1000),
                        "payload": {"ok": True}}
                f.write((json.dumps(resp) + "\n").encode("utf-8"))
                f.flush()
                print("MOCKPC SENT fs.delete.result (not executed - test double)", flush=True)

            elif msg["type"] == "fs.download":
                path = msg.get("payload", {}).get("path", "")
                name = path.split("\\")[-1].split("/")[-1] or "mock-download.txt"
                content = b"mock pc file browser download content"
                ok_resp = {"type": "fs.download.result", "id": msg.get("id"), "ts": int(time.time() * 1000),
                           "payload": {"ok": True, "name": name, "size": len(content)}}
                f.write((json.dumps(ok_resp) + "\n").encode("utf-8"))
                offer = {"type": "file.offer", "id": msg.get("id"), "ts": int(time.time() * 1000),
                         "payload": {"name": name, "size": len(content)}}
                f.write((json.dumps(offer) + "\n").encode("utf-8"))
                chunk = {"type": "file.chunk", "id": str(uuid.uuid4()), "ts": int(time.time() * 1000),
                         "payload": {"transferId": msg.get("id"), "data": base64.b64encode(content).decode("ascii"), "final": True}}
                f.write((json.dumps(chunk) + "\n").encode("utf-8"))
                f.flush()
                print(f"MOCKPC SENT fs.download.result + file.offer/chunk for {path!r}", flush=True)

            elif msg["type"] in ("screenshare.start", "screenshare.frame", "screenshare.stop"):
                # Fire-and-forget from the phone's point of view (no ack expected) - the real PC
                # just shows/hides a viewer window. Logged here so CI output shows it arrived.
                extra = f" ({len(msg.get('payload', {}).get('data', ''))} b64 chars)" if msg["type"] == "screenshare.frame" else ""
                print(f"MOCKPC RECEIVED {msg['type']}{extra}", flush=True)

            elif msg["type"] == "apps.list":
                apps = [{"pid": 4242, "name": "mock-pc", "title": "Mock PC Window"}]
                resp = {"type": "apps.list.result", "id": msg.get("id"), "ts": int(time.time() * 1000),
                        "payload": {"ok": True, "apps": apps}}
                f.write((json.dumps(resp) + "\n").encode("utf-8"))
                f.flush()
                print(f"MOCKPC SENT apps.list.result apps={len(apps)}", flush=True)

            elif msg["type"] == "apps.installed":
                apps = [{"name": "Mock Notepad", "path": "C:\\mock-notepad.lnk"}]
                resp = {"type": "apps.installed.result", "id": msg.get("id"), "ts": int(time.time() * 1000),
                        "payload": {"ok": True, "apps": apps}}
                f.write((json.dumps(resp) + "\n").encode("utf-8"))
                f.flush()
                print(f"MOCKPC SENT apps.installed.result apps={len(apps)}", flush=True)

            elif msg["type"] == "apps.open":
                resp = {"type": "apps.open.result", "id": msg.get("id"), "ts": int(time.time() * 1000),
                        "payload": {"ok": True}}
                f.write((json.dumps(resp) + "\n").encode("utf-8"))
                f.flush()
                print("MOCKPC SENT apps.open.result (not executed - test double)", flush=True)

            elif msg["type"] == "apps.endTask":
                resp = {"type": "apps.endTask.result", "id": msg.get("id"), "ts": int(time.time() * 1000),
                        "payload": {"ok": True}}
                f.write((json.dumps(resp) + "\n").encode("utf-8"))
                f.flush()
                print("MOCKPC SENT apps.endTask.result (not executed - test double)", flush=True)

            elif msg["type"] == "apps.restart":
                resp = {"type": "apps.restart.result", "id": msg.get("id"), "ts": int(time.time() * 1000),
                        "payload": {"ok": True}}
                f.write((json.dumps(resp) + "\n").encode("utf-8"))
                f.flush()
                print("MOCKPC SENT apps.restart.result (not executed - test double)", flush=True)

            elif msg["type"] == "services.list":
                services = [{"name": "MockSvc", "displayName": "Mock Service", "status": "Running"}]
                resp = {"type": "services.list.result", "id": msg.get("id"), "ts": int(time.time() * 1000),
                        "payload": {"ok": True, "services": services}}
                f.write((json.dumps(resp) + "\n").encode("utf-8"))
                f.flush()
                print(f"MOCKPC SENT services.list.result services={len(services)}", flush=True)

            elif msg["type"] == "services.end":
                resp = {"type": "services.end.result", "id": msg.get("id"), "ts": int(time.time() * 1000),
                        "payload": {"ok": True}}
                f.write((json.dumps(resp) + "\n").encode("utf-8"))
                f.flush()
                print("MOCKPC SENT services.end.result (not executed - test double)", flush=True)

            elif msg["type"] == "services.restart":
                resp = {"type": "services.restart.result", "id": msg.get("id"), "ts": int(time.time() * 1000),
                        "payload": {"ok": True}}
                f.write((json.dumps(resp) + "\n").encode("utf-8"))
                f.flush()
                print("MOCKPC SENT services.restart.result (not executed - test double)", flush=True)

            elif msg["type"] == "media.control":
                action = msg.get("payload", {}).get("action")
                ok = action in ("volumeUp", "volumeDown", "mute", "playPause", "next", "previous")
                resp = {"type": "media.result", "id": msg.get("id"),
                        "ts": int(time.time() * 1000),
                        "payload": {"ok": ok, "action": action} if ok
                                   else {"ok": False, "action": action, "error": "Unknown media action"}}
                f.write((json.dumps(resp) + "\n").encode("utf-8"))
                f.flush()
                print(f"MOCKPC SENT media.result action={action} (not executed - test double)", flush=True)

            elif msg["type"] in ("media.volume.get", "media.volume.set"):
                global volume_level, volume_muted
                if msg["type"] == "media.volume.set":
                    volume_level = max(0, min(100, int(msg.get("payload", {}).get("level", volume_level))))
                    if volume_level > 0:
                        volume_muted = False
                resp = {"type": "media.volume", "id": msg.get("id"),
                        "ts": int(time.time() * 1000),
                        "payload": {"level": volume_level, "muted": volume_muted}}
                f.write((json.dumps(resp) + "\n").encode("utf-8"))
                f.flush()
                print(f"MOCKPC SENT media.volume level={volume_level}", flush=True)

            elif msg["type"] in ("display.brightness.get", "display.brightness.set"):
                global brightness_level
                if msg["type"] == "display.brightness.set":
                    brightness_level = max(0, min(100, int(msg.get("payload", {}).get("level", brightness_level))))
                resp = {"type": "display.brightness.state", "id": msg.get("id"),
                        "ts": int(time.time() * 1000),
                        "payload": {"ok": True, "level": brightness_level}}
                f.write((json.dumps(resp) + "\n").encode("utf-8"))
                f.flush()
                print(f"MOCKPC SENT display.brightness.state level={brightness_level}", flush=True)

            elif msg["type"] == "meeting.open":
                url = msg.get("payload", {}).get("url", "")
                resp = {
                    "type": "meeting.open.result",
                    "id": str(uuid.uuid4()),
                    "ts": int(time.time() * 1000),
                    "payload": {"ok": True, "url": url},
                }
                f.write((json.dumps(resp) + "\n").encode("utf-8"))
                f.flush()
                print(f"MOCKPC SENT meeting.open.result for {url}", flush=True)

            elif msg["type"] == "stats.request":
                resp = {
                    "type": "stats.snapshot",
                    "id": str(uuid.uuid4()),
                    "ts": int(time.time() * 1000),
                    "payload": {
                        "cpuPercent": 12.5,
                        "totalRamMb": 16384,
                        "topProcesses": [
                            {"name": "mock-pc.exe", "pid": 4242, "memMb": 256},
                            {"name": "linksuite-service.exe", "pid": 9000, "memMb": 64},
                        ],
                        "cpu": {"name": "Mock CPU X9", "cores": 8, "threads": 8, "mhz": 3600, "percent": 12.5},
                        "gpu": {"available": True, "name": "Mock GPU RTX", "percent": 34.0, "vramTotalMb": 8192},
                        "disk": {
                            "available": True,
                            "percent": 7.0,
                            "readBytesPerSec": 1048576,
                            "writeBytesPerSec": 262144,
                            "drives": [{"name": "C:", "totalGb": 512.0, "freeGb": 200.0}],
                        },
                    },
                }
                f.write((json.dumps(resp) + "\n").encode("utf-8"))
                f.flush()
                print("MOCKPC SENT stats.snapshot", flush=True)

            elif msg["type"] == "terminal.exec":
                command = msg.get("payload", {}).get("command", "")
                resp = {
                    "type": "terminal.result",
                    "id": str(uuid.uuid4()),
                    "ts": int(time.time() * 1000),
                    # Echo the command back rather than actually running anything --
                    # this is a protocol-compatible mock, not a real shell. What's
                    # being verified is that the phone's command reaches the PC
                    # side and the PC's reply reaches back to the right pending
                    # call, not that cmd.exe itself works (that's TerminalPlugin.cs,
                    # real Windows code, untestable here).
                    "payload": {"output": f"mock-ran: {command}", "exitCode": 0},
                }
                f.write((json.dumps(resp) + "\n").encode("utf-8"))
                f.flush()
                print(f"MOCKPC SENT terminal.result for command={command!r}", flush=True)

            elif msg["type"] == "screenshot.request":
                resp = {
                    "type": "screenshot.result",
                    "id": str(uuid.uuid4()),
                    "ts": int(time.time() * 1000),
                    "payload": {"ok": True, "data": TINY_IMAGE_B64, "width": 1, "height": 1},
                }
                f.write((json.dumps(resp) + "\n").encode("utf-8"))
                f.flush()
                print("MOCKPC SENT screenshot.result", flush=True)

            elif msg["type"] == "webcam.start":
                # Real binary-stream round trip, not just the control-channel
                # envelope: spawns an actual one-shot TLS stream server (same
                # cert as the pairing/control connection, so StreamClient's
                # certificate pinning accepts it) and sends one WEBCAM_JPEG
                # frame carrying the same known test image bytes used for
                # the screenshot test, so the CDP driver can assert the
                # exact bytes arrived.
                token = str(uuid.uuid4())
                port = spawn_stream_server(STREAM_FRAME_WEBCAM_JPEG, base64.b64decode(TINY_IMAGE_B64))
                resp = {
                    "type": "webcam.stream.info",
                    "id": str(uuid.uuid4()),
                    "ts": int(time.time() * 1000),
                    "payload": {"port": port, "token": token},
                }
                f.write((json.dumps(resp) + "\n").encode("utf-8"))
                f.flush()
                print(f"MOCKPC SENT webcam.stream.info port={port}", flush=True)

            elif msg["type"] == "webcam.stop":
                pass  # nothing to clean up server-side in this test double

            elif msg["type"] == "audio.mic.start":
                # Same real binary-stream round trip as webcam, but a PCM
                # audio frame: enough to prove LinkSuitePlugin's real
                # StreamClient + PcmAudioPlayer path actually receives and
                # feeds a frame, not just that the control envelope parses.
                token = str(uuid.uuid4())
                fake_pcm = bytes([0, 1] * 200)  # 400 bytes of fake 16-bit PCM
                port = spawn_stream_server(STREAM_FRAME_MIC_PCM, fake_pcm)
                resp = {
                    "type": "audio.mic.stream.info",
                    "id": str(uuid.uuid4()),
                    "ts": int(time.time() * 1000),
                    "payload": {"port": port, "token": token, "sampleRate": 16000, "channels": 1, "codec": "pcm16"},
                }
                f.write((json.dumps(resp) + "\n").encode("utf-8"))
                f.flush()
                print(f"MOCKPC SENT audio.mic.stream.info port={port}", flush=True)

            elif msg["type"] == "audio.mic.stop":
                pass  # nothing to clean up server-side in this test double

            elif msg["type"] == "pcscreen.start":
                # Same real binary-stream round trip as webcam, proving LinkSuitePlugin's StreamClient
                # correctly tells SCREEN_JPEG (4) apart from WEBCAM_JPEG (1) - they share the same
                # wire format, so a frame-type mixup would silently show the wrong image.
                token = str(uuid.uuid4())
                port = spawn_stream_server(STREAM_FRAME_SCREEN_JPEG, base64.b64decode(TINY_IMAGE_B64))
                resp = {
                    "type": "pcscreen.stream.info",
                    "id": str(uuid.uuid4()),
                    "ts": int(time.time() * 1000),
                    "payload": {"port": port, "token": token},
                }
                f.write((json.dumps(resp) + "\n").encode("utf-8"))
                size_resp = {
                    "type": "pcscreen.size",
                    "id": str(uuid.uuid4()),
                    "ts": int(time.time() * 1000),
                    "payload": {"width": 1920, "height": 1080},
                }
                f.write((json.dumps(size_resp) + "\n").encode("utf-8"))
                f.flush()
                print(f"MOCKPC SENT pcscreen.stream.info port={port}", flush=True)

            elif msg["type"] == "pcscreen.stop":
                pass  # nothing to clean up server-side in this test double

        # Process the message already read above (before we knew it wasn't
        # pair.request), then keep dispatching every subsequent line.
        print(f"MOCKPC RECEIVED {msg['type']} payload={msg.get('payload')}", flush=True)
        dispatch(msg)

        while True:
            line = f.readline()
            if not line:
                break
            msg = json.loads(line.decode("utf-8"))
            print(f"MOCKPC RECEIVED {msg['type']} payload={msg.get('payload')}", flush=True)
            dispatch(msg)
    except Exception as e:
        print(f"MOCKPC connection error: {e}", flush=True)
    finally:
        conn.close()


def main():
    global CERTFILE, KEYFILE
    certfile = sys.argv[1]
    keyfile = sys.argv[2]
    CERTFILE = certfile
    KEYFILE = keyfile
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
