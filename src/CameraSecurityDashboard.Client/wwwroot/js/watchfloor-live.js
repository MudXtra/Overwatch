// Bounded same-origin player. A successful playlist request is not proof of LIVE:
// only advancing decoded frames refresh the ten-second heartbeat.
// Snapshot first, then live: the camera's last snapshot is painted at once with its true age and labelled not live; HLS
// starts behind it and replaces it with a crossfade on the first decoded frame. When live fails the snapshot comes back
// (refreshed while live is down) and live is retried with backoff for as long as the view stays open.
window.watchfloorLive = (() => {
    const players = new Map();
    const diag = (globalThis.__wfDiag = []); let peak = 0; let maxPlayers = 8;
    const snapshotRefreshMs = 15000, tileRefreshMs = 30000, retryCapMs = 30000;
    // Media paths are root-relative with the Ingress prefix already applied: the document base path followed by
    // api/v1/media/sessions/{id} (a media session) or api/v1/cameras/{id}/snapshot?width=320 (a snapshot-only tile, which
    // needs no session). Anything else is refused.
    function kind(path) {
        if (typeof path !== 'string') return null;
        const base = new URL(document.baseURI).pathname;
        const sessions = base + 'api/v1/media/sessions/', cameras = base + 'api/v1/cameras/';
        if (path.startsWith(sessions) && /^[a-zA-Z0-9]+$/.test(path.slice(sessions.length))) return 'session';
        if (path.startsWith(cameras) && /^[a-z0-9-]+\/snapshot\?width=320$/.test(path.slice(cameras.length))) return 'tile';
        return null;
    }
    function stop(video) {
        const player = players.get(video);
        if (!player) return;
        diag.push({ ev: 'stop', path: player.path, t: Date.now() });
        player.closed = true;
        player.abort.abort();
        clearInterval(player.timer);
        if (player.frameId && video.cancelVideoFrameCallback) video.cancelVideoFrameCallback(player.frameId);
        if (player.hls) player.hls.destroy();
        video.removeEventListener('timeupdate', player.progress);
        video.removeEventListener('error', player.failure);
        video.pause(); video.removeAttribute('src'); video.load();
        player.image.removeEventListener('error', player.imageFailure);
        player.image.classList.remove('media-faded');
        player.image.removeAttribute('src');
        // A stopped player shows neither element: an image without a source would render as a broken image.
        player.image.hidden = true; video.hidden = true;
        players.delete(video);
    }
    function start(video, image, path, dotnet, audioEnabled, snapshotOnly = false) {
        stop(video);
        const pathKind = kind(path);
        if (!pathKind || (pathKind === 'tile') !== snapshotOnly || players.size >= maxPlayers) return;
        const p = { image, abort: new AbortController(), closed: false, retries: 0, path,
            lastFrame: null, frameTime: -1, hls: null, live: false, mode: 'reconnecting', observedAt: null, attemptAt: 0 };
        players.set(video, p);
        if (players.size > peak) peak = players.size;
        diag.push({ ev: 'start', path, snapshotOnly, t: Date.now() });
        const report = (state, age, delivery) => {
            if (!p.closed) dotnet.invokeMethodAsync('ObserveMedia', state, age, delivery).catch(() => {});
        };
        const snapshotAge = () => p.observedAt === null ? null : Math.max(0, Math.floor((performance.now() - p.observedAt) / 1000));
        // Paints the latest snapshot. While live is showing it only refreshes the hidden fallback image.
        const snapshot = async () => {
            if (p.closed || p.refreshing) return;
            p.refreshing = true;
            p.attemptAt = performance.now();
            // A camera Home Assistant cannot reach answers 503 (the server bounds its fetch), and a stalled request is
            // abandoned after five seconds: either way the view says the source is unavailable instead of waiting.
            const signal = AbortSignal.any([p.abort.signal, AbortSignal.timeout(5000)]);
            try {
                const url = snapshotOnly ? path : path + '?snapshot=true';
                const response = await fetch(url, { credentials: 'same-origin', signal, cache: snapshotOnly ? 'no-cache' : 'no-store' });
                if (!response.ok || !/^image\/(jpeg|png|webp)$/.test(response.headers.get('Content-Type')?.split(';')[0] || '')) throw Error('snapshot unavailable');
                const serverAge = Number.parseInt(response.headers.get('X-Snapshot-Age') || '0', 10);
                const blob = await response.blob();
                if (p.closed) return;
                const objectUrl = URL.createObjectURL(blob);
                const previous = p.objectUrl;
                p.objectUrl = objectUrl; image.src = objectUrl;
                if (previous) URL.revokeObjectURL(previous);
                p.observedAt = performance.now() - (Number.isFinite(serverAge) && serverAge > 0 ? serverAge * 1000 : 0);
                if (!p.live) {
                    image.hidden = false;
                    p.mode = 'snapshot';
                    report('snapshot', snapshotAge(), 'snapshot');
                }
            } catch (error) {
                if (p.closed || p.live) return;
                if (p.observedAt !== null) { report('snapshot', snapshotAge(), 'snapshot'); return; }
                p.mode = error instanceof TypeError ? 'offline' : 'unavailable';
                report(p.mode, null, 'snapshot');
            } finally { p.refreshing = false; }
        };
        const showSnapshot = () => {
            image.classList.remove('media-faded');
            if (p.observedAt !== null) {
                image.hidden = false;
                p.mode = 'snapshot';
                report('snapshot', snapshotAge(), 'snapshot');
            } else {
                report(p.mode === 'unavailable' || p.mode === 'offline' ? p.mode : 'reconnecting', null, p.delivery || 'hls');
            }
        };
        p.imageFailure = () => { if (!p.live) { p.mode = 'offline'; report('offline', null, 'snapshot'); } };
        p.failure = () => {
            if (p.closed) return;
            p.live = false;
            p.lastFrame = null; p.frameTime = -1;
            if (p.frameId && video.cancelVideoFrameCallback) video.cancelVideoFrameCallback(p.frameId);
            p.frameId = null;
            if (p.hls) { p.hls.destroy(); p.hls = null; }
            showSnapshot();
            p.retries++;
            p.retryAt = performance.now() + Math.min(retryCapMs, 1000 * Math.pow(2, p.retries)) + Math.random() * 250;
        };
        p.progress = () => {
            if (video.currentTime > p.frameTime && video.readyState >= 2 && !video.paused) {
                p.frameTime = video.currentTime; p.lastFrame = performance.now();
                if (!p.live) {
                    // First decoded frame: crossfade the snapshot away.
                    p.live = true; p.retries = 0; p.mode = 'hls';
                    image.classList.add('media-faded');
                }
                report('live', 0, p.delivery || 'hls');
            }
        };
        video.addEventListener('timeupdate', p.progress);
        video.addEventListener('error', p.failure);
        image.addEventListener('error', p.imageFailure);
        const frame = () => {
            if (p.closed) return;
            p.progress();
            if (video.requestVideoFrameCallback) p.frameId = video.requestVideoFrameCallback(frame);
        };
        const connect = async () => {
            p.startedAt = performance.now();
            try {
                const response = await fetch(path, { credentials: 'same-origin', signal: p.abort.signal, cache: 'no-store' });
                if (!response.ok) throw Error('media unavailable');
                const type = response.headers.get('Content-Type')?.split(';')[0];
                if (/^image\/(jpeg|png|webp)$/.test(type || '')) { p.retryAt = null; p.snapshotSource = true; await snapshot(); return; }
                if (type !== 'application/vnd.apple.mpegurl') throw Error('unsupported media');
                p.delivery = response.headers.get('X-Media-Delivery') || 'hls';
                video.hidden = false;
                video.muted = !audioEnabled;
                if (window.Hls?.isSupported()) {
                    p.hls = new Hls({ lowLatencyMode: p.delivery === 'lowlatency', maxBufferLength: 15,
                        maxMaxBufferLength: 30, backBufferLength: 0, manifestLoadingMaxRetry: 2,
                        levelLoadingMaxRetry: 2, fragLoadingMaxRetry: 2,
                        xhrSetup: xhr => { xhr.withCredentials = true; } });
                    p.hls.on(Hls.Events.ERROR, (_, data) => { if (data.fatal) p.failure(); });
                    p.hls.loadSource(path); p.hls.attachMedia(video);
                } else if (video.canPlayType('application/vnd.apple.mpegurl')) { video.src = path; }
                else { p.retryAt = null; p.snapshotSource = true; await snapshot(); return; }
                video.play().catch(() => { if (!p.live) showSnapshot(); });
                if (video.requestVideoFrameCallback) p.frameId = video.requestVideoFrameCallback(frame);
            } catch (_) { if (!p.closed) p.failure(); }
        };
        p.timer = setInterval(() => {
            if (p.closed) return;
            if (snapshotOnly || p.snapshotSource) {
                if (p.observedAt !== null) report('snapshot', snapshotAge(), 'snapshot');
                if (performance.now() - p.attemptAt > (snapshotOnly ? tileRefreshMs : snapshotRefreshMs)) snapshot();
                return;
            }
            if (p.retryAt && performance.now() >= p.retryAt) { p.retryAt = null; connect(); }
            if (p.live) {
                const age = p.lastFrame === null ? null : Math.floor((performance.now() - p.lastFrame) / 1000);
                report(age !== null && age <= 10 ? 'live' : 'reconnecting', age, p.delivery);
                if (age !== null && age > 15) p.failure();
            } else {
                if (p.observedAt !== null) report('snapshot', snapshotAge(), 'snapshot');
                if (p.hls && !p.retryAt && performance.now() - p.startedAt > 15000) p.failure();
                if (performance.now() - p.attemptAt > snapshotRefreshMs) snapshot();
            }
        }, 1000);
        // Object URLs and the actual transport are released with the replaced component.
        p.abort.signal.addEventListener('abort', () => { if (p.objectUrl) URL.revokeObjectURL(p.objectUrl); }, { once: true });
        report('reconnecting', null, snapshotOnly ? 'snapshot' : 'hls');
        snapshot();
        if (!snapshotOnly) connect();
    }
    window.addEventListener('pagehide', () => { for (const video of [...players.keys()]) stop(video); });
    return { start, stop, audio: (video, enabled) => { video.muted = !enabled; }, configure: (options) => { if (typeof options?.maxPlayers === 'number') maxPlayers = options.maxPlayers; }, count: () => players.size, peakCount: () => peak };
})();
