import { createNodeHost } from "@mindattic/electron-bridge/node";
import { createApp, type MindAtticApp } from "@mindattic/electron-main";
import { app } from "electron";
import { UIHOST_STATUS } from "../uiHostStatus";
import { onUiHostExit } from "./uiHostExits";

const UIHOST_EXE = "MindAttic.Media.Capture.UiHost.exe";

/** The UiHost's exit code when capture-tray.exe or another UiHost already runs; its stderr says so. */
const ALREADY_RUNNING = 2;

const HOUR = 60 * 60 * 1_000;

let capture: MindAtticApp | undefined;
let hasRun = false;
let quitting = false;
app.on("before-quit", () => {
  quitting = true;
});

// The window's second connection: why the UiHost isn't running, which the UiHost itself can't tell it.
const status = createNodeHost({ name: "MindAttic.Media.Capture.Electron" });
status.setState("uihost.problem", null);
status.mapMethod("uihost.start", () => {
  status.setState("uihost.problem", null);
  // A failed start is logged by the kit and retried with backoff.
  capture?.backend?.start().catch(() => undefined);
  return {};
});

/** Says on the window, which is otherwise hidden, why nothing can be recorded. */
function showProblem(problem: string): void {
  status.setState("uihost.problem", problem);
  const window = capture?.mainWindow;
  if (!window || window.isDestroyed()) return;
  if (window.webContents.isCrashed()) window.webContents.reload();
  // Take the keyboard only when the user has just started the app, not from whatever they do hours later.
  if (hasRun) window.showInactive();
  else window.show();
}

// The UiHost ends itself when it may not run (2) and when it was told to or no window was connected for a while (0).
// Starting it again would loop or undo that, so only the user does. Any other exit is a crash: the kit restarts it.
onUiHostExit(UIHOST_EXE, ({ code, errors }) => {
  if (quitting || (code !== 0 && code !== ALREADY_RUNNING)) return;
  // After the kit has noted the exit, so that stop() only cancels the restart it planned.
  setImmediate(() => {
    void (async () => {
      await capture?.backend?.stop();
      const reason = code === ALREADY_RUNNING ? await errors : "";
      showProblem(reason || "The recorder has stopped.");
    })();
  });
});

async function start(): Promise<void> {
  capture = await createApp({
    name: "capture",
    title: "MindAttic Capture",
    bridgeRole: "electron",
    // A tray app: the window starts hidden with its page connected, and closing it hides it.
    window: { width: 720, height: 560, minWidth: 480, minHeight: 360, show: false, hideOnClose: true },
    backend: {
      appName: "MindAttic.Media.Capture",
      devPath: `../MindAttic.Media.Capture.UiHost/bin/{configuration}/net10.0-windows10.0.19041.0/${UIHOST_EXE}`,
      // On quit the UiHost saves the recording before it exits, and the kit kills it after this long. As long as the
      // contract gives a save (capture.stop, app.exit); one that ends sooner lets the app go at once.
      shutdownGraceMs: 6 * HOUR,
    },
    backends: { [UIHOST_STATUS]: { endpoint: status.endpoint() } },
  });
  capture?.backend?.onStateChange((state) => {
    if (state === "running") {
      hasRun = true;
      status.setState("uihost.problem", null);
    } else if (state === "down") {
      showProblem("The recorder can't be started or keeps stopping. MindAttic Log has the details.");
    }
  });
  // With no recorder there is nothing to keep running for, and no way back to a hidden window.
  capture?.mainWindow?.on("close", () => {
    if (status.getState<string | null>("uihost.problem")) app.quit();
  });
}

void start();
