import "@mindattic/electron-react/styles.css";
import "@mindattic/electron-shell/styles.css";
import { defineApp, mountApp } from "@mindattic/electron-shell";
import uiHostStatus, { UIHOST_STATUS } from "../uiHostStatus";
import { ConnectionPage } from "./pages/ConnectionPage";

// The recorder's own contract and pages come with the Status page (M.CAPT-T340).
const app = defineApp({
  name: "MindAttic Capture",
  pages: [{ id: "connection", title: "Recorder", path: "/", component: ConnectionPage }],
});

mountApp(app, "#root", {
  role: "electron",
  label: "The recorder",
  bridges: { [UIHOST_STATUS]: { contract: uiHostStatus, label: "The app" } },
});
