// BrowseDesk's "Keep YouTube playing", added to every page while the setting is on (it only acts on youtube.com).
// After a while without mouse or keyboard input YouTube pauses the video and asks "Video paused. Continue watching?"
// That is exactly how a tab streaming to the office speakers is used, so:
//  1. YouTube measures the time since the last input in window._lact; it is kept fresh, so the question rarely comes.
//  2. When it comes anyway, it is answered and the video plays on. Only a dialog with a single button over a paused
//     video counts, so real questions (remove from playlist? with Cancel) are never answered.
(() => {
    if (!/(^|\.)youtube\.com$/.test(location.hostname) || window.__browseDeskKeepPlaying) {
        return;
    }

    window.__browseDeskKeepPlaying = true;

    // Turning the setting off sets __browseDeskKeepPlayingOff on the open page; new pages no longer get this script.
    const off = () => window.__browseDeskKeepPlayingOff === true;
    const touch = () => { if (!off()) { window._lact = Date.now(); } };
    touch();
    setInterval(touch, 60 * 1000);

    const visible = (element) => !!element && element.offsetParent !== null && element.getClientRects().length > 0;

    function answer() {
        if (off()) {
            return;
        }

        const video = document.querySelector('video.html5-main-video') ?? document.querySelector('video');
        if (video && !video.paused) {
            return;
        }

        for (const dialog of document.querySelectorAll('yt-confirm-dialog-renderer, yt-you-there-renderer, ytmusic-you-there-renderer')) {
            if (!visible(dialog)) {
                continue;
            }

            const buttons = [...dialog.querySelectorAll('button')].filter(visible);
            const cancel = dialog.querySelector('#cancel-button button, #cancel-button yt-button-shape');
            if (buttons.length !== 1 || visible(cancel)) {
                continue;
            }

            buttons[0].click();
            touch();
            setTimeout(() => {
                if (video?.paused) {
                    video.play().catch(() => {});
                }
            }, 500);
            window.__browseDeskKeepPlayingAnswered = (window.__browseDeskKeepPlayingAnswered ?? 0) + 1;
        }
    }

    setInterval(answer, 1000);
})();
