// BrowseDesk's MiniStream capture, injected into a tab. Copies the sound of the tab's main video or audio element
// with captureStream() and hands it to BrowseDesk as 16-bit PCM through WebView2's message channel
// (chrome.webview.postMessage), together with what plays. BrowseDesk mutes the tab itself (WebView2's IsMuted)
// for "only on the speakers"; captureStream() is not affected by that.
(() => {
    if (window.__browseDeskCapture) {
        return;
    }

    let current = null;

    function post(message) {
        window.chrome.webview.postMessage(message);
    }

    function mainMediaElement() {
        const elements = [...document.querySelectorAll('video, audio')];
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

    /** (Re)connects the captured audio; a new video in the same player brings new tracks. */
    function connectSource(state) {
        try { state.source?.disconnect(); } catch {}
        state.source = null;
        if (state.stream.getAudioTracks().length > 0) {
            state.source = state.context.createMediaStreamSource(state.stream);
            state.source.connect(state.processor);
        }
    }

    function stop() {
        if (!current) {
            return false;
        }

        const state = current;
        current = null;
        clearInterval(state.playingCheck);
        state.processor.onaudioprocess = null;
        state.stream.onaddtrack = null;
        try { state.source?.disconnect(); } catch {}
        state.processor.disconnect();
        state.stream.getTracks().forEach((track) => track.stop());
        state.context.close().catch(() => {});
        return true;
    }

    window.__browseDeskCapture = {
        /** Starts capturing; returns what BrowseDesk needs to open the stream. */
        async start() {
            stop();
            const element = mainMediaElement();
            if (!element) {
                throw new Error('There is no video or audio in this tab.');
            }

            const stream = typeof element.captureStream === 'function' ? element.captureStream() : element.mozCaptureStream();
            const context = new AudioContext();
            await context.resume();

            // A ScriptProcessor only runs when connected to the destination; it writes nothing, so it adds no sound.
            const processor = context.createScriptProcessor(4096, 2, 2);
            processor.connect(context.destination);
            processor.onaudioprocess = (event) => {
                if (current?.processor === processor) {
                    post({ type: 'pcm', data: toBase64(event.inputBuffer.getChannelData(0), event.inputBuffer.getChannelData(1)) });
                }
            };

            const state = { element, stream, context, processor, source: null, lastPlaying: '' };
            connectSource(state);
            stream.onaddtrack = () => connectSource(state);
            state.playingCheck = setInterval(() => {
                const playing = nowPlaying();
                const key = JSON.stringify(playing);
                if (current === state && key !== state.lastPlaying) {
                    state.lastPlaying = key;
                    post({ type: 'nowPlaying', ...playing });
                }
            }, 2000);
            current = state;

            return { sampleRate: context.sampleRate, channels: 2, ...nowPlaying() };
        },

        stop,

        /** Pauses or resumes the tab's media; returns whether it is paused now. */
        async togglePause() {
            const element = current?.element ?? mainMediaElement();
            if (!element) {
                throw new Error('There is no video or audio in this tab.');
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
            return { streaming: current !== null, hasMedia: element !== null, paused: element ? element.paused : null };
        },
    };
})();
