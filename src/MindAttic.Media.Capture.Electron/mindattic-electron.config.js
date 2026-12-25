/** Options for `mindattic-electron` (build, dev, release); everything left out is the kit's default. */
export default {
  appName: "MindAttic.Media.Capture",
  main: { bundle: [/^@mindattic\//] },
  builder: {
    appId: "com.mindattic.media.capture.electron",
    icon: "../../assets/logo.ico",
    config: { productName: "MindAttic.Media.Capture.Electron", executableName: "MindAttic.Media.Capture.Electron" },
  },
};
