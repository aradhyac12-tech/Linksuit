#!/usr/bin/env python3
"""
Talks to a LinkSuite PC service (the real LinkSuite.Service.exe or ci/mock_pc_service.py) the same
way the Android app does, to check pairing, permanent token auth, ping, brightness and power replies
without a phone.

  # 1) pair (open "Pair new device" in the tray first, approve the dialog on the PC):
  python protocol_smoke_test.py pair --host 192.168.1.20 --code 123456
      -> prints the permanent token and the certificate fingerprint

  # 2) as many times as you like, any time later - the token never expires:
  python protocol_smoke_test.py session --host 192.168.1.20 --token <token> --fingerprint <FP> [--set-brightness 40]
"""
import argparse, hashlib, json, socket, ssl, sys, time, uuid


def connect(host, port, fingerprint=None):
    ctx = ssl.SSLContext(ssl.PROTOCOL_TLS_CLIENT)
    ctx.check_hostname = False
    ctx.verify_mode = ssl.CERT_NONE           # we pin the fingerprint ourselves, like the app
    raw = socket.create_connection((host, port), timeout=10)
    tls = ctx.wrap_socket(raw, server_hostname=host)
    fp = hashlib.sha256(tls.getpeercert(binary_form=True)).hexdigest().upper()
    if fingerprint and fp != fingerprint.upper():
        raise SystemExit(f"FAIL: certificate fingerprint changed ({fp} != {fingerprint})")
    return tls, tls.makefile("rwb"), fp


def send(f, type_, payload=None, id_=None):
    msg = {"type": type_, "id": id_ or str(uuid.uuid4()), "ts": int(time.time() * 1000), "payload": payload or {}}
    f.write((json.dumps(msg) + "\n").encode()); f.flush()
    return msg["id"]


def read(f):
    line = f.readline()
    if not line:
        raise SystemExit("FAIL: connection closed")
    return json.loads(line)


def expect(cond, label):
    print(("PASS  " if cond else "FAIL  ") + label)
    if not cond:
        sys.exit(1)


def cmd_pair(a):
    tls, f, fp = connect(a.host, a.port)
    send(f, "pair.request", {"code": a.code, "deviceName": "smoke-test"})
    tls.settimeout(130)  # the PC waits up to 2 minutes for you to click Allow
    resp = read(f)
    expect(resp["type"] == "pair.accept", f"pair.accept (got {resp['type']} {resp.get('payload')})")
    token = resp["payload"].get("authToken", "")
    expect(len(token) >= 20, "pair.accept carries a permanent authToken")
    print(f"\nTOKEN       {token}\nFINGERPRINT {fp}\nPC          {resp['payload'].get('deviceId')}")


def cmd_session(a):
    tls, f, _ = connect(a.host, a.port, a.fingerprint)
    tls.settimeout(15)
    send(f, "auth.hello", {"token": a.token})
    resp = read(f)
    if resp["type"] == "auth.reject":
        expect(a.expect_reject, "auth.reject for an unknown token")
        print("\n(token rejected as expected)")
        return
    expect(resp["type"] == "auth.ok", "auth.ok")

    send(f, "ping"); expect(read(f)["type"] == "pong", "ping -> pong")

    rid = send(f, "display.brightness.get")
    r = read(f)
    expect(r["type"] == "display.brightness.state" and r["id"] == rid, "brightness.get answered with the request id")
    print(f"      brightness: {r['payload']}")
    if a.set_brightness is not None and r["payload"].get("ok"):
        rid = send(f, "display.brightness.set", {"level": a.set_brightness})
        r = read(f)
        expect(r["payload"].get("ok") and r["payload"].get("level") == a.set_brightness, f"brightness.set {a.set_brightness}")

    rid = send(f, "power.action", {"action": "bogus"})
    r = read(f)
    expect(r["type"] == "power.result" and r["id"] == rid and r["payload"].get("ok") is False, "invalid power action refused")
    print("\nAll checks passed. (Real sleep/restart/shutdown are never triggered by this script.)")


if __name__ == "__main__":
    p = argparse.ArgumentParser()
    sub = p.add_subparsers(dest="cmd", required=True)
    for name in ("pair", "session"):
        sp = sub.add_parser(name)
        sp.add_argument("--host", required=True)
        sp.add_argument("--port", type=int, default=52122)
    sub.choices["pair"].add_argument("--code", required=True)
    s = sub.choices["session"]
    s.add_argument("--token", required=True)
    s.add_argument("--fingerprint")
    s.add_argument("--set-brightness", type=int)
    s.add_argument("--expect-reject", action="store_true")
    a = p.parse_args()
    {"pair": cmd_pair, "session": cmd_session}[a.cmd](a)
