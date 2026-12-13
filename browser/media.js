(() => {
  const elements = new Set();
  let previous = false;
  let scheduled;
  const value = (text, size = 128) => String(text || "").trim().slice(0, size);
  const meta = name => document.querySelector(`meta[property="${name}"],meta[name="${name}"]`)?.content;
  const seconds = number => Number.isFinite(number) ? Math.max(0, number) : 0;

  function imageUrl(raw) {
    if (!raw) return;
    try {
      const url = new URL(raw, document.baseURI);
      if (url.protocol === "https:" && !url.username && !url.password && url.href.length <= 256) {
        return url.href;
      }
    } catch { /* The media metadata may contain a malformed or ephemeral URL. */ }
  }

  function findActiveMedia() {
    for (const element of document.querySelectorAll("video,audio")) elements.add(element);
    let best;
    let bestScore = -1;
    for (const element of elements) {
      if (!element.isConnected) {
        elements.delete(element);
        continue;
      }
      if (element.paused || element.ended || element.readyState < 2 || element.playbackRate <= 0) continue;
      const audible = !element.muted && element.volume > 0;
      const score = (audible ? 4 : 0) + (element.videoWidth > 0 ? 2 : 0) + (element.currentTime > 0 ? 1 : 0);
      if (score >= bestScore) {
        best = element;
        bestScore = score;
      }
    }
    return best;
  }

  function snapshot(element) {
    const metadata = navigator.mediaSession?.metadata;
    const site = location.hostname.replace(/^www\./, "");
    const youtube = /(^|\.)youtube(?:-nocookie)?\.com$/.test(site);
    const youtubeMusic = site === "music.youtube.com";
    const video = !youtubeMusic && element instanceof HTMLVideoElement &&
      (element.videoWidth > 0 || Boolean(element.poster));
    const id = youtube && (new URLSearchParams(location.search).get("v") ||
      location.pathname.match(/^\/(?:shorts|embed|live)\/([\w-]{11})/)?.[1]);
    const youtubeCover = id && /^[\w-]{11}$/.test(id) && `https://i.ytimg.com/vi/${id}/hqdefault.jpg`;
    const artwork = [...(metadata?.artwork ?? [])].reverse().map(item => imageUrl(item.src)).find(Boolean);
    return {
      title: value(metadata?.title || element.title || meta("og:title") || document.title || site),
      artist: value(metadata?.artist || meta("og:site_name") || site),
      source: value(site),
      artwork: artwork || imageUrl(youtubeCover || element.poster) || imageUrl(meta("og:image")) ||
        imageUrl(meta("twitter:image")),
      video,
      position: seconds(element.currentTime),
      duration: seconds(element.duration),
      rate: element.playbackRate,
      focused: document.hasFocus()
    };
  }

  function publish() {
    const element = findActiveMedia();
    if (!element && !previous) return;
    previous = Boolean(element);
    chrome.runtime.sendMessage({ type: "velvetcast-media", media: element ? snapshot(element) : null })
      .catch(() => { /* The extension can be reloaded while a tab is open. */ });
  }

  for (const event of ["playing", "pause", "ended", "seeked", "ratechange", "volumechange"]) {
    document.addEventListener(event, event => {
      if (!(event.target instanceof HTMLMediaElement)) return;
      elements.add(event.target);
      clearTimeout(scheduled);
      scheduled = setTimeout(publish, 100);
    }, true);
  }
  setInterval(publish, 2000);
  publish();
})();
