// BrowseDesk's media tracker, added to every page before the page's own scripts run. Some players play through an
// audio element that is never put in the page (SomaFM: document.createElement('audio') with hls.js), so MiniStream
// can't find it in the document. This remembers every media element that starts playing, weakly (it doesn't keep
// them alive); tab-capture.js looks here as well as in the document.
(() => {
    if (window.__browseDeskMedia) {
        return;
    }

    const seen = [];
    const remember = (element) => {
        if (!seen.some((ref) => ref.deref() === element)) {
            seen.push(new WeakRef(element));
        }
    };

    const play = HTMLMediaElement.prototype.play;
    HTMLMediaElement.prototype.play = function (...args) {
        remember(this);
        return play.apply(this, args);
    };

    window.__browseDeskMedia = () => {
        const alive = seen.map((ref) => ref.deref()).filter(Boolean);
        seen.splice(0, seen.length, ...alive.map((element) => new WeakRef(element)));
        return alive;
    };
})();
