import type { ChildProcess } from "node:child_process";
import { subscribe } from "node:diagnostics_channel";
import { basename } from "node:path";

export interface UiHostExit {
  readonly code: number | null;
  /** What it wrote to stderr. */
  readonly errors: Promise<string>;
}

/** Enough for the UiHost's reason; a stack trace past it is in the log. */
const MAX_ERRORS = 4_096;

/**
 * Tells `onExit` of every UiHost this process started that ends, with its exit code and stderr. The kit's supervisor
 * keeps both to itself (it only logs them), so this listens to Node's own report of each process started. Call it before
 * createApp, which starts the first one.
 */
export function onUiHostExit(exeName: string, onExit: (exit: UiHostExit) => void): void {
  subscribe("child_process", (message) => {
    const { process: child } = message as { readonly process: ChildProcess };
    // Node reports the process before it has its file name and streams.
    child.once("spawn", () => {
      if (basename(child.spawnfile).toLowerCase() !== exeName.toLowerCase()) return;
      let errors = "";
      child.stderr?.on("data", (chunk: Buffer) => {
        if (errors.length < MAX_ERRORS) errors += chunk.toString("utf8");
      });
      // "close" comes after "exit", once stderr is read to its end.
      const closed = new Promise<string>((resolve) =>
        child.once("close", () => {
          resolve(errors.trim());
        }),
      );
      child.once("exit", (code) => {
        onExit({ code, errors: closed });
      });
    });
  });
}
