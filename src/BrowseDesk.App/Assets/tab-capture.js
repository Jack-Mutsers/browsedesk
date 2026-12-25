// BrowseDesk's MiniStream capture, injected into a tab. Copies the sound of the tab's main video or audio element
// with captureStream() and hands it to BrowseDesk as 16-bit PCM through WebView2's message channel
// (chrome.webview.postMessage), together with what plays. BrowseDesk mutes the tab itself (WebView2's IsMuted)
// for "only on the speakers"; captureStream() is not affected by that.
//
// Players change under a running capture: YouTube's next video gives the same element a new source (its captured
// track ends and a new one may or may not be announced), and some pages swap in another element. A check every
// half second follows the main element and its live audio track, so the sound continues without reconnecting.
(() => {
    if (window.__browseDeskCapture) {
        return;
    }

    let current = null;

    function post(message) {
        window.chrome.webview.postMessage(message);
    }

    function noMedia() {
        // A page opened before BrowseDesk had the media tracker can hide its player; after a reload it is found.
        return new Error(window.__browseDeskMedia
            ? 'There is no video or audio in this tab. Start playing first, then connect.'
            : 'No video or audio found in this tab. Reload the page, start playing, then connect.');
    }

    /** The media in the page, plus players that were never put in it (remembered by media-tracker.js). */
    function mediaElements() {
        const inPage = [...document.querySelectorAll('video, audio')];
        const hidden = (window.__browseDeskMedia?.() ?? []).filter((element) => !inPage.includes(element));
        return [...inPage, ...hidden];
    }

    function mainMediaElement() {
        const elements = mediaElements();
        const playing = elements.filter((element) => !element.paused && !element.ended);
        const area = (element) => element.getBoundingClientRect().width * element.getBoundingClientRect().height;

        return document.querySelector('video.html5-main-video')
            ?? playing.sort((a, b) => area(b) - area(a))[0]
            ?? elements.sort((a, b) => area(b) - area(a))[0]
            ?? null;
    }

    /** The page's media session (YouTube and most players fill it in), else the YouTube channel and tab title. */
    function nowPlaying() {
        const metadata = navigator.mediaSession?.metadata;
        const channel = document.querySelector('ytd-watch-metadata #owner #channel-name a, #owner #channel-name a, ytmusic-player-bar .byline a');
        const title = metadata?.title || document.title.replace(/^\(\d+\)\s*/, '').replace(/ - YouTube( Music)?$/, '');

        return { title: title.trim(), artist: (metadata?.artist || channel?.textContent || '').trim() || null };
    }

    function toBase64(left, right) {
        const pcm = new Int16Array(left.length * 2);
        for (let i = 0; i < left.length; i++) {
            pcm[i * 2] = Math.max(-1, Math.min(1, left[i])) * 0x7fff;
            pcm[i * 2 + 1] = Math.max(-1, Math.min(1, right[i])) * 0x7fff;
        }

        const bytes = new Uint8Array(pcm.buffer);
        let binary = '';
        for (let i = 0; i < bytes.length; i += 0x8000) {
            binary += String.fromCharCode.apply(null, bytes.subarray(i, i + 0x8000));
        }
        return btoa(binary);
    }

    function captureOf(element) {
        return typeof element.captureStream === 'function' ? element.captureStream() : element.mozCaptureStream();
    }

    /** The newest live audio track: a source change can add a track while the old one stays "live" but silent. */
    function liveAudioTrack(stream) {
        return stream?.getAudioTracks().filter((track) => track.readyState === 'live').at(-1) ?? null;
    }

    function stopStream(stream) {
        if (stream) {
            stream.onaddtrack = null;
            stream.onremovetrack = null;
            stream.getTracks().forEach((track) => track.stop());
        }
    }

    /**
     * Where the captured sound goes in; every 20 ms of it comes out at onBlock(left, right). The blocks are read from a
     * track, so they come soon, and a page that is busy for a moment delays them but loses nothing.
     */
    function createTap(context, onBlock) {
        if (typeof MediaStreamTrackProcessor !== 'function') {
            // A ScriptProcessor only runs when connected to the destination; it writes nothing, so it adds no sound.
            const node = context.createScriptProcessor(4096, 2, 2);
            node.connect(context.destination);
            node.onaudioprocess = (event) => onBlock(event.inputBuffer.getChannelData(0), event.inputBuffer.getChannelData(1));
            return { node, close() { node.onaudioprocess = null; node.disconnect(); } };
        }

        const node = new MediaStreamAudioDestinationNode(context, { channelCount: 2, channelCountMode: 'explicit' });
        const reader = new MediaStreamTrackProcessor({ track: node.stream.getAudioTracks()[0], maxBufferSize: 100 }).readable.getReader();
        const size = Math.round(context.sampleRate / 50);
        const block = [new Float32Array(size), new Float32Array(size)];
        let filled = 0;

        (async () => {
            for (let next = await reader.read(); !next.done; next = await reader.read()) {
                const data = next.value;
                const frames = data.numberOfFrames;
                const sides = block.map((_, side) => {
                    const samples = new Float32Array(frames);
                    data.copyTo(samples, { planeIndex: Math.min(side, data.numberOfChannels - 1), format: 'f32-planar' });
                    return samples;
                });
                data.close();

                for (let from = 0; from < frames;) {
                    const count = Math.min(size - filled, frames - from);
                    block.forEach((samples, side) => samples.set(sides[side].subarray(from, from + count), filled));
                    from += count;
                    filled += count;
                    if (filled === size) {
                        filled = 0;
                        onBlock(block[0], block[1]);
                    }
                }
            }
        })().catch(() => {});

        return { node, close() { reader.cancel().catch(() => {}); stopStream(node.stream); } };
    }

    /** Feeds the tap from the stream's live audio track; does nothing while that is already the case. */
    function connectSource(state) {
        const track = liveAudioTrack(state.stream);
        if (track === state.track) {
            return;
        }

        try { state.source?.disconnect(); } catch {}
        state.source = null;
        state.track = track;
        if (track) {
            state.source = state.context.createMediaStreamSource(new MediaStream([track]));
            state.source.connect(state.tap.node);
        }
    }

    /** Captures another element, or the same one again after its source changed (a fresh stream). */
    function attach(state, element) {
        stopStream(state.stream);
        state.element?.removeEventListener('loadeddata', state.onLoaded);
        state.element = element;
        state.sourceUrl = element?.currentSrc ?? '';
        try {
            state.stream = element ? captureOf(element) : null;
        } catch {
            // The element switched to a source on another server that can't be captured: silence until the next change.
            state.stream = null;
        }
        state.recapturedAt = performance.now();
        element?.addEventListener('loadeddata', state.onLoaded);
        if (state.stream) {
            state.stream.onaddtrack = () => connectSource(state);
            state.stream.onremovetrack = () => connectSource(state);
        }
        connectSource(state);
    }

    /** Follows the page: a new main element, or a playing element whose captured track has ended. */
    function follow(state) {
        if (current !== state) {
            return;
        }

        const element = mainMediaElement();
        if (element && element !== state.element) {
            attach(state, element);
            return;
        }

        // A new source in the same element (YouTube's next video): the old captured track goes quiet without ending.
        if (state.element && state.element.currentSrc && state.element.currentSrc !== state.sourceUrl) {
            attach(state, state.element);
            return;
        }

        const playing = state.element && !state.element.paused && !state.element.ended && state.element.readyState > 2;
        if (playing && !liveAudioTrack(state.stream) && performance.now() - state.recapturedAt > 1500) {
            attach(state, state.element);
            return;
        }

        connectSource(state);
    }

    function stop() {
        if (!current) {
            return false;
        }

        const state = current;
        current = null;
        clearInterval(state.followCheck);
        clearInterval(state.playingCheck);
        if (state.direct) {
            return true;
        }

        state.element?.removeEventListener('loadeddata', state.onLoaded);
        try { state.source?.disconnect(); } catch {}
        state.tap.close();
        stopStream(state.stream);
        state.context.close().catch(() => {});
        return true;
    }

    function isWebAddress(url) {
        return /^https?:\/\//i.test(url ?? '');
    }

    /** The URL the speakers can play: the station BrowseDesk's radio player names, else the element's own web address. */
    function directUrlOf(media) {
        if (isWebAddress(media.dataset?.directUrl)) {
            return media.dataset.directUrl;
        }

        return isWebAddress(media.currentSrc) ? media.currentSrc : null;
    }

    /** A radio station: BrowseDesk's radio player, or an audio element playing an endless stream from a web address. */
    function isLiveStation(media) {
        return isWebAddress(media.dataset?.directUrl)
            || (media instanceof HTMLAudioElement && isWebAddress(media.currentSrc) && media.duration === Infinity);
    }

    /**
     * A player that plays a station straight from another server (no CORS) can't be captured. Then the speakers play
     * that URL themselves: BrowseDesk is told the URL, and later its changes (another station) and pause or play.
     */
    function startDirect(element) {
        const state = { direct: true, element, url: directUrlOf(element) ?? element.currentSrc, paused: element.paused, lastPlaying: '' };
        current = state;
        state.followCheck = setInterval(() => {
            const media = mainMediaElement() ?? state.element;
            if (current !== state || !media) {
                return;
            }

            state.element = media;
            const url = directUrlOf(media) ?? state.url;
            if (url !== state.url || media.paused !== state.paused) {
                state.url = url;
                state.paused = media.paused;
                post({ type: 'direct', url, paused: media.paused, ...nowPlaying() });
            }
        }, 500);
        state.playingCheck = setInterval(() => {
            const playing = nowPlaying();
            const key = JSON.stringify(playing);
            if (current === state && key !== state.lastPlaying) {
                state.lastPlaying = key;
                post({ type: 'nowPlaying', ...playing });
            }
        }, 2000);

        return { direct: state.url, sampleRate: 0, channels: 2, ...nowPlaying() };
    }

    /** Starts capturing; with waitForMedia (after a page load) a page without media yet is fine: it is picked up when it appears. */
    async function start(waitForMedia, preferDirect) {
        stop();
        const element = mainMediaElement();
        if (!element && !waitForMedia) {
            throw noMedia();
        }

        // A live station the speakers can play themselves goes to them as its own URL: they keep playing it when
        // BrowseDesk closes. (Not when it should sound on a device of this PC: that needs the captured sound.)
        if (element && preferDirect && isLiveStation(element)) {
            return startDirect(element);
        }

        if (element) {
            try {
                stopStream(captureOf(element));
            } catch (error) {
                if (/cross-origin/i.test(String(error?.message)) && isWebAddress(element.currentSrc)) {
                    return startDirect(element);
                }
                throw error;
            }
        }

        const context = new AudioContext();
        await context.resume();

        const tap = createTap(context, (left, right) => {
            if (current?.tap === tap) {
                post({ type: 'pcm', data: toBase64(left, right) });
            }
        });

        const state = { element: null, sourceUrl: '', stream: null, track: null, context, tap, source: null, lastPlaying: '', recapturedAt: 0 };
        state.onLoaded = () => follow(state);
        current = state;
        attach(state, element);
        state.followCheck = setInterval(() => follow(state), 500);
        state.playingCheck = setInterval(() => {
            const playing = nowPlaying();
            const key = JSON.stringify(playing);
            if (current === state && key !== state.lastPlaying) {
                state.lastPlaying = key;
                post({ type: 'nowPlaying', ...playing });
            }
        }, 2000);

        return { sampleRate: context.sampleRate, channels: 2, ...nowPlaying() };
    }

    window.__browseDeskCapture = {
        start: (preferDirect) => start(false, preferDirect === true),

        /** Starts again after a page load in the tab. */
        restart: (preferDirect) => start(true, preferDirect === true),

        stop,

        /** Pauses or resumes the tab's media; returns whether it is paused now. */
        async togglePause() {
            const element = current?.element ?? mainMediaElement();
            if (!element) {
                throw noMedia();
            }

            if (element.paused) {
                await element.play();
            } else {
                element.pause();
            }
            return element.paused;
        },

        status() {
            const element = current?.element ?? mainMediaElement();
            return {
                streaming: current !== null,
                hasMedia: element !== null,
                paused: element ? element.paused : null,
                capturing: liveAudioTrack(current?.stream) !== null,
                direct: current?.direct === true ? current.url : null,
            };
        },
    };
})();
