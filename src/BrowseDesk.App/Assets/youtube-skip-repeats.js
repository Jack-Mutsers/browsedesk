// BrowseDesk's "Skip YouTube repeats", added to every page while the setting is on (it only acts on www.youtube.com).
// Many long music videos play their whole tracklist twice. The description (or the chapters) lists the songs of the
// first pass only, so the tracklist ends around the middle of the video. Once playback reaches the point where the
// songs start over, the video is moved to its end: YouTube then goes on as after any finished video (the next video
// of the playlist, or autoplay).
//
// Where the repeat starts:
//  1. The same songs are listed again (the title of the first track comes back, followed by the second): there.
//  2. Otherwise: the tracklist stops before the middle and the gap from its last entry to the middle fits one song,
//     so the video is its first half played twice: the middle.
(() => {
    const MIN_DURATION = 20 * 60;
    const MIN_TRACKS = 4;

    const normalize = (title) => title.toLowerCase()
        .replace(/^\s*(\d{1,3}[.)\-:]|\[\d+\]|#\d+)\s*/, '')
        .replace(/[^\p{L}\p{N}]+/gu, '');

    const seconds = (stamp) => stamp.split(':').reduce((total, part) => total * 60 + Number(part), 0);

    // "0:00 Artist - Song", "1. Song (12:34)", "1:02:03 - Song": one entry per line with a timestamp.
    function parseTracklist(text, duration) {
        const entries = [];
        for (const line of text.split(/\r?\n/)) {
            const match = line.match(/(?:^|[\s(\[])((?:\d{1,2}:)?\d{1,2}:\d{2})(?=$|[\s)\]\-–|])/);
            if (!match) {
                continue;
            }

            const time = seconds(match[1]);
            const title = line.replace(match[1], ' ').replace(/[()\[\]|\-–]+/g, ' ').trim();
            if (time <= duration && !entries.some(entry => entry.time === time)) {
                entries.push({ time, title });
            }
        }

        return entries.sort((a, b) => a.time - b.time);
    }

    // The second where the songs start over, or null when the video does not look like it repeats.
    function repeatStart(entries, duration) {
        if (!Number.isFinite(duration) || duration < MIN_DURATION || entries.length < MIN_TRACKS) {
            return null;
        }

        // 1. The tracklist itself lists the songs twice.
        const first = normalize(entries[0].title ?? '');
        const second = normalize(entries[1].title ?? '');
        if (first.length > 0) {
            for (let j = MIN_TRACKS - 1; j < entries.length; j++) {
                if (normalize(entries[j].title ?? '') === first
                    && (j + 1 >= entries.length || second.length === 0 || normalize(entries[j + 1].title ?? '') === second)) {
                    return entries[j].time;
                }
            }
        }

        // 2. The tracklist covers the first half only.
        const half = duration / 2;
        const last = entries[entries.length - 1].time;
        if (last >= half - 30) {
            return null;
        }

        const lengths = entries.slice(1).map((entry, i) => entry.time - entries[i].time).sort((a, b) => a - b);
        const typical = lengths[Math.floor(lengths.length / 2)];
        const longest = lengths[lengths.length - 1];
        return half - last <= Math.max(longest * 1.5, typical * 2) + 60 ? half : null;
    }

    globalThis.__browseDeskSkipRepeatsLogic = { parseTracklist, repeatStart };

    if (typeof location === 'undefined' || location.hostname !== 'www.youtube.com' || window.__browseDeskSkipRepeats) {
        return;
    }

    window.__browseDeskSkipRepeats = true;

    // Turning the setting off sets __browseDeskSkipRepeatsOff on the open page; new pages no longer get this script.
    const off = () => window.__browseDeskSkipRepeatsOff === true;

    // watch.html: the stand-in YouTube page of BrowseDesk's smoke run.
    const videoId = () => /^\/watch(\.html)?$/.test(location.pathname) ? new URLSearchParams(location.search).get('v') : null;

    // The description of the video being played: from the player's own data, else from the page (YouTube keeps the
    // previous video's description for a moment after navigating, so both are checked against the video id).
    function description(id) {
        try {
            const details = document.getElementById('movie_player')?.getPlayerResponse?.()?.videoDetails;
            if (details?.videoId === id && typeof details.shortDescription === 'string') {
                return details.shortDescription;
            }
        } catch {
            // Not a player with the API (yet): use the page.
        }

        const watch = document.querySelector('ytd-watch-flexy');
        if (!watch || watch.getAttribute('video-id') !== id) {
            return null;
        }

        const text = watch.querySelector('#description ytd-text-inline-expander yt-attributed-string, #description yt-attributed-string');
        return text?.textContent ?? null;
    }

    // The chapter marks on the progress bar, when the description has no tracklist (no titles, positions only).
    function chapters(duration) {
        const parts = [...document.querySelectorAll('#movie_player .ytp-chapters-container .ytp-chapter-hover-container')]
            .map(part => part.getBoundingClientRect().width);
        const total = parts.reduce((sum, width) => sum + width, 0);
        if (parts.length < MIN_TRACKS || total <= 0) {
            return [];
        }

        let start = 0;
        return parts.map(width => {
            const entry = { time: Math.round(start / total * duration), title: '' };
            start += width;
            return entry;
        });
    }

    let current = { id: null, duration: 0, start: null };
    let previousTime = 0;

    function check() {
        if (off()) {
            return;
        }

        const id = videoId();
        const player = document.getElementById('movie_player');
        const video = player?.querySelector('video.html5-main-video');
        if (!id || !video || player.classList.contains('ad-showing') || !Number.isFinite(video.duration)) {
            previousTime = 0;
            return;
        }

        if (current.id !== id || current.duration !== video.duration) {
            current = { id, duration: video.duration, start: null };
            previousTime = video.currentTime;
        }

        // Read again on every check: the description and chapters appear a few seconds after the video starts.
        const text = description(id);
        const fromDescription = text ? parseTracklist(text, video.duration) : [];
        const entries = fromDescription.length >= MIN_TRACKS ? fromDescription : chapters(video.duration);
        current.start = repeatStart(entries, video.duration);
        window.__browseDeskRepeatStart = current.start;

        // Only when playback runs into the repeat: seeking into the second half yourself is left alone.
        const now = video.currentTime;
        const crossed = current.start !== null && previousTime < current.start && now >= current.start && now - previousTime < 5;
        previousTime = now;
        if (crossed && !video.paused) {
            window.__browseDeskRepeatsSkipped = (window.__browseDeskRepeatsSkipped ?? 0) + 1;
            video.currentTime = video.duration;
        }
    }

    setInterval(check, 1000);
})();
