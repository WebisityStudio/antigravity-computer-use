import net from "node:net";

const CONTROL_ENDPOINT =
  process.platform === "win32"
    ? "\\\\.\\pipe\\antigravity-cua-control"
    : "/tmp/antigravity-cua-control.sock";

function notifyTurnEnded() {
  return new Promise((resolve) => {
    let settled = false;
    const done = () => {
      if (!settled) {
        settled = true;
        resolve();
      }
    };

    const timer = setTimeout(done, 250);
    const socket = net.createConnection(CONTROL_ENDPOINT, () => {
      socket.write('{"action":"turn_ended"}\n', () => {
        socket.end();
        clearTimeout(timer);
        done();
      });
    });

    socket.on("error", () => {
      clearTimeout(timer);
      done();
    });
  });
}

process.stdin.resume();
await notifyTurnEnded();
process.stdout.write("{}\n");
