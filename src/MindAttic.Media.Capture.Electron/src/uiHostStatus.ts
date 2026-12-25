import { defineContract, t } from "@mindattic/electron-bridge/contract";

/** The name Main serves this contract under, beside the UiHost ("default"). */
export const UIHOST_STATUS = "uihost-status";

/**
 * What Main tells the window about the UiHost it supervises: the UiHost can't say itself why it isn't running. The
 * recorder's own contract is the UiHost's (src/MindAttic.Media.Capture.UiHost/contract/capture.contract.ts).
 */
export default defineContract({
  name: "UiHostStatus",
  namespace: "MindAttic.Media.Capture.Electron",
  methods: {
    "uihost.start": {
      params: t.object({}),
      result: t.object({}),
      description:
        "Looks for a running UiHost again, else starts one. Answers at once; uihost.problem says how it went.",
    },
  },
  state: {
    "uihost.problem": t
      .nullable(t.string())
      .describe(
        "Why the UiHost isn't running and won't be started again by itself; null while it runs or is starting.",
      ),
  },
});
