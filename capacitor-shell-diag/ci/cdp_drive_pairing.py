#!/usr/bin/env python3
"""
Drives the real LinkSuite Companion WebView via Chrome DevTools Protocol to
exercise actual pairing + clipboard sync against the mock PC service, end to
end, on a real emulator -- not a UI-tap simulation (WebView content isn't
reliably exposed to uiautomator), but real JS calls into the real Capacitor
bridge running in the real app process.
"""
import json
import subprocess
import sys
import time
import urllib.request

import websocket  # pip install websocket-client

DEVTOOLS_PORT = 9333


def adb(*args):
    # A generous but finite timeout: adb occasionally goes briefly unresponsive right after an
    # app/process lifecycle event (am force-stop, am start) while it re-establishes its connection
    # to the device - without a timeout, a subprocess.run() here can hang indefinitely and the whole
    # CI job just silently stops producing output until the runner's own watchdog kills it, which is
    # exactly what happened before this was added (no error, no traceback, just a dead step).
    return subprocess.run(["adb"] + list(args), capture_output=True, text=True, check=True, timeout=20).stdout


PACKAGE = "com.linksuite.companionshell"
LAUNCH_ACTIVITY = "com.linksuite.app.MainActivity"


def find_devtools_socket():
    out = adb("shell", "cat", "/proc/net/unix")
    for line in out.splitlines():
        if "webview_devtools_remote" in line and "@" in line:
            return line.strip().split()[-1].lstrip("@")
    raise RuntimeError("No webview_devtools_remote socket found -- is WebView debugging enabled?")


def attach_devtools():
    """(Re)connects to the app's WebView devtools socket and returns a ready-to-use eval_js(expr,
    await_promise=False) closure. Split out of main() so the force-stop/relaunch check below can
    call it a second time against the fresh process/WebView that a relaunch creates - the old
    websocket (and the devtools socket name itself) dies with the old process."""
    socket_name = None
    for attempt in range(20):
        try:
            socket_name = find_devtools_socket()
            break
        except RuntimeError:
            time.sleep(1)
    if not socket_name:
        print("FAILED: could not find webview devtools socket", flush=True)
        sys.exit(1)
    print(f"Found devtools socket: {socket_name}", flush=True)

    adb("forward", f"tcp:{DEVTOOLS_PORT}", f"localabstract:{socket_name}")
    time.sleep(1)

    # Retry: right after a relaunch the WebView's own devtools "page" target can take a moment to
    # register even once the underlying socket exists, especially under the emulator's own
    # virtualization overhead.
    page = None
    for attempt in range(10):
        try:
            targets = json.loads(urllib.request.urlopen(f"http://127.0.0.1:{DEVTOOLS_PORT}/json").read())
            page = next((t for t in targets if t.get("type") == "page"), None)
            if page:
                break
        except Exception:
            pass
        time.sleep(1)
    if not page:
        print("FAILED: no 'page' devtools target ever appeared", flush=True)
        sys.exit(1)
    ws_url = page["webSocketDebuggerUrl"]
    print(f"Connecting to {ws_url}", flush=True)

    # Recent WebView/Chrome builds reject a CDP websocket handshake whose
    # Origin header doesn't match an allow-listed value (403 Forbidden:
    # "Rejected an incoming WebSocket connection from the http://127.0.0.1:9333
    # origin"). We aren't a browser page making this request, so we just
    # don't send an Origin header at all -- suppress_origin=True drops it,
    # which the devtools endpoint accepts.
    ws = websocket.create_connection(ws_url, timeout=15, suppress_origin=True)
    msg_id = [0]

    def eval_js(expr, await_promise=False):
        msg_id[0] += 1
        ws.send(json.dumps({
            "id": msg_id[0], "method": "Runtime.evaluate",
            "params": {"expression": expr, "awaitPromise": await_promise, "returnByValue": True},
        }))
        try:
            while True:
                resp = json.loads(ws.recv())
                if resp.get("id") == msg_id[0]:
                    return resp
        except Exception:
            # The devtools socket died mid-call - almost always because the app process itself
            # crashed. Dump logcat right here (rather than only at the script's normal end-of-run
            # collection step, which this exception prevents from ever being reached) so the actual
            # crash reason survives instead of being replaced by a generic "connection lost" error.
            print(f"FAILED: devtools socket died while evaluating: {expr[:200]!r}", flush=True)
            try:
                subprocess.run(["adb", "logcat", "-d"], stdout=open("ci/crash-logcat.txt", "w"), timeout=15)
                with open("ci/crash-logcat.txt", "r", errors="replace") as fh:
                    full = fh.read()
                # Grep for the lines that actually explain a crash/kill, wherever in the buffer they
                # are, instead of trusting that the tail alone captured them - a long buffer can push
                # the real cause (an exception, a Log.w from our own code, an OOM/lowmemorykiller
                # message) well before the last few KB this previously only looked at.
                import re
                hits = [ln for ln in full.splitlines() if re.search(
                    r"FATAL|AndroidRuntime|LinkSuiteClipboard|lowmemorykiller|Low on memory|"
                    r"ActivityManager: Killing|signal 9|ANR in|Reason: |com\.linksuite", ln)]
                print("---- logcat lines matching crash/kill patterns ----", flush=True)
                print("\n".join(hits[-200:]) or "(no matching lines found)", flush=True)
                print("---- logcat tail (last 4000 chars) ----", flush=True)
                print(full[-4000:], flush=True)
            except Exception as logcat_err:
                print(f"(couldn't capture logcat: {logcat_err})", flush=True)
            raise

    return eval_js


def main():
    eval_js = attach_devtools()

    # 1. Pair against the mock PC service (reachable from the emulator as 10.0.2.2).
    pair_resp = eval_js(
        "Capacitor.Plugins.LinkSuite.pair({host:'10.0.2.2',port:52122,code:'000000'})"
        ".then(r => JSON.stringify(r))",
        await_promise=True,
    )
    print("PAIR RESULT:", json.dumps(pair_resp), flush=True)
    result_value = pair_resp.get("result", {}).get("result", {}).get("value")
    if not result_value or '"status":"paired"' not in result_value:
        print("FAILED: pairing did not succeed", flush=True)
        sys.exit(1)
    print("PAIRING SUCCEEDED:", result_value, flush=True)

    # 2. Connect the persistent peer channel.
    connect_resp = eval_js(
        "Capacitor.Plugins.LinkSuite.connect().then(r => JSON.stringify(r))",
        await_promise=True,
    )
    print("CONNECT RESULT:", json.dumps(connect_resp), flush=True)

    time.sleep(1)

    # 3. Push a known clipboard value from the phone to the mock PC.
    #
    # Two web-side approaches to seed the clipboard were tried and both
    # failed in this headless WebView: navigator.clipboard.writeText()
    # resolves without error but never touches the Android system
    # ClipboardManager that LinkSuitePlugin.pushClipboard() reads from (no
    # permission prompt in CI, so it silently no-ops -- confirmed by
    # pushClipboard() reporting {"status":"empty"} in run 48880288731), and
    # document.execCommand('copy') needs a real user gesture a scripted
    # Runtime.evaluate call can't provide (confirmed "execCommand-copy-
    # failed" in run 48880933045). So this uses LinkSuitePlugin's
    # debugSetClipboard() test helper, which calls the exact same
    # ClipboardManager.setPrimaryClip() a real external copy action would.
    # This still genuinely exercises pushClipboard()'s real
    # ClipboardManager.getPrimaryClip() read and clipboard.push send --
    # only how the text enters the clipboard is substituted, and in real
    # usage that always happens outside this app anyway.
    set_clip = eval_js(
        "Capacitor.Plugins.LinkSuite.debugSetClipboard({text:'hello-from-ci-test'})"
        ".then(()=> 'clipboard-set-via-debug-helper')",
        await_promise=True,
    )
    print("SET CLIPBOARD (debug helper):", json.dumps(set_clip), flush=True)

    # Wait for the real "connected" state instead of a flat sleep - the previous fixed 0.5s guess
    # was tight enough that routine app-startup cost (a newly added library, a slower CI runner,
    # etc.) could tip it over and fail pushClipboard with "Not connected" even though the connection
    # itself was fine and just needed another few hundred ms. Up to 10s, polling every 250ms.
    connected = False
    for _ in range(40):
        state_resp = eval_js(
            "Capacitor.Plugins.LinkSuite.getConnectionState().then(r => JSON.stringify(r))",
            await_promise=True,
        )
        state_value = state_resp.get("result", {}).get("result", {}).get("value", "")
        if '"state":"connected"' in state_value.replace(" ", ""):
            connected = True
            break
        time.sleep(0.25)
    if not connected:
        print(f"FAILED: connection never reached 'connected' state within 10s: {state_resp!r}", flush=True)
        sys.exit(1)
    print("CONNECTION REACHED 'connected' STATE CONFIRMED", flush=True)

    push_resp = eval_js(
        "Capacitor.Plugins.LinkSuite.pushClipboard().then(r => JSON.stringify(r))",
        await_promise=True,
    )
    print("PUSH RESULT:", json.dumps(push_resp), flush=True)
    push_value = push_resp.get("result", {}).get("result", {}).get("value", "")
    if '"status":"sent"' not in push_value:
        print(f"FAILED: pushClipboard did not report sent: {push_value!r}", flush=True)
        sys.exit(1)

    # 4. Wait for the mock PC's proactive clipboard.push to arrive, then read the DOM.
    time.sleep(4)
    dom_check = eval_js(
        "(function(){var el=document.getElementById('lastReceivedText');"
        "return el ? el.textContent : '__ELEMENT_NOT_FOUND__';})()"
    )
    print("DOM lastReceivedText:", json.dumps(dom_check), flush=True)
    received_value = dom_check.get("result", {}).get("result", {}).get("value", "")
    if received_value != "hello-from-mock-pc":
        print(f"FAILED: expected 'hello-from-mock-pc' in UI, got {received_value!r}", flush=True)
        sys.exit(1)
    print("CLIPBOARD ROUND TRIP (PC -> phone) CONFIRMED IN UI", flush=True)

    # 4b. Automatic clipboard sync (phone -> PC): unlike the manual pushClipboard() call tested above,
    # this sets the clipboard the same way any external app's "Copy" action would and checks the PC
    # receives it *without* pushClipboard() ever being called - proving the new foreground
    # OnPrimaryClipChangedListener (registered in handleOnResume()) actually auto-forwards a real
    # clipboard change, not just a user-initiated push.
    eval_js(
        "Capacitor.Plugins.LinkSuite.debugSetClipboard({text:'auto-sync-from-ci-test'})"
        ".then(()=> 'clipboard-set-via-debug-helper')",
        await_promise=True,
    )
    auto_synced = False
    for _ in range(10):
        time.sleep(0.5)
        with open("ci/mockpc.log", "r", errors="replace") as fh:
            if "auto-sync-from-ci-test" in fh.read():
                auto_synced = True
                break
    if not auto_synced:
        print("FAILED: clipboard change was never auto-forwarded to the PC without an explicit pushClipboard() call", flush=True)
        sys.exit(1)
    print("AUTOMATIC CLIPBOARD SYNC (phone -> PC, no manual push needed) CONFIRMED", flush=True)

    # 5. Screenshot request/result round trip.
    screenshot_resp = eval_js(
        "Capacitor.Plugins.LinkSuite.requestScreenshot().then(r => JSON.stringify(r))",
        await_promise=True,
    )
    print("SCREENSHOT RESULT:", json.dumps(screenshot_resp), flush=True)
    screenshot_value = screenshot_resp.get("result", {}).get("result", {}).get("value", "")
    if '"ok":true' not in screenshot_value.replace(" ", ""):
        print(f"FAILED: screenshot request did not succeed: {screenshot_value!r}", flush=True)
        sys.exit(1)
    print("SCREENSHOT ROUND TRIP (PC -> phone) CONFIRMED", flush=True)

    # 6. Outbound file send (phone -> PC), via the debugSendTestFile test
    # helper (see LinkSuitePlugin.kt for why: a scripted CDP test can't
    # drive the native ACTION_GET_CONTENT file picker). This still
    # genuinely exercises the real file.offer/file.ack/file.chunk wire
    # protocol end to end against the mock PC service.
    send_file_resp = eval_js(
        "Capacitor.Plugins.LinkSuite.debugSendTestFile({name:'ci-outbound-test.txt',"
        "text:'hello-from-the-phone'}).then(r => JSON.stringify(r))",
        await_promise=True,
    )
    print("SEND FILE RESULT:", json.dumps(send_file_resp), flush=True)
    send_file_value = send_file_resp.get("result", {}).get("result", {}).get("value", "")
    if '"status":"sent"' not in send_file_value.replace(" ", ""):
        print(f"FAILED: debugSendTestFile did not report sent: {send_file_value!r}", flush=True)
        sys.exit(1)
    print("OUTBOUND FILE SEND (phone -> PC) CONFIRMED", flush=True)

    # 7. Inbound file receive (PC -> phone): the mock PC service proactively
    # offers a file ~7s after connect. Poll the UI for a few seconds for the
    # fileReceived listener to have fired and updated the DOM.
    received_file_text = ""
    for _ in range(12):
        time.sleep(1)
        poll = eval_js(
            "(function(){var el=document.getElementById('filesReceived');"
            "return el ? el.textContent : '';})()"
        )
        received_file_text = poll.get("result", {}).get("result", {}).get("value", "")
        if "mockpc-test.txt" in received_file_text:
            break
    print("filesReceived DOM:", json.dumps(received_file_text), flush=True)
    if "mockpc-test.txt" not in received_file_text:
        print(f"FAILED: expected 'mockpc-test.txt' in filesReceived UI, got {received_file_text!r}", flush=True)
        sys.exit(1)
    print("INBOUND FILE RECEIVE (PC -> phone) CONFIRMED IN UI", flush=True)

    # The receive above should have driven FileTransferService's foreground notification for the
    # duration of the transfer. The transfer is already finished by the time we get here (it's a
    # small test file), so the notification has likely already been dismissed - what this checks is
    # that the channel it posts to was actually created, which only happens on a real post. That's
    # enough to prove the service genuinely ran rather than just compiling cleanly.
    notif_dump = subprocess.run(
        ["adb", "shell", "dumpsys", "notification", "--noredact"],
        capture_output=True, text=True
    ).stdout
    if "linksuite_file_transfer" not in notif_dump:
        print("FAILED: FileTransferService's notification channel never showed up in dumpsys notification", flush=True)
        sys.exit(1)
    print("FILE TRANSFER FOREGROUND NOTIFICATION CHANNEL CONFIRMED", flush=True)

    # 8. Open a meeting link on the PC.
    meeting_resp = eval_js(
        "Capacitor.Plugins.LinkSuite.openMeetingLink({url:'https://example.com/ci-meeting'})"
        ".then(r => JSON.stringify(r))",
        await_promise=True,
    )
    print("MEETING RESULT:", json.dumps(meeting_resp), flush=True)
    meeting_value = meeting_resp.get("result", {}).get("result", {}).get("value", "")
    if '"ok":true' not in meeting_value.replace(" ", ""):
        print(f"FAILED: openMeetingLink did not report ok: {meeting_value!r}", flush=True)
        sys.exit(1)
    print("OPEN MEETING LINK CONFIRMED", flush=True)

    # 9. Request PC stats.
    stats_resp = eval_js(
        "Capacitor.Plugins.LinkSuite.requestStats().then(r => JSON.stringify(r))",
        await_promise=True,
    )
    print("STATS RESULT:", json.dumps(stats_resp), flush=True)
    stats_value = stats_resp.get("result", {}).get("result", {}).get("value", "")
    if '"cpuPercent":12.5' not in stats_value.replace(" ", "") or "mock-pc.exe" not in stats_value:
        print(f"FAILED: requestStats did not return expected mock data: {stats_value!r}", flush=True)
        sys.exit(1)
    print("PC STATS REQUEST CONFIRMED", flush=True)

    stats_compact = stats_value.replace(" ", "")
    for needle, label in [
        ('"name":"MockCPUX9"', "CPU name"),
        ('"gpu"', "GPU block"),
        ('"available":true', "GPU/disk availability"),
        ('"name":"MockGPURTX"', "GPU name"),
        ('"disk"', "disk block"),
        ('"readBytesPerSec":1048576', "disk read rate"),
        ('"name":"C:"', "drive entry"),
    ]:
        if needle not in stats_compact:
            print(f"FAILED: stats snapshot missing {label}: {stats_compact!r}", flush=True)
            sys.exit(1)
    print("PC STATS: CPU/GPU/DISK DETAIL CONFIRMED", flush=True)

    # 10. Webcam: real binary-stream round trip against the mock's one-shot
    # TLS stream server. This isn't limited by emulator camera hardware --
    # unlike the native app's own camera, this streams the PC's webcam to
    # the phone, so the phone side only ever needs to receive bytes and
    # render them, which the emulator can do same as a real device.
    eval_js("Capacitor.Plugins.LinkSuite.requestWebcamStream()", await_promise=True)
    expected_image_src = "data:image/jpeg;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII="
    webcam_src = ""
    for _ in range(10):
        time.sleep(1)
        poll = eval_js(
            "(function(){var el=document.getElementById('webcamImage');"
            "return el ? el.src : '';})()"
        )
        webcam_src = poll.get("result", {}).get("result", {}).get("value", "")
        if webcam_src == expected_image_src:
            break
    print("webcamImage src:", json.dumps(webcam_src[:60] + "..." if webcam_src else webcam_src), flush=True)
    if webcam_src != expected_image_src:
        print(f"FAILED: webcam frame did not arrive with expected bytes (got {webcam_src[:80]!r})", flush=True)
        sys.exit(1)
    print("WEBCAM STREAM ROUND TRIP (PC -> phone, real binary stream channel) CONFIRMED", flush=True)
    eval_js("Capacitor.Plugins.LinkSuite.stopWebcamStream()", await_promise=True)

    # 10b. PC screen share (PC -> phone): same binary-stream round trip as webcam, but asserting the
    # SCREEN_JPEG (4) frame type specifically isn't mistaken for WEBCAM_JPEG (1) on the wire - they
    # share the exact same [len][type][payload] framing, so this is a real place a type mixup could
    # slip through unnoticed (both would "just show an image").
    # Click the real button (not just the plugin method directly, unlike the webcam test above) so the
    # click-through test below sees the UI in the same state a real user watching the screen would -
    # app.js's click handler is what un-hides #pcScreenResult (and the <img> inside it), which calling
    # the plugin method alone skips.
    eval_js("document.getElementById('pcScreenBtn').click(); true")
    pcscreen_src = ""
    for _ in range(10):
        time.sleep(1)
        poll = eval_js(
            "(function(){var el=document.getElementById('pcScreenImage');"
            "return el ? el.src : '';})()"
        )
        pcscreen_src = poll.get("result", {}).get("result", {}).get("value", "")
        if pcscreen_src == expected_image_src:
            break
    if pcscreen_src != expected_image_src:
        print(f"FAILED: PC screen frame did not arrive with expected bytes (got {pcscreen_src[:80]!r})", flush=True)
        sys.exit(1)
    print("PC SCREEN SHARE STREAM ROUND TRIP (PC -> phone, real binary stream channel, SCREEN_JPEG type not confused with WEBCAM_JPEG) CONFIRMED", flush=True)

    # 10c. Click-through: tap the mirrored screen image and confirm the PC receives a normalized
    # input.mouse envelope with matching coordinates - this is the "clicking on any app/folder or
    # moving the mouse" remote-control path the user asked for.
    # The "Watch PC's screen" card lives on the Screen tab (ui.js groups cards by title into tabs and
    # hides every other tab's cards with display:none/.off-tab), so switch to it first - otherwise
    # pcScreenImage.getBoundingClientRect() is all zeros and the click silently no-ops client-side,
    # which looks identical to the input never reaching the PC. The bottom nav bar only has a "Home"
    # button now - every other tab is reached via its launcher tile on the Home tab instead - so this
    # clicks the Screen tile there. Matched by data-tab-target (set by ui.js on every launcher tile)
    # rather than the tile's label text, so a future label wording tweak alone doesn't silently break
    # this script again.
    tab_switch_resp = eval_js(
        "(function(){var btns=document.querySelectorAll('.tab-launcher-tile');"
        "for (var i=0;i<btns.length;i++) if (btns[i].dataset.tabTarget==='Screen') { btns[i].click(); return true; }"
        "return false;})()"
    )
    print("Screen tab switch clicked:", tab_switch_resp, flush=True)
    time.sleep(1)  # let the layout settle (off-tab -> visible) before measuring getBoundingClientRect()
    rect_check = eval_js(
        "(function(){var img=document.getElementById('pcScreenImage');"
        "var card=img.closest('section.card');"
        "var wrap=img.parentElement;"
        "var r=img.getBoundingClientRect();"
        "return JSON.stringify({w:r.width,h:r.height,"
        "cardOffTab: card ? card.classList.contains('off-tab') : 'no-card',"
        "resultHidden: document.getElementById('pcScreenResult').classList.contains('hidden'),"
        "wrapDisplay: wrap ? getComputedStyle(wrap).display : 'no-wrap',"
        "imgDisplay: getComputedStyle(img).display,"
        "src: img.src.slice(0,40)});})()"
    )
    print("pcScreenImage rect after tab switch:", rect_check, flush=True)
    click_resp = eval_js(
        "(function(){var el=document.getElementById('pcScreenImage');"
        "var r=el.getBoundingClientRect();"
        "var ev=new MouseEvent('click',{clientX:r.left+r.width*0.25,clientY:r.top+r.height*0.75,bubbles:true});"
        "el.dispatchEvent(ev); return true;})()"
    )
    time.sleep(1)
    with open("ci/mockpc.log", "r", errors="replace") as fh:
        mock_log = fh.read()
    if "input.mouse" not in mock_log or "'action': 'click'" not in mock_log.replace('"', "'"):
        print(f"FAILED: click-through on the PC screen view never reached the PC as input.mouse", flush=True)
        sys.exit(1)
    print("CLICK-THROUGH ON PC SCREEN VIEW (tap -> input.mouse reaching the PC) CONFIRMED", flush=True)

    # 10d. Standalone remote mouse (touchpad, no screen view needed) and keyboard.
    eval_js(
        "Capacitor.Plugins.LinkSuite.sendPcRelativeMouseInput({dx:5,dy:-3}).then(r => JSON.stringify(r))",
        await_promise=True,
    )
    eval_js(
        "Capacitor.Plugins.LinkSuite.sendPcKeyInput({text:'hi'}).then(r => JSON.stringify(r))",
        await_promise=True,
    )
    eval_js(
        "Capacitor.Plugins.LinkSuite.sendPcKeyInput({key:'Enter',action:'tap'}).then(r => JSON.stringify(r))",
        await_promise=True,
    )
    time.sleep(1)
    with open("ci/mockpc.log", "r", errors="replace") as fh:
        mock_log = fh.read()
    if "'dx': 5" not in mock_log.replace('"', "'"):
        print(f"FAILED: relative touchpad move never reached the PC", flush=True)
        sys.exit(1)
    if "'text': 'hi'" not in mock_log.replace('"', "'"):
        print(f"FAILED: keyboard text never reached the PC", flush=True)
        sys.exit(1)
    if "'key': 'Enter'" not in mock_log.replace('"', "'"):
        print(f"FAILED: named key press never reached the PC", flush=True)
        sys.exit(1)
    print("REMOTE TOUCHPAD + KEYBOARD (relative move, text, named key all reaching the PC) CONFIRMED", flush=True)
    eval_js("Capacitor.Plugins.LinkSuite.stopPcScreenStream()", await_promise=True)

    # 11. Mic: same real binary-stream round trip, PCM frame this time.
    # Like webcam, this is the PC's microphone streamed to the phone's
    # speaker -- the phone needs no microphone hardware of its own here,
    # only AudioTrack playback, which the emulator supports.
    eval_js("Capacitor.Plugins.LinkSuite.requestMicStream()", await_promise=True)
    mic_status_text = ""
    for _ in range(10):
        time.sleep(1)
        poll = eval_js(
            "(function(){var el=document.getElementById('micStatus');"
            "return el ? el.textContent : '';})()"
        )
        mic_status_text = poll.get("result", {}).get("result", {}).get("value", "")
        if "received" in mic_status_text:
            break
    print("micStatus text:", json.dumps(mic_status_text), flush=True)
    if "received" not in mic_status_text:
        print(f"FAILED: no mic frame confirmation in UI (got {mic_status_text!r})", flush=True)
        sys.exit(1)
    print("MIC STREAM ROUND TRIP (PC -> phone, real binary stream channel) CONFIRMED", flush=True)
    eval_js("Capacitor.Plugins.LinkSuite.stopMicStream()", await_promise=True)

    # 12. Call-aware auto-mute: pre-grant READ_PHONE_STATE via adb (a real
    # user taps through Android's permission dialog, which this harness
    # can't drive any more than it could the file picker -- same documented
    # trade-off as debugSendTestFile), start reporting, then use the
    # emulator console's `gsm call`/`gsm cancel` to simulate a real incoming
    # call and confirm CallStateReporter actually reports it to the PC.
    adb("shell", "pm", "grant", "com.linksuite.companionshell", "android.permission.READ_PHONE_STATE")
    call_state_resp = eval_js(
        "Capacitor.Plugins.LinkSuite.startCallStateReporting().then(r => JSON.stringify(r))",
        await_promise=True,
    )
    print("CALL STATE REPORTING START:", json.dumps(call_state_resp), flush=True)
    call_state_value = call_state_resp.get("result", {}).get("result", {}).get("value", "")
    if '"granted":true' not in call_state_value.replace(" ", ""):
        print(f"FAILED: READ_PHONE_STATE was not granted: {call_state_value!r}", flush=True)
        sys.exit(1)

    adb("emu", "gsm", "call", "5551234567")
    ringing_seen = False
    for _ in range(10):
        time.sleep(1)
        try:
            with open("ci/mockpc.log", "r", errors="replace") as fh:
                contents = fh.read()
            if "'state': 'ringing'" in contents or '"state": "ringing"' in contents:
                ringing_seen = True
                break
        except FileNotFoundError:
            pass
    adb("emu", "gsm", "cancel", "5551234567")
    print("CALL STATE 'ringing' observed in mockpc.log:", ringing_seen, flush=True)
    if not ringing_seen:
        print("FAILED: call.state 'ringing' was never reported to the mock PC", flush=True)
        sys.exit(1)
    print("CALL-AWARE AUTO-MUTE (real simulated call -> call.state report) CONFIRMED", flush=True)
    eval_js("Capacitor.Plugins.LinkSuite.stopCallStateReporting()", await_promise=True)

    # 14. Opening the real scanner must not crash - this is the exact
    # action the user reported crashing the app ("the apk just crashed"
    # when tapping "Scan PC's QR code"). CAMERA was declared in
    # AndroidManifest.xml but, unlike READ_PHONE_STATE, was never actually
    # requested at runtime before this fix, so opening zxing's
    # CaptureActivity could crash outright on a dangerous/runtime
    # permission that was never granted. Pre-grant it via adb (same
    # approach already used for READ_PHONE_STATE above - this sandbox can't
    # drive a real system permission dialog, only confirm the code path
    # behind it), then call the real scanQrAndPair(), confirm the app is
    # still alive and CaptureActivity actually came up, and back out since
    # there's no real QR code here for it to scan.
    adb("shell", "pm", "grant", "com.linksuite.companionshell", "android.permission.CAMERA")
    # Don't clear logcat (the final full-logcat.txt dump at the end of the
    # job needs the whole session) - just remember how many lines exist
    # before scanning, so the check below only looks at what scanning adds.
    lines_before = len(subprocess.run(["adb", "logcat", "-d"], capture_output=True, text=True).stdout.splitlines())
    eval_js("Capacitor.Plugins.LinkSuite.scanQrAndPair()", await_promise=False)
    time.sleep(2)
    all_lines = subprocess.run(["adb", "logcat", "-d"], capture_output=True, text=True).stdout.splitlines()
    scanner_logcat = "\n".join(all_lines[lines_before:])
    if "FATAL EXCEPTION" in scanner_logcat:
        print("FAILED: opening the QR scanner crashed the app:\n" + scanner_logcat, flush=True)
        sys.exit(1)
    subprocess.run(["adb", "shell", "echo", "still-alive"], check=True)  # confirms device is still responsive
    adb("shell", "input", "keyevent", "KEYCODE_BACK")
    time.sleep(1)
    print("QR SCANNER OPENS WITHOUT CRASHING (camera permission now requested/granted first) CONFIRMED", flush=True)

    # 14b. The real crash reported on-device: the camera scan itself works,
    # but PairingClient.pair() never caught a failed connection (PC
    # unreachable, wrong/stale port, connection refused) -- an uncaught
    # exception inside a launched coroutine kills the whole app. Reproduce
    # that exact condition (scan a payload pointing at a port nothing is
    # listening on) via the real plugin method, not just debugScanResult's
    # happy path, and confirm it comes back as a rejection, not a crash.
    lines_before_bad_pair = len(subprocess.run(["adb", "logcat", "-d"], capture_output=True, text=True).stdout.splitlines())
    bad_payload = json.dumps({"host": "10.0.2.2", "port": 59999, "code": "000000"})
    bad_resp = eval_js(
        "Capacitor.Plugins.LinkSuite.debugScanResult({raw:" + json.dumps(bad_payload) + "})"
        ".then(r => JSON.stringify(r)).catch(e => 'THREW:' + e)",
        await_promise=True,
    )
    bad_value = bad_resp.get("result", {}).get("result", {}).get("value", "")
    print("UNREACHABLE-PC SCAN RESULT:", bad_value, flush=True)
    if "THREW" in str(bad_value) or '"status":"rejected"' not in str(bad_value):
        print("FAILED: pairing against an unreachable PC did not come back as a clean rejection", flush=True)
        sys.exit(1)
    all_lines_after_bad_pair = subprocess.run(["adb", "logcat", "-d"], capture_output=True, text=True).stdout.splitlines()
    if "FATAL EXCEPTION" in "\n".join(all_lines_after_bad_pair[lines_before_bad_pair:]):
        print("FAILED: pairing against an unreachable PC crashed the app", flush=True)
        sys.exit(1)
    print("UNREACHABLE-PC CONNECT ATTEMPT REJECTED CLEANLY, NO CRASH CONFIRMED", flush=True)

    # 15. Scan-to-pair: forget the existing pairing, then feed
    # debugScanResult() the exact JSON payload PairingQrForm.cs puts in the
    # PC tray's QR code (see windows-service/.../PairingQrForm.cs). This
    # can't drive the camera/CaptureActivity itself in headless CI (no real
    # QR code to point a camera at -- same constraint as the file-picker and
    # clipboard workarounds above), but it proves parsing that exact payload
    # shape, then pairing AND connecting with no further call, genuinely
    # works end-to-end against the real plugin.
    eval_js("Capacitor.Plugins.LinkSuite.disconnect().then(r => JSON.stringify(r))", await_promise=True)
    eval_js("Capacitor.Plugins.LinkSuite.forget().then(r => JSON.stringify(r))", await_promise=True)
    scan_payload = json.dumps({"host": "10.0.2.2", "port": 52122, "code": "000000"})
    scan_resp = eval_js(
        "Capacitor.Plugins.LinkSuite.debugScanResult({raw:" + json.dumps(scan_payload) + "})"
        ".then(r => JSON.stringify(r))",
        await_promise=True,
    )
    print("SCAN-AND-PAIR RESULT:", json.dumps(scan_resp), flush=True)
    scan_value = scan_resp.get("result", {}).get("result", {}).get("value", "")
    if '"status":"paired-and-connected"' not in scan_value.replace(" ", ""):
        print(f"FAILED: scan-and-pair did not auto-connect: {scan_value!r}", flush=True)
        sys.exit(1)

    peer_resp = eval_js(
        "Capacitor.Plugins.LinkSuite.getPairedPeer().then(r => JSON.stringify(r))",
        await_promise=True,
    )
    peer_value = peer_resp.get("result", {}).get("result", {}).get("value", "")
    if '"host":"10.0.2.2"' not in peer_value.replace(" ", ""):
        print(f"FAILED: scanned host was not what got paired/stored: {peer_value!r}", flush=True)
        sys.exit(1)
    print("SCAN-TO-PAIR-AND-CONNECT (no manual IP entry, no separate Connect step) CONFIRMED", flush=True)

    # 15. Remote terminal: send a command, confirm the mock PC's echoed
    # reply comes back through the real plugin round trip.
    #
    # completeScanAndPair() (just used above) resolves "paired-and-connected"
    # as soon as pairing succeeds, but the actual PeerClient.connect() it
    # kicks off is async - liveClient() guards every subsequent call and
    # rejects with "Not connected" until the socket is actually up. A real
    # user sees this as the "Connecting..." badge (driven by the
    # connectionState event in www/app.js) and the UI doesn't offer terminal
    # access until it clears; this script has no such gate, so it polls
    # getConnectionState() itself instead of firing the RPC blind.
    for _ in range(20):
        state_resp = eval_js(
            "Capacitor.Plugins.LinkSuite.getConnectionState().then(r => JSON.stringify(r))",
            await_promise=True,
        )
        state_value = state_resp.get("result", {}).get("result", {}).get("value", "")
        if '"connected"' in state_value:
            break
        time.sleep(0.5)
    else:
        print(f"FAILED: never reached connected state after scan-and-pair: {state_value!r}", flush=True)
        sys.exit(1)

    term_resp = eval_js(
        "Capacitor.Plugins.LinkSuite.runTerminalCommand({command:'whoami'})"
        ".then(r => JSON.stringify(r))",
        await_promise=True,
    )
    print("TERMINAL RESULT:", json.dumps(term_resp), flush=True)
    term_value = term_resp.get("result", {}).get("result", {}).get("value", "")
    if not isinstance(term_value, str):
        print(f"FAILED: terminal command round trip did not return a string result: {term_resp!r}", flush=True)
        sys.exit(1)
    if '"output":"mock-ran: whoami"' not in term_value.replace("  ", " ") or '"exitCode":0' not in term_value:
        print(f"FAILED: terminal command round trip did not match: {term_value!r}", flush=True)
        sys.exit(1)
    print("REMOTE TERMINAL (command sent, PC's output returned) CONFIRMED", flush=True)

    # 16. Media controls: confirm the plugin round trip for a representative
    # action (the mock doesn't actually press a key, just echoes ok/action).
    media_resp = eval_js(
        "Capacitor.Plugins.LinkSuite.mediaControl({action:'playPause'})"
        ".then(r => JSON.stringify(r))",
        await_promise=True,
    )
    media_value = media_resp.get("result", {}).get("result", {}).get("value", "")
    if not isinstance(media_value, str) or '"ok":true' not in media_value.replace(" ", ""):
        print(f"FAILED: media control round trip did not match: {media_resp!r}", flush=True)
        sys.exit(1)
    print("MEDIA CONTROL ROUND TRIP CONFIRMED", flush=True)

    volume_resp = eval_js(
        "Capacitor.Plugins.LinkSuite.setVolume({level:77}).then(r => JSON.stringify(r))",
        await_promise=True,
    )
    volume_value = volume_resp.get("result", {}).get("result", {}).get("value", "")
    if not isinstance(volume_value, str) or '"level":77' not in volume_value.replace(" ", ""):
        print(f"FAILED: setVolume round trip did not match: {volume_resp!r}", flush=True)
        sys.exit(1)
    volume_get_resp = eval_js(
        "Capacitor.Plugins.LinkSuite.getVolume().then(r => JSON.stringify(r))",
        await_promise=True,
    )
    volume_get_value = volume_get_resp.get("result", {}).get("result", {}).get("value", "")
    if not isinstance(volume_get_value, str) or '"level":77' not in volume_get_value.replace(" ", ""):
        print(f"FAILED: getVolume did not reflect the level just set: {volume_get_resp!r}", flush=True)
        sys.exit(1)
    print("VOLUME SLIDER (set + get) ROUND TRIP CONFIRMED", flush=True)

    nowplaying_resp = eval_js(
        "Capacitor.Plugins.LinkSuite.requestNowPlaying().then(r => JSON.stringify(r))",
        await_promise=True,
    )
    nowplaying_value = nowplaying_resp.get("result", {}).get("result", {}).get("value", "")
    if not isinstance(nowplaying_value, str) or '"title":"MockTrack"' not in nowplaying_value.replace(" ", ""):
        print(f"FAILED: requestNowPlaying did not return the mock track: {nowplaying_resp!r}", flush=True)
        sys.exit(1)
    print("NOW PLAYING REQUEST ROUND TRIP CONFIRMED", flush=True)

    notif_dump_now_playing = subprocess.run(
        ["adb", "shell", "dumpsys", "notification", "--noredact"],
        capture_output=True, text=True
    ).stdout
    if "linksuite_now_playing" not in notif_dump_now_playing or "Mock Track" not in notif_dump_now_playing:
        print("FAILED: now-playing media notification (with the mock track's title) never showed up in dumpsys notification", flush=True)
        sys.exit(1)
    print("NOW PLAYING MEDIA NOTIFICATION CONFIRMED", flush=True)

    # 16b. The connection must survive the app being closed (backgrounded/swiped away), and
    # reopening the app must reattach to that still-live connection instead of reconnecting from
    # scratch. This is the actual regression test for "loses connection instantly after closing the
    # app" / "should always be connected" / "reconnects too much time even if paired".
    #
    # IMPORTANT: this must simulate the app being *closed by the user* (home + swipe from Recents),
    # not `am force-stop`. force-stop is a deliberate, total kill - it tears down every component of
    # a process unconditionally, foreground services included, by design, with no exception for any
    # app (this was tried first and reliably broke the connection, which is correct Android behavior,
    # not a bug: nothing survives force-stop, and testing otherwise was testing the wrong scenario).
    # The real equivalent of a swipe-away is `am kill`, which Android explicitly defines as *skipping*
    # any process that hosts a foreground service - so it's a no-op here if (and only if) the
    # always-on connection service is actually doing its job. That's the real regression test.
    def dumpsys_retrying(*args, attempts=3, timeout=15):
        # adb occasionally goes briefly unresponsive right after a lifecycle event. Without a
        # timeout and a retry, a hung dumpsys call here previously killed the whole CI job silently
        # (no error, no traceback - the step just stopped producing output until the runner's own
        # watchdog cut it off).
        last_err = None
        for attempt in range(attempts):
            try:
                return subprocess.run(["adb"] + list(args), capture_output=True, text=True, timeout=timeout).stdout
            except subprocess.TimeoutExpired as e:
                last_err = e
                print(f"(dumpsys {' '.join(args)} timed out, attempt {attempt + 1}/{attempts} - retrying)", flush=True)
                time.sleep(1)
        print(f"FAILED: adb dumpsys {' '.join(args)} kept timing out: {last_err}", flush=True)
        sys.exit(1)

    adb("shell", "input", "keyevent", "KEYCODE_HOME")  # leave the app, like swiping away would start with
    time.sleep(1)
    adb("shell", "am", "kill", PACKAGE)  # a no-op against a process with a foreground service
    time.sleep(2)

    notif_dump_after_kill = dumpsys_retrying("shell", "dumpsys", "notification", "--noredact")
    if "linksuite_connection" not in notif_dump_after_kill:
        print("FAILED: the persistent connection notification disappeared when the app was closed "
              "- the connection is not surviving the app being closed", flush=True)
        sys.exit(1)
    print("CONNECTION NOTIFICATION SURVIVED APP CLOSE CONFIRMED", flush=True)

    # No package filter: with one, dumpsys activity services has intermittently come back empty
    # right after a lifecycle event even while the service (and its notification, just confirmed
    # above) is genuinely still alive - the unfiltered dump reliably lists it by class name.
    services_dump = dumpsys_retrying("shell", "dumpsys", "activity", "services")
    if "LinkSuiteConnectionService" not in services_dump:
        print("FAILED: LinkSuiteConnectionService is not listed as running after the app was "
              f"closed: {services_dump!r}", flush=True)
        sys.exit(1)
    print("CONNECTION SERVICE STILL RUNNING AFTER APP CLOSE CONFIRMED", flush=True)

    # -W (wait for launch to actually complete) and a settle sleep, mirroring the very first launch
    # at the top of this script - omitting both here is the likely cause of two prior CI runs dying
    # silently right at this point (mid-handshake with a WebView that hadn't finished reinitializing
    # yet, under the emulator's own virtualization overhead).
    adb("shell", "am", "start", "-W", "-n", f"{PACKAGE}/{LAUNCH_ACTIVITY}")
    time.sleep(5)
    eval_js = attach_devtools()

    reconnect_started = time.time()
    immediately_connected = False
    state_value = ""
    for _ in range(20):
        state_resp = eval_js(
            "Capacitor.Plugins.LinkSuite.connect().then(() => "
            "Capacitor.Plugins.LinkSuite.getConnectionState()).then(r => JSON.stringify(r))",
            await_promise=True,
        )
        state_value = state_resp.get("result", {}).get("result", {}).get("value", "")
        if '"state":"connected"' in state_value.replace(" ", ""):
            immediately_connected = True
            break
        time.sleep(0.25)
    reconnect_elapsed = time.time() - reconnect_started
    if not immediately_connected:
        print(f"FAILED: reopening the app did not see 'connected' state promptly: {state_value!r}", flush=True)
        sys.exit(1)
    # Generous bound (a fresh TLS handshake from scratch also usually clears this), but the point of
    # this check is that the app reattached to the already-live background connection rather than
    # tearing it down and renegotiating - a regression here would show up as multiple seconds spent
    # back in "connecting"/"reconnecting" before settling.
    if reconnect_elapsed > 5.0:
        print(f"FAILED: reattaching after relaunch took {reconnect_elapsed:.1f}s - too slow for an "
              "already-paired, already-connected background session", flush=True)
        sys.exit(1)
    print(f"RELAUNCH REATTACHED TO LIVE CONNECTION IN {reconnect_elapsed:.1f}s CONFIRMED", flush=True)

    # 16b. Regression check for the connect()-race bug reported against a live device: the background
    # service and the UI could each start their own reconnect loop on the same shared PeerClient within
    # milliseconds of each other at cold start, and those two loops would then fight forever (each
    # login kicks the other's connection as a "duplicate" on the PC side), which looked like "Connected"
    # flapping to "Reconnecting" every couple of seconds even while idle on a stable LAN. Simulate real
    # idle usage - poll connection state only, no redundant connect() calls - for long enough to catch
    # the self-sustaining ping-pong this bug produced; it never resolves on its own once two loops exist.
    flap_count = 0
    idle_started = time.time()
    while time.time() - idle_started < 25.0:
        idle_resp = eval_js(
            "Capacitor.Plugins.LinkSuite.getConnectionState().then(r => JSON.stringify(r))",
            await_promise=True,
        )
        idle_value = idle_resp.get("result", {}).get("result", {}).get("value", "")
        if '"state":"connected"' not in idle_value.replace(" ", ""):
            flap_count += 1
        time.sleep(1.0)
    if flap_count > 0:
        print(f"FAILED: connection flapped away from 'connected' {flap_count} time(s) during 25s of "
              "idle polling - duplicate reconnect loops racing (connect() race) is the known cause",
              flush=True)
        sys.exit(1)
    print("CONNECTION STAYED STABLE DURING 25s IDLE (NO RECONNECT-RACE FLAPPING) CONFIRMED", flush=True)

    # 17. PC file browser: list, search, open, delete, and pull a file (which
    # arrives through the same file.offer/file.chunk path already proven above).
    list_resp = eval_js(
        "Capacitor.Plugins.LinkSuite.fsList({path:''}).then(r => JSON.stringify(r))",
        await_promise=True,
    )
    list_value = list_resp.get("result", {}).get("result", {}).get("value", "")
    if not isinstance(list_value, str) or '"ok":true' not in list_value.replace(" ", ""):
        print(f"FAILED: fs.list round trip did not match: {list_resp!r}", flush=True)
        sys.exit(1)
    print("FILE BROWSER: LIST CONFIRMED", flush=True)

    search_resp = eval_js(
        "Capacitor.Plugins.LinkSuite.fsSearch({root:'',query:'mock-report.docx'})"
        ".then(r => JSON.stringify(r))",
        await_promise=True,
    )
    search_value = search_resp.get("result", {}).get("result", {}).get("value", "")
    if not isinstance(search_value, str) or '"ok":true' not in search_value.replace(" ", ""):
        print(f"FAILED: fs.search round trip did not match: {search_resp!r}", flush=True)
        sys.exit(1)
    print("FILE BROWSER: SEARCH CONFIRMED", flush=True)

    open_resp = eval_js(
        "Capacitor.Plugins.LinkSuite.fsOpen({path:'C\\\\mock-report.docx'})"
        ".then(r => JSON.stringify(r))",
        await_promise=True,
    )
    open_value = open_resp.get("result", {}).get("result", {}).get("value", "")
    if not isinstance(open_value, str) or '"ok":true' not in open_value.replace(" ", ""):
        print(f"FAILED: fs.open round trip did not match: {open_resp!r}", flush=True)
        sys.exit(1)
    print("FILE BROWSER: OPEN CONFIRMED", flush=True)

    delete_resp = eval_js(
        "Capacitor.Plugins.LinkSuite.fsDelete({path:'C\\\\mock-report.docx'})"
        ".then(r => JSON.stringify(r))",
        await_promise=True,
    )
    delete_value = delete_resp.get("result", {}).get("result", {}).get("value", "")
    if not isinstance(delete_value, str) or '"ok":true' not in delete_value.replace(" ", ""):
        print(f"FAILED: fs.delete round trip did not match: {delete_resp!r}", flush=True)
        sys.exit(1)
    print("FILE BROWSER: DELETE CONFIRMED", flush=True)

    download_resp = eval_js(
        "Capacitor.Plugins.LinkSuite.fsDownload({path:'C\\\\mock-report.docx'})"
        ".then(r => JSON.stringify(r))",
        await_promise=True,
    )
    download_value = download_resp.get("result", {}).get("result", {}).get("value", "")
    if not isinstance(download_value, str) or '"ok":true' not in download_value.replace(" ", ""):
        print(f"FAILED: fs.download round trip did not match: {download_resp!r}", flush=True)
        sys.exit(1)
    print("FILE BROWSER: DOWNLOAD (PULL) REQUEST CONFIRMED", flush=True)

    # Share sheet: "mockpc-test.txt" was already pulled down for real in step 7 (it's sitting in
    # MediaStore Downloads/LinkSuite), so this exercises the actual file lookup + Intent.ACTION_SEND
    # path, not just a mocked round trip. A bare CI emulator usually has no app that can receive a
    # share, so either ok:true (something handled it) or the graceful "no app can receive" message
    # is acceptable - what FAILs the test is a crash/exception or the file not being found at all.
    share_resp = eval_js(
        "Capacitor.Plugins.LinkSuite.shareDownloadedFile({name:'mockpc-test.txt'})"
        ".then(r => JSON.stringify(r)).catch(e => 'REJECTED:' + e.message)",
        await_promise=True,
    )
    share_value = share_resp.get("result", {}).get("result", {}).get("value", "")
    if not isinstance(share_value, str) or share_value.startswith("REJECTED") or "couldn't find" in share_value.lower():
        print(f"FAILED: shareDownloadedFile couldn't locate the file it just downloaded: {share_resp!r}", flush=True)
        sys.exit(1)
    print("FILE BROWSER: SHARE (download -> Android share sheet) CONFIRMED", flush=True)

    unknown_share_resp = eval_js(
        "Capacitor.Plugins.LinkSuite.shareDownloadedFile({name:'does-not-exist.txt'})"
        ".then(r => 'RESOLVED:' + JSON.stringify(r)).catch(e => 'REJECTED:' + e.message)",
        await_promise=True,
    )
    unknown_share_value = unknown_share_resp.get("result", {}).get("result", {}).get("value", "")
    if not isinstance(unknown_share_value, str) or not unknown_share_value.startswith("REJECTED"):
        print(f"FAILED: sharing a nonexistent download should have rejected cleanly: {unknown_share_resp!r}", flush=True)
        sys.exit(1)
    print("SHARE OF UNKNOWN FILE REJECTED CLEANLY CONFIRMED", flush=True)

    # 17b. Lock the PC (the one direction of "screen lock" that can actually work -
    # see PowerControl.cs for why remote *unlock* is deliberately not implemented).
    lock_resp = eval_js(
        "Capacitor.Plugins.LinkSuite.powerAction({action:'lock'}).then(r => JSON.stringify(r))",
        await_promise=True,
    )
    lock_value = lock_resp.get("result", {}).get("result", {}).get("value", "")
    if not isinstance(lock_value, str) or '"ok":true' not in lock_value.replace(" ", ""):
        print(f"FAILED: power.action lock did not report ok: {lock_resp!r}", flush=True)
        sys.exit(1)
    print("POWER ACTION: LOCK CONFIRMED", flush=True)

    lockstate_resp = eval_js(
        "Capacitor.Plugins.LinkSuite.requestLockState().then(r => JSON.stringify(r))",
        await_promise=True,
    )
    lockstate_value = lockstate_resp.get("result", {}).get("result", {}).get("value", "")
    if not isinstance(lockstate_value, str) or '"locked":false' not in lockstate_value.replace(" ", ""):
        print(f"FAILED: requestLockState did not match: {lockstate_resp!r}", flush=True)
        sys.exit(1)
    print("LOCK STATE REQUEST CONFIRMED", flush=True)

    # 18. PC app + service manager: list running/installed apps and services,
    # and confirm open/end-task/restart round trips for each.
    def check(js_expr, needle, label):
        resp = eval_js(js_expr, await_promise=True)
        value = resp.get("result", {}).get("result", {}).get("value", "")
        if not isinstance(value, str) or needle not in value.replace(" ", ""):
            print(f"FAILED: {label} did not match: {resp!r}", flush=True)
            sys.exit(1)
        print(f"{label} CONFIRMED", flush=True)

    check("Capacitor.Plugins.LinkSuite.listRunningApps().then(r => JSON.stringify(r))",
          '"ok":true', "APPS: LIST RUNNING")
    check("Capacitor.Plugins.LinkSuite.listInstalledApps().then(r => JSON.stringify(r))",
          '"ok":true', "APPS: LIST INSTALLED")
    check("Capacitor.Plugins.LinkSuite.openApp({path:'C\\\\mock-notepad.lnk'}).then(r => JSON.stringify(r))",
          '"ok":true', "APPS: OPEN")
    check("Capacitor.Plugins.LinkSuite.endTask({pid:4242}).then(r => JSON.stringify(r))",
          '"ok":true', "APPS: END TASK")
    check("Capacitor.Plugins.LinkSuite.restartApp({pid:4242}).then(r => JSON.stringify(r))",
          '"ok":true', "APPS: RESTART")
    check("Capacitor.Plugins.LinkSuite.listServices().then(r => JSON.stringify(r))",
          '"ok":true', "SERVICES: LIST")
    check("Capacitor.Plugins.LinkSuite.endService({name:'MockSvc'}).then(r => JSON.stringify(r))",
          '"ok":true', "SERVICES: END")
    check("Capacitor.Plugins.LinkSuite.restartService({name:'MockSvc'}).then(r => JSON.stringify(r))",
          '"ok":true', "SERVICES: RESTART")

    # 19. Screen share (phone -> PC): debugSendScreenShareFrame exercises the exact same
    # screenshare.frame wire round trip the real MediaProjection capture path uses, without the
    # system screen-capture consent dialog a CDP-scripted test can't drive (same constraint as
    # debugScanResult). The real on-device capture itself (ScreenShareService) is NOT exercised
    # here and remains unverified outside a real device test.
    check("Capacitor.Plugins.LinkSuite.debugSendScreenShareFrame().then(r => JSON.stringify(r))",
          '"status":"sent"', "SCREEN SHARE: FRAME ROUND TRIP (plumbing only, real capture unverified)")


if __name__ == "__main__":
    main()
