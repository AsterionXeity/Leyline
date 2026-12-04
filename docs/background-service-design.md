# Leyline Audio Service: design proposal

Status: **approved and built** (branch `redesign-setup-wizard`, not yet tested on a machine with the service installed). See "As built" at the end for where it differs from the proposal.

## Goal

Keep Leyline's virtual sound card ("Leyline Virtual Audio") and its 8 devices plugged in whether or not the Leyline
window is running. The app becomes a client: it turns devices on and off, reconnects the card, and reads status.

What this fixes:

- The devices no longer disappear when Leyline closes or crashes, so Windows doesn't move apps to another device.
- Opening Leyline no longer re-plugs the card. The slow start, with Windows often missing **System** on the first try
  and the automatic reconnects, then happens only once per boot (or on an explicit Reconnect), not at every app start.

## Overview

```
                 ┌─────────────────── LeylineAudio service (session 0) ───────────────────┐
 Windows USB ◄──►│ usbip-win2 attach ◄─► UsbIpServer :3240 ◄─► UsbAudioDevice              │
 audio driver    │                        (IsoScheduler, Highest)       │                 │
                 │                                                      ▼                 │
                 │       Control pipe  \\.\pipe\Leyline.Audio    Shared cable rings       │
                 └──────────────┬──────────────────────────────── Global\Leyline.Cables ─┘
                                │ JSON lines                           │ memory-mapped
                 ┌──────────────▼──────────────────────────────────────▼─────────────────┐
                 │ Leyline.exe: CableServiceClient          CableReader / CableOutput     │
                 └────────────────────────────────────────────────────────────────────────┘
```

## 1. Where the audio buffers live

The 8 cable rings move into one **named shared-memory section**, `Global\Leyline.Cables`, created by the service.
The app maps the same memory. Audio never goes through a pipe or socket between the processes; each side reads and
writes the ring directly, as `CableReader`/`CableOutput` do today.

Layout: a header (version, sample rate, cable count, service heartbeat, app heartbeat), then per cable a 64-byte
aligned control block and a 1 s ring of 16-bit stereo frames (the same 192 KB as today; 8 cables ≈ 1.6 MB).

Control block per cable: `WriteIndex`, `ReadIndex` (each on its own cache line), `ResetGeneration`, `LagMs`,
`Underruns`, `Stretched`, `Squeezed`, `Enabled`.

**Lock-free, single producer and single consumer.** Today `VirtualCable` uses a `lock`, which cannot span two
processes without a kernel mutex (a mutex would add a wait that could cause clicks). Each ring has exactly one writer
and one reader, so it needs no lock:

| Cable kind | Producer (writes `WriteIndex`) | Consumer (writes `ReadIndex`) |
|---|---|---|
| Render (System, Game, Browser, Music, Voice Chat) | service: USB OUT packets | app: `CableReader` |
| Capture (Stream Mix, Microphone, Discord Record) | app: `CableOutput` | service: USB IN packets |

The producer copies the samples first, then publishes `WriteIndex` with `Volatile.Write`. The consumer reads it with
`Volatile.Read`. Everything in today's `VirtualCable.Read`, the priming, lag, drift stretch/squeeze and underrun
growth, stays on the consumer side, so the audio behaves the same. Two places change, because the producer touches
`_read` today:

- **Backlog drop** (producer ran far ahead of a stalled consumer): the consumer detects it (`write - read > ring/2`)
  and jumps forward, instead of the producer moving `_read`.
- **`ResetConsumer`** (USB `SET_INTERFACE`): the service bumps `ResetGeneration`; the consumer sees the change on its
  next read and re-primes. For Capture cables the service is the consumer and resets directly.

**No added latency or stalls.** `CableReader` and `CableOutput` already poll on their own 2 ms clock, so shared
memory adds no signalling and no wake-up delay. A read or write is a memory copy, as it is today. The USB/IP session
thread and `IsoScheduler` keep `ThreadPriority.Highest`. In addition, the service:

- runs at `HIGH_PRIORITY_CLASS`;
- registers the iso and session threads with MMCSS ("Pro Audio", `AvSetMmThreadCharacteristics`);
- calls `timeBeginPeriod(1)` as today.

A process with no windows is not affected by the Windows 11 rule that ignores timer resolution for hidden windows.
The app side is unchanged.

**One class for both cases.** `VirtualCable` becomes a view over one ring in a mapped section. If the service is
missing (a dev build run without installing), the app maps a private, unnamed section and runs `VirtualAudioHost`
in-process exactly as today. That is the only fallback, and it uses the same code.

## 2. Commands and status

A **named pipe**, `\\.\pipe\Leyline.Audio`, carries one JSON object per line. The service accepts several clients:
the app, plus an installer or diagnostic tool.

Requests (each carries an `id`; the reply echoes it):

| Command | Effect |
|---|---|
| `status` | Full snapshot (below). |
| `subscribe` | Pushes a snapshot whenever stage, endpoints or enabled state change, plus new log lines. Replaces the app's 1 s polling and `EndpointsChanged`. |
| `plug` / `unplug` | Attach or detach the card (`Host.Start` / `Host.Stop`). |
| `reconnect` | Unplug, then plug. |
| `setEnabled {cable, enabled}` | Turn one device on or off (see below). |
| `renameCable {cable, name}` | Only if cable names become editable; today they are fixed. |

Status snapshot: `stage`, `busy`, `stageSince`, `attached`, `usbipPort`, `usbipInstalled`, `appConnected`, per
cable `{ name, direction, enabled, endpointId, state: ready | waiting | missing | off, underruns, lagMs }`, and
`recent` (the last 30 log lines).

**Per-device on and off.** The USB descriptors stay fixed: changing them means a re-plug, a new device revision, and
Windows re-learning the names. Instead the service hides or shows the cable's Windows endpoint with
`IPolicyConfig::SetEndpointVisibility`, the same call as **Disable** in the Sound control panel. It takes effect at
once and touches only that one device. The service stores the choice in
`%ProgramData%\Leyline\service.json` and applies it again after each plug-in. Turning a device off does not stop the
USB stream underneath; the ring simply carries silence.

**Endpoint naming.** `EndpointNames.Apply` and `FindEndpoints` move to the service, which reports the endpoint IDs.
Choosing the **default** device (`EndpointNames.SetDefault`) is a per-user setting, so it stays in the app.

**App changes.** `LeylineCableService.Host` becomes an `ICableHost` with two implementations:

- `ServiceCableHost`: pipe client plus the mapped rings.
- `InProcessCableHost`: today's `VirtualAudioHost`.

Both expose what callers use today: `Stage`, `IsBusy`, `StageSince`, `IsReady`, `MissingCables`, `Recent`,
`EndpointId`, `Cables`, `EndpointsChanged`, `Start`, `Stop`, plus new `Reconnect` and `SetEnabled`.

- `App.xaml.cs` connects to the service, falling back to in-process.
- `MainViewModel.Dispose` **no longer unplugs** when the service is in use; it only closes the pipe.
- `ShowStatusPopup` reads the snapshot. It gains a per-device on/off toggle and a line showing whether the service is
  running.

## 3. Service account and permissions

- **Name:** `LeylineAudio`, display name "Leyline Audio", start type **Automatic**, depends on `AudioSrv`.
- **Account:** `NT AUTHORITY\LocalService`. Leyline today does all of this unelevated, so no admin rights are
  needed:
  - binding 127.0.0.1:3240;
  - running `usbip.exe attach/detach`;
  - renaming and hiding endpoints through `IPolicyConfig`.

  `SeCreateGlobalPrivilege`, needed for the `Global\` section, is granted to services. **Fallback:** if testing shows
  usbip-win2 refuses attach from LocalService, use `LocalSystem` with the same service code.
- **Shared section DACL:** full control for the service SID (`NT SERVICE\LeylineAudio`) and SYSTEM; read/write for
  `INTERACTIVE` (the logged-in user running Leyline). No access for network logons.
- **Pipe DACL:** the same as the section. Remote clients are refused with `PIPE_REJECT_REMOTE_CLIENTS`.
- **Recovery:** restart after 2 s on the first and second failure (`sc failure`). A crash then costs one re-plug,
  not lost devices until the next app start.
- **Log:** the service writes `%ProgramData%\Leyline\service.log` (LocalService cannot see the user's `%APPDATA%`).
  The app shows its recent lines through `status.recent`, and `driver.log` keeps the app's own lines.
- **Hosting:** the service registers with Windows through a small `StartServiceCtrlDispatcher` / `RegisterServiceCtrlHandlerEx`
  P/Invoke shim (about 100 lines). `Microsoft.Extensions.Hosting.WindowsServices` would be the usual choice, but it
  is not in the local NuGet cache and would be a new download. If you'd rather use the package, say so.
  `Leyline.Service.exe --console` runs the same code in a console window for debugging.

## 4. Projects

- `src/Leyline.Audio.Core/` (new class library, net10.0-windows, x64, NAudio 2.2.1 already in the cache):
  - `VirtualAudio/*` except `CableStreams.cs`;
  - the shared ring (`SharedCableSection`);
  - the pipe protocol records.

  Both the app and the service reference it.
- `src/Leyline.Service/` (new exe): the service shim, the pipe server, `service.json`, priority and MMCSS setup.
- `src/Leyline/`: `CableStreams.cs` stays here; `ServiceCableHost` and the client are added.
- The `Leyline.csproj` build publishes the service into the app's output folder (`{app}\Leyline.Service.exe`), so
  `dotnet build src/Leyline/Leyline.csproj` builds both.

## 5. Installer (`installer/Leyline.iss`)

- **Before copying files** (`PrepareToInstall`): `sc stop LeylineAudio` and wait for it to stop, so an upgrade can
  replace the locked exe. `CloseApplications=force` does not stop services.
- **[Run], after `--setup-audio`** (usbip-win2 must exist first):
  - `sc create LeylineAudio binPath= "{app}\Leyline.Service.exe" start= auto obj= "NT AUTHORITY\LocalService" depend= AudioSrv DisplayName= "Leyline Audio"`, or `sc config` with the same settings when the service already exists (upgrade);
  - `sc description`, `sc failure`, `sc sidtype LeylineAudio unrestricted`;
  - `sc start LeylineAudio`.
- **[UninstallRun]:** `sc stop LeylineAudio`, then `sc delete LeylineAudio`. Stopping unplugs the card, so the devices
  disappear with the uninstall.
- **Comment update:** the line saying the sound card "disappears with Leyline" changes to say it stays plugged in
  while the service runs.
- **Dev machine:** installing the service needs one elevated command (gsudo). I'll state what it does before running
  it.

## 6. When the app isn't running

- **The card stays plugged in.** All 8 devices remain in Windows, so apps routed to Leyline keep their device and
  Windows doesn't switch the default away.
- **Render cables (System, Game, ...):** apps play into them normally. With no app consuming them, the service drops
  the audio, so those apps are **silent** until Leyline opens. This is the main trade-off.
- **Capture cables (Stream Mix, Microphone, Discord Record):** they record silence, so OBS or Discord keep their
  device rather than erroring.
- **Detecting the app:** the service watches the app heartbeat in the section header. With no app, it skips the
  consumer work and reports `appConnected: false`.
- **When the app opens:** it maps the section, primes, and audio flows within about 15 ms. No re-plug, no waiting for
  Windows.
- **Possible later option, not in this build:** "When Leyline is closed, play System to my default speakers". The
  service would pass System through to a WASAPI output so desktop sound doesn't go quiet. This is harder from session
  0 and per-user, so it needs a separate decision.

Leyline's own "start with Windows" entry stays as it is, and still matters because mixing happens in the app.

## Risks to check during implementation

1. Whether usbip-win2's `attach` works from LocalService. If not, switch to LocalSystem (one `sc config` line).
2. Whether `IPolicyConfig` (rename and visibility) works from session 0. If not, the app does the renaming and
   visibility over the same endpoint IDs, and the service keeps everything else.
3. Click testing: compare `gaps in the last 5 s` lines in the log before and after, under the same load.

## As built

- **One exe, not two projects.** The service is `Leyline.exe --service`, with a custom `Program.Main`
  (`src/Leyline/Program.cs`) that branches before any WinUI start-up. This avoids shipping a second .NET program
  alongside the self-contained app. Code: `src/Leyline/Service/` (`LeylineAudioService`, `ServiceCableHost`,
  `ServiceProtocol`) and `src/Leyline/VirtualAudio/` (`CableSection`, `ICableHost`, the reworked `VirtualCable`).
- **Command-line switches:**
  - `--service-console`: runs the service in a console window, for debugging.
  - `--install-service` / `--uninstall-service`: register and remove the service through `sc.exe`. The installer
    runs them elevated.
- **Data folder:** `--install-service` gives LocalService modify access to `%ProgramData%\Leyline` and Users read
  access. That folder holds the service's log, `service.log`, and its device switches, `devices.json`. When Leyline
  runs the card itself, the switches are in `%APPDATA%\Leyline\devices.json`.
- **Choosing the host:** the app uses the service when it is registered
  (`HKLM\SYSTEM\CurrentControlSet\Services\LeylineAudio`), and otherwise runs the card itself as before.
- **On each connect** the app sends `subscribe` and `plug` (plug does nothing when the card is already in).

## Test results (2026-12-04, installed with Leyline-Setup.exe)

- **Setup:** stops the service before copying files, then points it at `C:\Program Files\Leyline\Leyline.exe`
  (LocalService) and starts it.
- **usbip-win2 from LocalService:** attach and detach work. Naming and status from session 0 work too.
- **App and service:** the app joins `Global\Leyline.Cables` and talks over the pipe. The service sees the app's
  heartbeat. All 8 devices came up on the first try after the reinstall.
- **Pipe deadlock, fixed:** the first build used pipes with no buffer, plus a client opened in synchronous mode. The
  service waited for the app to read its reply while the app waited for the service to read its next command. Now:
  - the server has 64 KB buffers and keeps reading while a reply is pending;
  - the client is overlapped and sends from its own thread.
- **Showing or hiding an endpoint is slow:** `IPolicyConfig.SetEndpointVisibility` takes 16-29 s on this device,
  from the service and from a normal user process alike. So it runs on a background worker, one device at a time.
  - Status shows the new switch at once, and the device shows "Waiting" while it's being turned back on.
  - Neither commands nor device setup wait for it. The first build did both: the command lock was held, and setup
    stalled at "0 of 8".
- **Leyline crashes:** the app crashed during testing with a WinUI fail-fast (`0xc000027b` in
  `Microsoft.UI.Xaml.dll`, `8000ffff`). WER reports put it in the same crash bucket as crashes at 05:00 and 05:02,
  before this work existed, so it's an existing app bug and needs its own investigation. The service kept all
  devices up while Leyline was down.
