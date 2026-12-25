---
layer: reference
status: living
ticket: M.CAPT-T334
---
# MindAttic Capture: UiHost contract

Every method `MindAttic.Media.Capture.UiHost` answers, the events it sends and the state it publishes: all that
`capture-tray.exe` does, for the Electron app. The source of truth is
`src/MindAttic.Media.Capture.UiHost/contract/capture.contract.ts`. After changing it, run `npm install` (once) and
`npm run build` in that folder, which writes the C# in `Generated/`, then update the host and this page. The wire protocol
(envelope, hello, state, resume, close codes) is the kit's: `MindAttic.Components/docs/electron/PROTOCOL.md`.

## Connecting

JSON-RPC 2.0 over a WebSocket on `127.0.0.1`, found through
`%LOCALAPPDATA%\MindAttic\MindAttic.Media.Capture\uihost.json`. Only a session that proved the launch token may call anything;
every other gets `1006` (forbidden).

The host and `capture-tray.exe` never run together: whichever starts second exits (the host with code 2).

## Methods

`{}` as a result means it worked. **Timeout** is the contract's own, which a typed client applies.

### Capturing

| Method | Params | Result | Timeout | Does |
|---|---|---|---|---|
| `capture.record` | `{ target }` | `{}` | 60 s | arms the target and records it; answers once it records |
| `capture.recordFocused` | `{}` | `{}` | 60 s | records the window in front, or the screen under the mouse with none; arms nothing |
| `capture.recordProgram` | `{ window }` | `{}` | 60 s | Record From: records the window's program with audio and follows it to new windows and sizes; arms nothing |
| `capture.stop` | `{}` | `SavedCapture` | 6 h | stops the recording and answers once its files are written |
| `capture.dispose` | `{}` | `{}` | 60 s | stops the recording and saves nothing |
| `capture.screenshot` | `{ target }` | `{}` | 60 s | arms the target and takes a screenshot of it, recording or not; answers once it is saved |
| `capture.arm` | `{ target }` | `{}` | 10 s | makes the target what the hotkeys capture |
| `capture.answerQuestion` | `{ id, keep }` | `{}` | 10 s | answers `capture.question`: keep the recording, or dispose of it |

`target` is `{ kind, screen?, window?, region?, area? }`. Each kind but `armed` needs the field of its name:

| `kind` | Field | Captures |
|---|---|---|
| `armed` | | what the hotkeys capture now |
| `screen` | `screen`: an `index` from `capture.monitors` | that monitor |
| `window` | `window`: an `id` from `targets.windows` | that window |
| `region` | `region`: a name from `capture.regions`, in any case | that saved region |
| `area` | `area`: an `Area` | that part of the desktop |

`Area`: `{ bounds: { x, y, width, height }, ratio, video, image }`. `bounds` is in physical pixels on the virtual desktop, 16 to
16384 wide and high. `ratio` is `Free`, `16:9`, `9:16`, `1:1`, `4:3`, `3:4`, `4:5`, `21:9` or `1:2`. `video` is
`losslessAndMp4`, `lossless`, `mp4` or `gif`. `image` is `png`, `jpg`, `webP`, `bmp` or `rawBgra`.

`SavedCapture`: `{ files, seconds }`: the names of the files written, the main one first, and the recording's length. A program
recorded in several parts answers with its last part; `capture.finished` came for each, and `capture.lastCapture` then
names the MP4 joined from them.

### Targets

| Method | Params | Result | Timeout | Does |
|---|---|---|---|---|
| `targets.windows` | `{}` | `{ windows: Window[] }` | 15 s | lists the open windows that can be captured |
| `targets.nextArea` | `{}` | `{ area: Area \| null }` | 10 s | where an area selection starts: the last area used, null before the first |

`Window`: `{ id, title, process, pid, path, icon, isProgram, canAdd }`. `id` names the window for as long as it is open. `path` is
the exe's full path, or null when Windows won't say. `icon` is a PNG as a data URL, or null. `isProgram` marks each program's
main window, the ones Record From lists; `canAdd` the ones Add Running App lists. The Electron app's own windows are in
the list: leave them out by `pid`.

Picking an area is the client's to draw. Before `capture.record` or `capture.screenshot`, give the overlay time to leave the
screen (the tray waits 150 ms).

### Saved regions and Record on Next Start

| Method | Params | Result | Does |
|---|---|---|---|
| `regions.save` | `{ name, area }` | `{}` | saves the area under a name (1 to 100 characters), replacing a region of that name in any case |
| `regions.delete` | `{ name }` | `{}` | deletes it; ask first, as the tray does |
| `apps.add` | `{ path }` | `{}` | adds the program when it isn't listed yet and records its next start |
| `apps.setNextStart` | `{ path, on }` | `{}` | whether its next start is recorded |
| `apps.setEveryStart` | `{ path, on }` | `{}` | whether every start is recorded |
| `apps.remove` | `{ path }` | `{}` | takes it off the list |
| `apps.setMindAttic` | `{ on }` | `{}` | whether every MindAttic app is recorded when it starts |

All time out after 10 s. For `apps.add`, `path` is an existing `.exe`, in full and on a drive: a `\\server` path is refused. The
others take a `path` from `capture.apps`.

### Files, settings and exit

| Method | Params | Result | Timeout | Does |
|---|---|---|---|---|
| `files.openLast` | `{}` | `{}` | 10 s | opens the last capture in its own program |
| `files.revealLast` | `{}` | `{}` | 10 s | shows the last capture selected in Explorer |
| `files.openCapturesFolder` | `{}` | `{}` | 10 s | opens the folder captures go to |
| `settings.setProgramAudio` | `{ audio }` | `{}` | 10 s | audio recorded with a program: `none`, `app` or `appAndMic` |
| `settings.open` | `{}` | `{}` | 10 s | opens the recorder's settings in MindAttic Vault |
| `app.exit` | `{}` | `{}` | 6 h | saves any recording, one still starting included, lets go of the hotkeys, answers, then stops the host |

The host stops after `app.exit` even when saving failed (`capture.failed` says why). While it saves, every other method
answers `1001`.

## Errors

`message` is plain English, to show as it is; the engine's own message (`CaptureException`) is passed through unchanged.

| Code | Name | When |
|---|---|---|
| -32602 | invalidParams | a value is missing, malformed or out of range; `data.fields` names it |
| 1001 | hostUnavailable | the recorder is exiting |
| 1002 | notFound | no such screen, window, region, app, program or question; no last capture, or its file is gone; or the engine found no target |
| 1004 | refused | nothing is being recorded; the capture failed; MindAttic Vault isn't installed; the settings couldn't be saved; or Windows couldn't open a file |
| 1005 | busy | a recording already runs, or the one to stop is still starting or being saved |
| 1006 | forbidden | the session didn't prove the launch token |

When a capture failed, `data` is `{ captureError }`: `invalidArgument`, `targetNotFound` (code 1002), `ffmpegFailed`,
`outputUnavailable`, `captureFailed`, or null when the engine gave only a message.

**Timeouts and cancelling.** Neither undoes anything: the host carries on, so a start or an export is never cut off. What came of
it arrives as events and state.

**Shown once.** A failed capture, and `settings.open` without Vault, also send `notify`, which reports hotkey presses too. Show the
`notify`, not the call's error as well. The other errors send no event.

## Events

Sent to every connected client, and not again after a reconnect. For a capture, `notify` comes first.

| Event | Payload | When |
|---|---|---|
| `notify` | `{ title, text, level, clickOpens }` | every balloon the tray shows. `level` is `info`, `warning` or `error`. `clickOpens` is the full path of the file (show it selected in Explorer) or folder a click opens, or null |
| `capture.finished` | `{ kind, saved: SavedCapture }` | a `recording` or `screenshot` was saved, however it was started |
| `capture.failed` | `{ kind, message, captureError }` | a recording didn't start or wasn't saved, or a screenshot wasn't taken; `captureError` as under Errors |

## State

| Path | Value |
|---|---|
| `capture.recorder` | `{ state, elapsedSeconds, label, area }`; `state` is `idle`, `starting`, `recording` or `stopping`; `area` is the bounds to draw a border around, or null |
| `capture.armed` | `{ label }`: what the hotkeys capture |
| `capture.monitors` | `{ index, primary, bounds }[]`; index 0 is "Screen 1" |
| `capture.regions` | `{ name, area: Area }[]` |
| `capture.apps` | `{ path, name, nextStart, everyStart }[]` |
| `capture.hotkeys` | `{ keys: { action, keys, problem }[], refusedSave }`; `action` is `record`, `screenshot` or `recordFocused` |
| `capture.lastCapture` | `{ fileName }`, or null with none or once the file is gone |
| `capture.settings` | `{ defaultVideo, defaultImage, programAudio, recordMindAtticApps, mindAtticFolders }` |
| `capture.question` | `{ id, name, seconds, near }`, or null: "Do you want to start recording?", asked while it already records. Unanswered after `seconds`, it is kept |

## Tray actions

| Tray | Method |
|---|---|
| Record (armed), its Screenshot, Record Screen, Record App, Screenshot submenu | `capture.record`, `capture.screenshot` |
| Stop Recording, a left-click while recording | `capture.stop` |
| Dispose Recording | `capture.dispose` |
| Record From | `capture.recordProgram` |
| Record Area..., Screenshot Area..., Adjust... | `targets.nextArea` (Adjust starts from the region's `area`), then `capture.record`, `capture.screenshot`, `capture.arm` or `regions.save` |
| Saved Regions: Record, Screenshot, Arm for Hotkeys, Delete | `capture.record`, `capture.screenshot`, `capture.arm`, `regions.delete` |
| Record on Next Start | `apps.*` |
| "Do you want to start recording?" | `capture.answerQuestion` |
| Open Last Capture, Show Last Capture in Folder, Open Captures Folder | `files.*` |
| Audio | `settings.setProgramAudio` |
| Hotkeys, Settings... | `settings.open` |
| Exit | `app.exit` |

The hotkeys themselves need no client: the host owns them. `capture.recordFocused` is the focused-window hotkey as a method.
