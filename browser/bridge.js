const hostName = "app.velvetcast.media";
const instance = crypto.randomUUID();
let host;
let retryAfter = 0;

function forward(message) {
  if (!host && Date.now() >= retryAfter) {
    host = chrome.runtime.connectNative(hostName);
    host.onDisconnect.addListener(() => {
      // Reading lastError suppresses the default warning if the host is not installed.
      void chrome.runtime.lastError;
      host = undefined;
      retryAfter = Date.now() + 3000;
    });
  }
  if (host) host.postMessage(message);
}

chrome.runtime.onMessage.addListener((message, sender) => {
  if (message?.type !== "velvetcast-media" || !sender.tab || sender.tab.incognito) return;
  forward({ id: [instance, sender.tab.id, sender.frameId].join(":"), media: message.media });
});
