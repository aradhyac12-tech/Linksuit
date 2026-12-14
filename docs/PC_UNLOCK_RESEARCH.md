# PC unlock via phone — research notes (task #27 / #40)

Question: how do existing Windows+Android app pairs unlock a locked/just-restarted PC using the
phone (ideally with the phone's own biometrics), and what's the best way for LinkSuite to do it?

## How the existing tools actually do it

Every real-world tool that does this — not just locks the PC when you walk away, but actually
**unlocks** a PC sitting at the Windows lock screen — uses the same two-piece architecture:

1. **A custom Windows Credential Provider** (a COM component that plugs into Winlogon itself).
   This is the only supported hook Windows gives a third party to put a *new way to unlock* on the
   lock screen next to "Enter PIN". There is no API to "just unlock Windows" from a running
   background service/app — the lock screen runs on Winlogon's own secure desktop, which a normal
   process (including LinkSuite's own background service) cannot draw on or send input to. This
   matches exactly what I'd already found when scoping task #27.
2. **A companion phone app** that proves "this is really the owner's phone, right now" and hands
   that proof to the Credential Provider, which then tells Windows it's OK to log the session in.

Specific examples, and how their second piece proves identity:

- **Samsung Flow** (`betanews.com` writeup): pairs phone↔PC over Bluetooth, phone app has you
  re-enter your Windows PIN *once* during setup (so the Credential Provider can store/replay it),
  then later unlocks are just "is my paired phone nearby over Bluetooth" + a tap to confirm on the
  phone. Weakness: the PIN/password is stored (encrypted) on the PC somewhere, reinserted on
  unlock — the earlier "insecure password-storage shortcut" I flagged to you.
- **Rohos Logon Key**: same Credential-Provider-plus-companion-app shape, but uses either
  Bluetooth proximity or a rotating OTP code generated in its phone app (no stored password -
  the Credential Provider verifies the OTP against a shared secret instead). This is the safer
  pattern of the two: nothing reusable is ever stored on the PC.
- **Microsoft's own Windows Hello "Companion Device Framework"** (official, but marked deprecated
  since Windows 10 2004+ and not recommended for new work per Microsoft's own docs): formalizes
  this exact shape — companion app registers a device key + auth key with the PC once, and every
  unlock after that is a challenge/response using those keys, never a replayed password. This is
  the *architecturally correct* version of what Samsung Flow and Rohos both approximate.
- **Windows' own built-in "Dynamic Lock"**: Bluetooth-proximity **lock only** (locks the PC when
  your paired phone's signal drops below a threshold) — it deliberately does not do unlock at all,
  which tells you Microsoft considers proximity-only unlock (no explicit user action on the phone)
  too weak to ship as a default feature.

## What this means for LinkSuite

The Credential Provider is unavoidable — every real tool needs one, there's no shortcut. The part
LinkSuite can do *better* than Bluetooth-based tools: it already has a paired, pinned-certificate
TLS channel between the phone and the PC's own LinkSuite.Service (LAN or relay), which is a
stronger identity proof than "a Bluetooth MAC address is nearby." The recommended design:

1. **Setup (once, while the PC is unlocked and the phone is already paired as it is today):**
   the Credential Provider generates a random unlock secret, stores it encrypted (DPAPI,
   machine-scoped) on the PC, and sends it to the phone once over the existing pinned-TLS
   connection. The phone stores it in Android Keystore, gated behind the phone's own biometric
   prompt (`BiometricPrompt` + a Keystore key that requires `setUserAuthenticationRequired(true)`)
   — so the secret on the phone can't be extracted even with the phone unlocked, only actually
   *used* right after a fingerprint/face check.
2. **Unlock flow:** the Credential Provider can't reach the network itself in a sane/small way
   (COM components in Winlogon run in a very restricted session), so the already-running
   LinkSuite.Service (a normal Windows service, which *can* freely do networking) sits between
   them: when the Credential Provider sees "LinkSuite unlock" tile tapped on the lock screen, it
   signals the service (via a local named pipe, the one place a Winlogon-session component and a
   normal-session service can safely talk), the service asks the phone (over the existing paired
   connection) to prove the secret, the phone prompts biometrics, signs a fresh challenge with the
   Keystore-held secret, sends it back, the service verifies it and tells the Credential Provider
   "yes," and *only then* does the Credential Provider supply Windows with the stored Windows
   password/PIN it's been holding (DPAPI-encrypted, same as Samsung Flow does, but now gated behind
   a live biometric challenge instead of mere proximity).
3. This is strictly better than Samsung Flow (real biometric gate, not just Bluetooth proximity)
   and strictly simpler to build correctly than the full Windows Hello Companion Device Framework
   (which Microsoft itself has deprecated and doesn't want new integrations against).

## Why this is still its own project, not a quick add-on

- The Credential Provider is a COM component registered in `HKLM\...\Credential Providers`, loaded
  by Winlogon at the lock screen - a bug in it can make the lock screen unusable (recovery: Safe
  Mode, or booting with another admin account to unregister it).
- It cannot be exercised by this project's existing CI (no real Windows lock screen, no LogonUI, no
  code-signing certificate in this sandbox) - it has to be hand-tested on a real PC, ideally a VM
  snapshot you can roll back, never the primary daily-driver PC on the first try.
- It needs its own small IPC protocol between three different Windows security contexts (the
  Winlogon-hosted Credential Provider, the normal-session LinkSuite.Service, and the phone over the
  existing paired connection) that doesn't exist in the codebase yet.

Given that, this stays its own follow-up unit of work (task #27) rather than something folded into
this batch - happy to start on it next, built exactly to this design, as long as it's understood
the first real test has to be on a VM/non-critical machine with a recovery login ready, per the
caution already flagged earlier in this project.
