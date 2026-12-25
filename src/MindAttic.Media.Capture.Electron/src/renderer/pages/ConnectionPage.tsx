import { Button, EmptyState, useBridge, useConnectionState } from "@mindattic/electron-react";
import { uiHost } from "../host";

/** Whether the recorder runs, and if not, why and what to do. */
export function ConnectionPage() {
  const problem = uiHost.useHostState("uihost.problem");
  const start = uiHost.useHostCall("uihost.start");
  const { bridge } = useBridge("default");
  const { state } = useConnectionState("default");

  if (problem) {
    const tryAgain = async () => {
      await start.call({});
      bridge.connection.retryNow();
    };
    return (
      <EmptyState
        title="The recorder isn't running"
        description={problem}
        actions={
          <>
            <Button variant="primary" busy={start.loading} onClick={() => void tryAgain()}>
              Try again
            </Button>
            <Button onClick={() => void window.mindattic.app.quit()}>Exit</Button>
          </>
        }
      />
    );
  }
  if (state === "open") return <EmptyState title="The recorder is running" />;
  return <EmptyState title="Starting the recorder..." />;
}
