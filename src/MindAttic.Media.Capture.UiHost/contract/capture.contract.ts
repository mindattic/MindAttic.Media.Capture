import { defineContract, t } from '@mindattic/electron-bridge/contract';

// The hand recorder's Bridge contract: every method, event and state path of MindAttic.Media.Capture.UiHost, described in
// docs/electron/contract.md. `npm run build` here writes Generated/, whose C# the UiHost implements and fills. Change this file
// first, then the host and that page.

const SECOND = 1_000;
/** Capture has to start (ffmpeg, the engine) or take one picture before these answer. */
const START = 60 * SECOND;
/** Saving a recording exports it first, which for a long one takes many minutes. */
const SAVE = 6 * 60 * 60 * SECOND;
/** Windows are asked for their icons one by one, a hung one for 100 ms. */
const WINDOWS = 15 * SECOND;
/** Everything else only changes state, saves the settings or starts a program. */
const QUICK = 10 * SECOND;

const none = t.object({}).named('NoParams');
const done = t.object({}).named('Done');

// ── shared ──
const video = t.enum(['losslessAndMp4', 'lossless', 'mp4', 'gif']).named('VideoFormatName');
const image = t.enum(['png', 'jpg', 'webP', 'bmp', 'rawBgra']).named('ImageFormatName');
const audio = t.enum(['none', 'app', 'appAndMic']).named('AudioModeName');
const kind = t.enum(['screenshot', 'recording']).named('CaptureKindName');
/** The engine's reason, in capture.failed and in an error's data as `captureError`. */
const captureError = t
  .enum(['invalidArgument', 'targetNotFound', 'ffmpegFailed', 'outputUnavailable', 'captureFailed'])
  .named('CaptureErrorName');

const bounds = t
  .object({ x: t.integer(), y: t.integer(), width: t.integer(), height: t.integer() })
  .named('BoundsSlice')
  .describe('A rectangle in physical pixels on the virtual desktop.');

const area = t
  .object({
    bounds,
    ratio: t.string().describe('The shape it keeps when resized: Free, 16:9, 9:16, 1:1, 4:3, 3:4, 4:5, 21:9 or 1:2.'),
    video,
    image,
  })
  .named('AreaSlice')
  .describe('An area of the screen and the files a capture of it writes.');

const target = t
  .object({
    kind: t.enum(['armed', 'screen', 'window', 'region', 'area']).named('TargetKindName'),
    screen: t.optional(t.integer()).describe('With kind screen: its index in capture.monitors.'),
    window: t.optional(t.string()).describe('With kind window: its id from targets.windows.'),
    region: t.optional(t.string()).describe("With kind region: the saved region's name."),
    area: t.optional(area).describe('With kind area.'),
  })
  .named('TargetParams')
  .describe('What to capture. Kind armed, what the hotkeys capture now, needs no other field; each other kind needs its own.');

const byTarget = t.object({ target }).named('CaptureParams');
const byWindow = t.object({ window: t.string() }).named('WindowParams');
const byName = t.object({ name: t.string() }).named('NameParams');
const byPath = t.object({ path: t.string().describe("The program's full .exe path.") }).named('PathParams');
const switchApp = t.object({ path: t.string(), on: t.boolean() }).named('AppSwitchParams');

const saved = t
  .object({
    files: t.array(t.string()).describe('The names of the files written, the main one first.'),
    seconds: t.number().describe('How long the recording is; 0 for a screenshot.'),
  })
  .named('SavedCapture');

// ── state ──
const recorder = t
  .object({
    state: t.enum(['idle', 'starting', 'recording', 'stopping']).named('RecorderStateName'),
    elapsedSeconds: t.integer().describe('0 when nothing is recorded.'),
    label: t.nullable(t.string()).describe('What is being recorded; null when nothing is.'),
    area: t.nullable(bounds).describe('The screen area being recorded, for a border around it; null when idle or recording a screen or window.'),
  })
  .named('RecorderSlice');

const hotkeys = t
  .object({
    keys: t.array(
      t
        .object({
          action: t.enum(['record', 'screenshot', 'recordFocused']).named('HotkeyName'),
          keys: t.string().describe('E.g. Ctrl+Alt+Shift+R; empty when it is off.'),
          problem: t.nullable(t.string()).describe("Why it isn't bound; null when it is, or is off."),
        })
        .named('HotkeySlice'),
    ),
    refusedSave: t.nullable(t.string()).describe('Why the last change saved in Vault was refused, the hotkeys listed staying in use; else null.'),
  })
  .named('HotkeysSlice');

const settings = t
  .object({
    defaultVideo: video,
    defaultImage: image,
    programAudio: audio,
    recordMindAtticApps: t.boolean(),
    mindAtticFolders: t.array(t.string()).describe('The folders whose programs recordMindAtticApps records on start.'),
  })
  .named('SettingsSlice')
  .describe("The settings the recorder's own menu shows. The rest are Vault's to show.");

const question = t
  .object({
    id: t.integer().describe('What capture.answerQuestion takes.'),
    name: t.string().describe('The program being recorded.'),
    seconds: t.integer().describe('How long it waits, from when it was asked, before the answer is Yes.'),
    /** Where the program's window is. */
    near: bounds,
  })
  .named('QuestionSlice')
  .describe('"Do you want to start recording?", asked while the recording already runs.');

export default defineContract({
  name: 'Capture',
  namespace: 'MindAttic.Media.Capture.UiHost.Contract',
  methods: {
    'capture.record': { params: byTarget, result: done, timeoutMs: START, description: 'Arms the target and records it. Answers once it records.' },
    'capture.recordFocused': { params: none, result: done, timeoutMs: START, description: 'Records the window in front, or the screen under the mouse with none. Arms nothing. Answers once it records.' },
    'capture.recordProgram': { params: byWindow, result: done, timeoutMs: START, description: "Record From: records the window's program with audio and follows it across windows and sizes. Answers once it records." },
    'capture.stop': { params: none, result: saved, timeoutMs: SAVE, description: 'Stops the recording and answers once its files are written.' },
    'capture.dispose': { params: none, result: done, timeoutMs: START, description: 'Stops the recording and saves nothing.' },
    'capture.screenshot': { params: byTarget, result: done, timeoutMs: START, description: 'Arms the target and takes a screenshot of it, recording or not. Answers once it is saved.' },
    'capture.arm': { params: byTarget, result: done, timeoutMs: QUICK, description: 'Makes the target what the hotkeys capture.' },
    'capture.answerQuestion': { params: t.object({ id: t.integer(), keep: t.boolean() }), result: done, timeoutMs: QUICK, description: 'Answers capture.question: keep the recording, or dispose of it.' },

    'targets.windows': {
      params: none,
      result: t.object({
        windows: t.array(
          t
            .object({
              id: t.string().describe('Names the window for as long as it is open.'),
              title: t.string(),
              process: t.string().describe("The process's name, without .exe."),
              pid: t.integer(),
              path: t.nullable(t.string()).describe("The exe's full path; null when Windows won't say."),
              icon: t.nullable(t.string()).describe('Its small icon, a PNG as a data URL.'),
              isProgram: t.boolean().describe("Its program's main window: the ones Record From lists."),
              canAdd: t.boolean().describe('Its program can be added to Record on Next Start: the ones Add Running App lists.'),
            })
            .named('WindowSlice'),
        ),
      }),
      timeoutMs: WINDOWS,
      description: 'The open windows that can be captured.',
    },
    'targets.nextArea': { params: none, result: t.object({ area: t.nullable(area) }), timeoutMs: QUICK, description: 'Where an area selection starts: the last area used, or null before the first.' },

    'regions.save': { params: t.object({ name: t.string(), area }), result: done, timeoutMs: QUICK, description: 'Saves the area under a name, replacing a region of that name.' },
    'regions.delete': { params: byName, result: done, timeoutMs: QUICK },

    'apps.add': { params: byPath, result: done, timeoutMs: QUICK, description: "Adds the program when it isn't listed yet and records its next start." },
    'apps.setNextStart': { params: switchApp, result: done, timeoutMs: QUICK },
    'apps.setEveryStart': { params: switchApp, result: done, timeoutMs: QUICK },
    'apps.remove': { params: byPath, result: done, timeoutMs: QUICK },
    'apps.setMindAttic': { params: t.object({ on: t.boolean() }), result: done, timeoutMs: QUICK, description: 'Whether every MindAttic app is recorded when it starts.' },

    'files.openLast': { params: none, result: done, timeoutMs: QUICK, description: 'Opens the last capture in its own program.' },
    'files.revealLast': { params: none, result: done, timeoutMs: QUICK, description: 'Shows the last capture selected in Explorer.' },
    'files.openCapturesFolder': { params: none, result: done, timeoutMs: QUICK },

    'settings.setProgramAudio': { params: t.object({ audio }), result: done, timeoutMs: QUICK, description: 'The audio recorded with a program.' },
    'settings.open': { params: none, result: done, timeoutMs: QUICK, description: "Opens the recorder's settings in MindAttic Vault." },

    'app.exit': { params: none, result: done, timeoutMs: SAVE, description: 'Saves any recording, lets go of the hotkeys, answers, then stops the host.' },
  },
  state: {
    'capture.recorder': recorder,
    'capture.armed': t.object({ label: t.string() }).named('ArmedSlice').describe('What the hotkeys capture.'),
    'capture.monitors': t.array(t.object({ index: t.integer(), primary: t.boolean(), bounds }).named('MonitorSlice').describe('Index 0 is "Screen 1".')),
    'capture.regions': t.array(t.object({ name: t.string(), area }).named('RegionSlice').describe('A saved region, known by its name.')),
    'capture.apps': t.array(
      t
        .object({ path: t.string(), name: t.string(), nextStart: t.boolean(), everyStart: t.boolean() })
        .named('AppSlice')
        .describe("A program recorded when it starts, known by its exe's path."),
    ),
    'capture.hotkeys': hotkeys,
    'capture.lastCapture': t.nullable(
      t.object({ fileName: t.string() }).named('LastCaptureSlice').describe('The last file saved; null with none, or once it is gone.'),
    ),
    'capture.settings': settings,
    'capture.question': t.nullable(question),
  },
  events: {
    notify: t
      .object({
        title: t.string(),
        text: t.string(),
        level: t.enum(['info', 'warning', 'error']).named('NotifyLevelName'),
        clickOpens: t.nullable(t.string()).describe('The full path of the file (shown selected in Explorer) or folder a click opens; null when a click does nothing.'),
      })
      .named('NotifyEvent'),
    'capture.finished': t.object({ kind, saved }).named('CaptureFinishedEvent'),
    'capture.failed': t
      .object({ kind, message: t.string(), captureError: t.nullable(captureError).describe('Null when the engine gave only a message.') })
      .named('CaptureFailedEvent'),
  },
});
