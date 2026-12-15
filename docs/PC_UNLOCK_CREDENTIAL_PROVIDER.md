# Building the LinkSuite Credential Provider (task #27 implementation notes)

This is the build guide for the one piece of PC-unlock that had to be deliberately left out of the
code in this repo: the actual Windows Credential Provider COM component that puts "Unlock with
LinkSuite" on the lock screen.

## Why this piece isn't hand-rolled C# in this repo

Everything else in this feature (`windows-service/LinkSuite.Service/Platform/PcUnlock.cs`, the
phone's Keystore/BiometricPrompt code in `LinkSuitePlugin.kt`, the tray menu credential capture) is
ordinary application code I could write and carefully check here. A Credential Provider is
different: it's a raw COM component (`ICredentialProvider`/`ICredentialProviderCredential`) loaded
directly by Winlogon, identified by exact interface GUIDs defined in Microsoft's `credentialprovider.h`.
Those GUIDs have to be copied byte-for-byte correct - a wrong one doesn't throw a clear error, it just
makes Windows silently fail to load the provider (or, worse, load something that behaves unpredictably
on the one screen in the whole OS you can't easily recover from). I don't have a Windows SDK header to
copy those GUIDs from in this environment, and guessing at them is exactly the kind of fabrication this
project has a standing rule against. So rather than hand-write unverifiable COM interop, build this on
top of Microsoft's own sample, which already has the GUIDs right.

## Steps

1. **Get Microsoft's sample.** Install the Windows SDK (or Visual Studio with the "Desktop development
   with C++" workload) and pull the `CredentialProvider` sample from the
   [Windows classic samples repo](https://github.com/microsoft/Windows-classic-samples) - look under
   `Samples/Win7Samples/winui/shell/credentialproviders/`. The `SampleCredentialProvider` one (plain
   username/password tile) is the right starting point, not the smart-card or filter samples.
2. **Rename and re-GUID it.** Copy the sample into a new project, e.g.
   `windows-service/LinkSuite.CredentialProvider/`. Generate a **fresh CLSID** with `guidgen.exe` or
   `New-Guid` in PowerShell for your provider (never reuse the sample's own CLSID) and update it
   everywhere the sample references its own CLSID (the `.rgs`/registration code and the class factory).
3. **Replace the credential-check logic**, not the COM plumbing. The sample's
   `CSampleCredential::GetSerialization()` is where it decides whether to accept what the user typed
   and hands back a serialized credential to Winlogon. Replace that decision with a synchronous call
   to the named pipe `LinkSuitePcUnlock` that `PcUnlockService` (already implemented in
   `LinkSuite.Service`) is listening on:
   - Connect to `\\.\pipe\LinkSuitePcUnlock` (a few seconds of retry if the per-user tray app hasn't
     finished starting yet is reasonable - see the scope note below).
   - Write one line: `{"cmd":"unlock"}`.
   - Read one line back. It's one of:
     - `{"ok":true,"domain":"...","username":"...","password":"..."}` - fill the standard
       `KERB_INTERACTIVE_LOGON` structure with these three fields (the sample's existing
       username/password path already builds this; just source the values from the pipe response
       instead of from the tile's text fields) and return `CPGSR_RETURN_CREDENTIAL_FINISHED`.
     - `{"ok":false,"error":"..."}` - show `error` as the credential's status text (the sample already
       has a status-text field) and return `CPGSR_NO_CREDENTIAL_FINISHED`.
   - The tile itself needs barely any UI: a single "Unlock with LinkSuite" submit button is enough -
     all of the actual proving-it's-you work already happened on the phone and in `PcUnlockService`
     before this call returns. Don't add a password field to this tile; it has nothing to collect.
4. **Register it.** `regsvr32 LinkSuite.CredentialProvider.dll`, plus a `.reg` file (the sample
   includes a template for this) that adds your new CLSID under
   `HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Authentication\Credential Providers\{your-GUID}`.
5. **Code-sign the DLL.** An unsigned Credential Provider will often simply not load, silently,
   depending on the machine's policy - this isn't optional the way it might be for an ordinary app.

## Scope note carried over from PC_UNLOCK_RESEARCH.md

`LinkSuite.Service` today is a per-user tray app (autostart via the Run key), not a SCM-managed
Windows Service - it's only running once the user has logged in at least once, so this unlocks a
*locked* screen, not a screen at first boot before any login. Making "unlock after a cold restart"
work too means first converting `LinkSuite.Service` into a real Windows Service that starts at boot
under LocalSystem - a separate, larger change not attempted here. If the named pipe simply isn't
there yet when the Credential Provider tries to connect (because the user hasn't logged in once since
boot), that should read as "LinkSuite isn't running yet" on the tile, not a crash - build the pipe
client with that in mind (connect with a short timeout, fail the tile cleanly if it can't connect).

## Testing

Per the project's standing caution: build and register this only on a disposable VM you can snapshot
and roll back, never a primary machine on the first try, and keep a normal password/PIN login
available (Credential Providers are additive - Windows still shows the normal password tile
alongside yours unless you explicitly exclude it, so you're never locked out by this alone as long as
you haven't also disabled other sign-in options).
