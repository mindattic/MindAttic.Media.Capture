import { createHostHooks } from "@mindattic/electron-react";
import uiHostStatus, { UIHOST_STATUS } from "../uiHostStatus";

/** Main's word on the UiHost: why it isn't running. */
export const uiHost = createHostHooks(uiHostStatus, { backend: UIHOST_STATUS });
